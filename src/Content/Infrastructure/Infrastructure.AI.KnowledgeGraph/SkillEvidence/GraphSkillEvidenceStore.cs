using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.KnowledgeGraph;
using Application.AI.Common.Interfaces.SkillEvidence;
using Domain.AI.KnowledgeGraph.Models;
using Domain.AI.KnowledgeGraph.Scoping;
using Domain.AI.SkillEvidence;
using Domain.Common;
using Domain.Common.Compliance;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Infrastructure.AI.KnowledgeGraph.SkillEvidence;

/// <summary>
/// Graph-backed implementation of <see cref="ISkillEvidenceStore"/> using deterministic node IDs and one
/// index node per skill, so the evidence for a skill is read from that skill's index rather than by
/// scanning the graph. Registered with keyed DI key <c>"graph"</c>.
/// </summary>
/// <remarks>
/// <para>
/// Each record is one <c>SkillTurnEvidence</c> node. Every distinct skill the record names gets an index
/// node, <c>skillevidenceindex:{tenant}:skill:{skillId}</c> (lowercased), with a <c>has_evidence</c> edge
/// to the record. Skill ids are matched case-insensitively, as the skill registry matches them. The index is
/// a candidate set: a search re-checks each record's own skill list, so a record re-saved without a skill is
/// not returned for it through the edge its earlier version left behind.
/// </para>
/// <para>
/// The index id carries the caller's tenant (escaped; <c>%none</c> for no tenant, which no escaped tenant
/// id can produce). An index node is stamped with the tenant of whoever writes it first, and a search
/// starts from the index node, so one node per skill shared by every tenant would hide each later tenant's
/// evidence behind the first tenant's stamp.
/// </para>
/// <para>
/// Each record node carries the record's own <see cref="SkillTurnEvidence.ExpiresAt"/>, so the retention
/// sweep deletes it after that, owner or not. A search also skips an expired record itself, because a host
/// with compliance switched off has neither the compliance decorator that hides expired nodes nor the sweep.
/// </para>
/// <para>
/// Tenant isolation is inherited from the injected <see cref="IKnowledgeGraphStore"/>, which in production is
/// the tenant-isolating / compliance-aware decorator chain (stamps tenant on write, filters on read). Owner
/// attribution is stamped <strong>here</strong>, from the ambient request scope, for the reason
/// <c>GraphWorkEpisodeStore</c> gives: the compliance decorator leaves <see cref="GraphNode.OwnerId"/>
/// writer-authoritative, and an owner-less node is invisible to owner-scoped erasure and export.
/// </para>
/// <para>
/// A node whose properties cannot be read back into a complete record is skipped with a warning; one corrupt
/// node never fails a search.
/// </para>
/// </remarks>
[PersonalDataStore(
    "Skill-evidence records as nodes in the knowledge graph: per agent turn, a redacted and shortened gist of the user's request, the ids and content hashes of the skills in play, the names and end statuses of the tools called (no tool arguments or outputs), governance-denied tool names, the turn's outcome and token counts. Each node is stamped with the owner of the caller who saved it and is reached by owner erasure and by the owner's export with their other knowledge-graph nodes; a record saved with no caller in flight carries no owner. Each record expires the configured skill-evidence retention period after it was written, whether or not it has an owner, and is then deleted by the retention sweep.",
    PersonalDataCategories.Identifiers | PersonalDataCategories.ConversationContent,
    PersonalDataKey.Owner,
    RetentionBasis.Configured,
    ErasureSupport.PurgeByOwner,
    ExportSupport.ByOwner)]
public sealed class GraphSkillEvidenceStore : ISkillEvidenceStore
{
    private readonly IKnowledgeGraphStore _graphStore;
    private readonly IAmbientRequestScope _ambientScope;
    private readonly TimeProvider _timeProvider;
    private readonly bool _expiredRecordsAreDeleted;
    private readonly ILogger<GraphSkillEvidenceStore> _logger;

    private const string NodePrefix = "skillevidence:";
    private const string IndexPrefix = "skillevidenceindex:";
    private const string NoTenantSegment = "%none";
    private const string NodeType = "SkillTurnEvidence";
    private const string IndexType = "SkillEvidenceIndex";
    private const string EdgePredicate = "has_evidence";
    private const string ChunkId = "skillevidenceindex";

    private static readonly JsonSerializerOptions ListJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) },
    };

    /// <summary>Initializes a new instance of the <see cref="GraphSkillEvidenceStore"/> class.</summary>
    /// <param name="graphStore">The knowledge graph store nodes are persisted to.</param>
    /// <param name="ambientScope">The ambient request scope used to resolve the caller's owner
    /// per-operation for owner stamping (see the class remarks).</param>
    /// <param name="timeProvider">The clock a record's expiry is checked against.</param>
    /// <param name="expiredRecordsAreDeleted">Whether this host started the retention sweep that deletes graph nodes
    /// at their <c>ExpiresAt</c>. It is decided once, when the host is composed, because the sweep is registered then
    /// and a later configuration reload cannot start it. When <see langword="false"/>, <see cref="SaveAsync"/> refuses
    /// every record: a record that would never be deleted must not be written.</param>
    /// <param name="logger">Logger for recording skill-evidence persistence operations.</param>
    public GraphSkillEvidenceStore(
        IKnowledgeGraphStore graphStore,
        IAmbientRequestScope ambientScope,
        TimeProvider timeProvider,
        bool expiredRecordsAreDeleted,
        ILogger<GraphSkillEvidenceStore> logger)
    {
        ArgumentNullException.ThrowIfNull(graphStore);
        ArgumentNullException.ThrowIfNull(ambientScope);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _graphStore = graphStore;
        _ambientScope = ambientScope;
        _timeProvider = timeProvider;
        _expiredRecordsAreDeleted = expiredRecordsAreDeleted;
        _logger = logger;
    }

    /// <summary>
    /// The canonical owner ID of the caller in flight, resolved per-operation from the ambient request scope.
    /// <see langword="null"/> for background/system work outside any request scope.
    /// </summary>
    private string? CurrentOwnerId =>
        ScopeIdentity.Canonicalize(_ambientScope.Current?.GetService<IKnowledgeScope>()?.UserId);

    /// <summary>
    /// The canonical tenant ID of the caller in flight, or <see langword="null"/> outside any tenant.
    /// </summary>
    private string? CurrentTenantId =>
        ScopeIdentity.Canonicalize(_ambientScope.Current?.GetService<IKnowledgeScope>()?.TenantId);

    /// <inheritdoc />
    public async Task<Result> SaveAsync(SkillTurnEvidence evidence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (!_expiredRecordsAreDeleted)
        {
            // Startup refuses this combination when capture is on from the start; this covers capture switched on by a
            // configuration reload afterwards, which startup never sees.
            _logger.LogWarning(
                "Skill evidence {EvidenceId} was not saved: the graph store needs AppConfig:AI:Rag:GraphRag:ComplianceEnabled " +
                "at startup, so expired records are deleted.",
                evidence.EvidenceId);
            return Result.Fail("The graph skill-evidence store is unavailable: compliance was off when the host started.");
        }

        try
        {
            var nodeId = ToNodeId(evidence.EvidenceId);
            var node = new GraphNode
            {
                Id = nodeId,
                Name = $"SkillEvidence: {evidence.ConversationId}#{evidence.TurnNumber}",
                Type = NodeType,
                Properties = SerializeProperties(evidence),
                OwnerId = CurrentOwnerId,
                ExpiresAt = evidence.ExpiresAt
            };

            var indexIds = evidence.Skills
                .Select(s => s.SkillId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(skillId => (SkillId: skillId, IndexId: ToIndexId(skillId)))
                .ToList();

            // One write for the record and every index node, then one for the edges: two calls whatever the skill count.
            await _graphStore.AddNodesAsync(
                [node, .. indexIds.Select(i => new GraphNode { Id = i.IndexId, Name = $"Skill:{i.SkillId}", Type = IndexType })],
                ct);
            await _graphStore.AddEdgesAsync([.. indexIds.Select(i => ToIndexEdge(i.IndexId, nodeId))], ct);

            return Result.Success();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save skill evidence {EvidenceId}", evidence.EvidenceId);
            return Result.Fail($"Failed to save skill evidence: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public async Task<Result<IReadOnlyList<SkillTurnEvidence>>> SearchAsync(
        SkillEvidenceSearchCriteria criteria, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        try
        {
            var candidates = await GetIndexNeighborsAsync(ToIndexId(criteria.SkillId), ct);
            var now = _timeProvider.GetUtcNow();

            var matches = new List<SkillTurnEvidence>();
            foreach (var node in candidates)
            {
                var evidence = TryDeserialize(node);
                if (evidence is not null && criteria.Matches(evidence, now))
                    matches.Add(evidence);
            }

            IReadOnlyList<SkillTurnEvidence> ordered =
                [.. matches.OrderByDescending(e => e.CreatedAt).Take(criteria.MaxResults)];
            return Result<IReadOnlyList<SkillTurnEvidence>>.Success(ordered);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to search skill evidence for skill {SkillId}", criteria.SkillId);
            return Result<IReadOnlyList<SkillTurnEvidence>>.Fail($"Failed to search skill evidence: {ex.Message}");
        }
    }

    private static string ToNodeId(Guid evidenceId) => $"{NodePrefix}{evidenceId}".ToLowerInvariant();

    private string ToIndexId(string skillId)
    {
        var tenant = CurrentTenantId;
        var segment = tenant is null ? NoTenantSegment : Uri.EscapeDataString(tenant);
        return $"{IndexPrefix}{segment}:skill:{skillId}".ToLowerInvariant();
    }

    private static Guid? ExtractEvidenceId(string nodeId)
    {
        if (!nodeId.StartsWith(NodePrefix, StringComparison.OrdinalIgnoreCase))
            return null;
        return Guid.TryParse(nodeId[NodePrefix.Length..], out var id) ? id : null;
    }

    private static GraphEdge ToIndexEdge(string indexId, string nodeId) => new()
    {
        Id = $"edge:{indexId}:{nodeId}",
        SourceNodeId = indexId,
        TargetNodeId = nodeId,
        Predicate = EdgePredicate,
        ChunkId = ChunkId
    };

    private async Task<IReadOnlyList<GraphNode>> GetIndexNeighborsAsync(string indexNodeId, CancellationToken ct)
    {
        if (!await _graphStore.NodeExistsAsync(indexNodeId, ct))
            return [];

        var neighbors = await _graphStore.GetNeighborsAsync(indexNodeId, maxDepth: 1, ct);
        return [.. neighbors.Where(n => n.Type == NodeType).DistinctBy(n => n.Id)];
    }

    private static Dictionary<string, string> SerializeProperties(SkillTurnEvidence evidence) => new()
    {
        ["AgentId"] = evidence.AgentId,
        ["ConversationId"] = evidence.ConversationId,
        ["TurnNumber"] = evidence.TurnNumber.ToString(CultureInfo.InvariantCulture),
        ["CreatedAt"] = evidence.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
        ["ExpiresAt"] = evidence.ExpiresAt.ToString("O", CultureInfo.InvariantCulture),
        ["Skills"] = JsonSerializer.Serialize(evidence.Skills, ListJson),
        ["ToolUses"] = JsonSerializer.Serialize(evidence.ToolUses, ListJson),
        ["DeniedToolNames"] = JsonSerializer.Serialize(evidence.DeniedToolNames, ListJson),
        ["Outcome"] = evidence.Outcome.ToString(),
        ["TaskGist"] = evidence.TaskGist,
        ["TaskGistFlagged"] = evidence.TaskGistFlagged.ToString(CultureInfo.InvariantCulture),
        ["InputTokens"] = evidence.InputTokens.ToString(CultureInfo.InvariantCulture),
        ["OutputTokens"] = evidence.OutputTokens.ToString(CultureInfo.InvariantCulture)
    };

    private SkillTurnEvidence? TryDeserialize(GraphNode node)
    {
        var id = ExtractEvidenceId(node.Id);
        if (id is null)
        {
            _logger.LogWarning("Skipping graph node {NodeId}: not a skill-evidence node id", node.Id);
            return null;
        }

        try
        {
            return Deserialize(id.Value, node);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or JsonException or KeyNotFoundException)
        {
            _logger.LogWarning(ex, "Skipping graph node {NodeId}: unreadable skill-evidence properties", node.Id);
            return null;
        }
    }

    private static SkillTurnEvidence Deserialize(Guid evidenceId, GraphNode node)
    {
        var props = node.Properties;
        return new SkillTurnEvidence
        {
            EvidenceId = evidenceId,
            AgentId = props["AgentId"],
            ConversationId = props["ConversationId"],
            TurnNumber = int.Parse(props["TurnNumber"], NumberStyles.Integer, CultureInfo.InvariantCulture),
            CreatedAt = DateTimeOffset.Parse(props["CreatedAt"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            ExpiresAt = DateTimeOffset.Parse(props["ExpiresAt"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            Skills = ReadList<SkillEvidenceSkill>(props["Skills"], s => s.SkillId is not null),
            ToolUses = ReadList<SkillToolUse>(props["ToolUses"], t => t.ToolName is not null),
            DeniedToolNames = ReadList<string>(props["DeniedToolNames"], _ => true),
            Outcome = ParseOutcome(props["Outcome"]),
            TaskGist = props["TaskGist"],
            TaskGistFlagged = bool.Parse(props["TaskGistFlagged"]),
            InputTokens = int.Parse(props["InputTokens"], NumberStyles.Integer, CultureInfo.InvariantCulture),
            OutputTokens = int.Parse(props["OutputTokens"], NumberStyles.Integer, CultureInfo.InvariantCulture),
            // Read-side provenance from the node itself, never from Properties (see ISkillEvidenceStore).
            OwnerId = ScopeIdentity.Canonicalize(node.OwnerId),
            TenantId = ScopeIdentity.Canonicalize(node.TenantId)
        };
    }

    private static IReadOnlyList<T> ReadList<T>(string json, Func<T, bool> isComplete) where T : class
    {
        var items = JsonSerializer.Deserialize<List<T>>(json, ListJson)
            ?? throw new FormatException("A stored list is null.");
        if (items.Any(item => item is null || !isComplete(item)))
            throw new FormatException("A stored list holds an incomplete entry.");
        return items;
    }

    private static SkillEvidenceOutcome ParseOutcome(string value) =>
        Enum.TryParse<SkillEvidenceOutcome>(value, out var outcome) && Enum.IsDefined(outcome)
            ? outcome
            : throw new FormatException($"Unknown skill-evidence outcome '{value}'.");
}
