using Domain.AI.SkillEvidence;
using Domain.Common;

namespace Application.AI.Common.Interfaces.SkillEvidence;

/// <summary>
/// Persistence contract for <see cref="SkillTurnEvidence"/> records — the per-turn record of how each
/// skill performed. The write half is driven by <c>SkillEvidenceCaptureBehavior</c>; the read half feeds
/// the on-demand skill-edit proposal.
/// </summary>
/// <remarks>
/// <para>
/// Keyed DI: <c>"graph"</c> (default) and <c>"in_memory"</c> (for tests and ephemeral hosts), selected by
/// <c>SkillEvidenceConfig.StoreProvider</c>.
/// </para>
/// <para>
/// An implementation stamps each saved record with the caller's owner and tenant and fills
/// <see cref="SkillTurnEvidence.OwnerId"/> and <see cref="SkillTurnEvidence.TenantId"/> on read; a value
/// the caller set is ignored. Records are personal data: an implementation must be reachable by owner
/// erasure and export, and must stop returning a record after its <see cref="SkillTurnEvidence.ExpiresAt"/>.
/// </para>
/// </remarks>
public interface ISkillEvidenceStore
{
    /// <summary>Persists a record. Evidence IDs are unique; saving an existing ID overwrites it.</summary>
    Task<Result> SaveAsync(SkillTurnEvidence evidence, CancellationToken ct);

    /// <summary>
    /// Returns the records that name <see cref="SkillEvidenceSearchCriteria.SkillId"/> among their skills
    /// and were created inside the window and have not expired, newest first, up to the criteria's limit.
    /// The graph store limits results to the caller's tenant and owner scope; the in-memory store, a
    /// development store, does not filter by tenant or owner.
    /// </summary>
    Task<Result<IReadOnlyList<SkillTurnEvidence>>> SearchAsync(SkillEvidenceSearchCriteria criteria, CancellationToken ct);
}
