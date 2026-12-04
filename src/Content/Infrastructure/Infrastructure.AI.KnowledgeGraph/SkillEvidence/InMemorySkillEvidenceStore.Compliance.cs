using System.Text.Json;
using System.Text.Json.Serialization;
using Application.AI.Common.Interfaces.Compliance;
using Domain.AI.KnowledgeGraph.Scoping;
using Domain.AI.SkillEvidence;
using Domain.Common.Compliance;

namespace Infrastructure.AI.KnowledgeGraph.SkillEvidence;

/// <summary>
/// Right-to-erasure and export for the in-memory skill-evidence store: each record carries its owner, so the
/// person's records are theirs to remove and to receive. The graph-backed store needs neither, because its
/// records are graph nodes stamped with the owner, which the graph's own erasure and export reach.
/// </summary>
public sealed partial class InMemorySkillEvidenceStore : IPersonalDataEraser, IPersonalDataExporter
{
    private static readonly JsonSerializerOptions ExportJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    /// <inheritdoc />
    public string ErasureStoreName => "skill-evidence records";

    /// <inheritdoc />
    /// <remarks>Nothing else is found through a skill-evidence record, so it can go before the conversations it came from.</remarks>
    public ErasureStage ErasureStage => ErasureStage.BeforeConversations;

    /// <inheritdoc />
    public ErasureReach ErasureReach => ErasureReach.Owner;

    /// <inheritdoc />
    public string ExportStoreName => ErasureStoreName;

    /// <inheritdoc />
    /// <remarks>Every tenant, because erasure is about the person, not the tenant a record was saved under.</remarks>
    public Task<int> EraseSubjectAsync(ErasureSubject subject, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var removed = OwnedBy(subject.OwnerId).Count(e => _records.TryRemove(e.EvidenceId, out _));
        return Task.FromResult(removed);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<JsonElement>> ExportSubjectAsync(ExportSubject subject, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        RemoveExpired();
        IReadOnlyList<JsonElement> records =
            [.. OwnedBy(subject.OwnerId).Select(e => JsonSerializer.SerializeToElement(e, ExportJson))];
        return Task.FromResult(records);
    }

    private List<SkillTurnEvidence> OwnedBy(string ownerId) =>
        [.. _records.Values.Where(e => e.OwnerId is not null && ScopeIdentity.AreSame(e.OwnerId, ownerId))];
}
