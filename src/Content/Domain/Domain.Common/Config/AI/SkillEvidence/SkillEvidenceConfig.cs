namespace Domain.Common.Config.AI.SkillEvidence;

/// <summary>
/// Configuration for skill-evidence capture: the per-turn record of how each skill performed, kept so a
/// later, on-demand pass can propose edits to a skill from production use.
/// </summary>
/// <remarks>
/// <para>
/// Off by default, and doubly so: <see cref="Enabled"/> must be true <em>and</em> the turn's tenant must be
/// listed in <see cref="ContributingTenants"/> (or <see cref="IncludeUntenantedTurns"/> set for a turn with
/// no tenant). A skill edit reaches every user of that skill, so a tenant's usage counts as evidence only
/// once that tenant has been opted in.
/// </para>
/// <para>
/// Capture makes no model call. Stored records are erased with the rest of a user's data and expire with
/// the knowledge graph's personal-knowledge retention period.
/// </para>
/// </remarks>
public class SkillEvidenceConfig
{
    /// <summary>Whether skill-evidence capture runs at all. Default <see langword="false"/>.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The tenant ids whose turns count as evidence. Empty, the default, captures nothing. Compared
    /// case-insensitively against the turn's canonical tenant id.
    /// </summary>
    public IReadOnlyList<string> ContributingTenants { get; set; } = [];

    /// <summary>
    /// Whether a turn with no tenant (a single-tenant deployment, or a call made outside any tenant)
    /// counts as evidence. Default <see langword="false"/>.
    /// </summary>
    public bool IncludeUntenantedTurns { get; set; }

    /// <summary>The keyed store implementation: <c>"graph"</c> (default) or <c>"in_memory"</c>.</summary>
    public string StoreProvider { get; set; } = "graph";

    /// <summary>
    /// The most characters of the user's request kept, before redaction, as the record's task gist.
    /// Default 280.
    /// </summary>
    public int TaskGistMaxChars { get; set; } = 280;
}
