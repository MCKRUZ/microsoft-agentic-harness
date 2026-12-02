using System.Collections.Concurrent;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.KnowledgeGraph;
using Application.AI.Common.Interfaces.SkillEvidence;
using Domain.AI.KnowledgeGraph.Scoping;
using Domain.AI.SkillEvidence;
using Domain.Common;
using Domain.Common.Compliance;
using Microsoft.Extensions.DependencyInjection;

namespace Infrastructure.AI.KnowledgeGraph.SkillEvidence;

/// <summary>
/// In-memory implementation of <see cref="ISkillEvidenceStore"/> for tests and ephemeral hosts.
/// Registered with keyed DI key <c>"in_memory"</c>. Thread-safe; provides no tenant isolation —
/// that is a property of the graph-backed store only.
/// </summary>
/// <remarks>
/// Like the graph store, it attributes each saved record to the caller in flight: the owner and tenant are
/// taken from the ambient request scope's <see cref="IKnowledgeScope"/> and overwrite whatever the caller put
/// on the record. Skill ids are matched case-insensitively, the same as the graph store's per-skill index.
/// A record past its <see cref="SkillTurnEvidence.ExpiresAt"/> is dropped on the next save, search or export,
/// so it is never returned or exported.
/// </remarks>
[PersonalDataStore(
    "Skill-evidence records held in process memory; lost at restart. Each record keeps, per agent turn, a redacted and shortened gist of the user's request, the ids and content hashes of the skills in play, the names and end statuses of the tools called (no tool arguments or outputs), governance-denied tool names, the turn's outcome and token counts, stamped with the owner and tenant of the caller who saved it. Owner erasure removes the person's records and the owner's export returns them; records saved with no caller in flight carry no owner and are reached by neither. Each record expires the configured skill-evidence retention period after it was written.",
    PersonalDataCategories.Identifiers | PersonalDataCategories.ConversationContent,
    PersonalDataKey.Owner,
    RetentionBasis.Volatile,
    ErasureSupport.PurgeByOwner,
    ExportSupport.ByOwner)]
public sealed partial class InMemorySkillEvidenceStore : ISkillEvidenceStore
{
    private readonly ConcurrentDictionary<Guid, SkillTurnEvidence> _records = new();
    private readonly IAmbientRequestScope _ambientScope;
    private readonly TimeProvider _timeProvider;

    /// <summary>Initializes a new instance of the <see cref="InMemorySkillEvidenceStore"/> class.</summary>
    /// <param name="ambientScope">The ambient request scope the caller's owner and tenant are read from on save.</param>
    /// <param name="timeProvider">The clock a record's expiry is checked against.</param>
    public InMemorySkillEvidenceStore(IAmbientRequestScope ambientScope, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(ambientScope);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _ambientScope = ambientScope;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public Task<Result> SaveAsync(SkillTurnEvidence evidence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        RemoveExpired();
        var scope = _ambientScope.Current?.GetService<IKnowledgeScope>();
        _records[evidence.EvidenceId] = evidence with
        {
            OwnerId = ScopeIdentity.Canonicalize(scope?.UserId),
            TenantId = ScopeIdentity.Canonicalize(scope?.TenantId)
        };
        return Task.FromResult(Result.Success());
    }

    /// <inheritdoc />
    public Task<Result<IReadOnlyList<SkillTurnEvidence>>> SearchAsync(
        SkillEvidenceSearchCriteria criteria, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        RemoveExpired();

        IReadOnlyList<SkillTurnEvidence> matches =
        [
            .. _records.Values
                .Where(e => e.Skills.Any(s => string.Equals(s.SkillId, criteria.SkillId, StringComparison.OrdinalIgnoreCase)))
                .Where(e => e.CreatedAt >= criteria.From && e.CreatedAt <= criteria.To)
                .OrderByDescending(e => e.CreatedAt)
                .Take(criteria.MaxResults)
        ];

        return Task.FromResult(Result<IReadOnlyList<SkillTurnEvidence>>.Success(matches));
    }

    private void RemoveExpired()
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var (id, record) in _records)
        {
            // Remove only the record that was read, never a newer one saved under the same id since.
            if (record.ExpiresAt < now)
                _records.TryRemove(new KeyValuePair<Guid, SkillTurnEvidence>(id, record));
        }
    }
}
