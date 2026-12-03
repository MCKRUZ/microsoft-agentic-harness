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
/// Capture makes no model call. Stored records are erased with the rest of a user's data, and each one
/// expires <see cref="RetentionDays"/> after it was written, including a record saved with no owner.
/// </para>
/// </remarks>
public class SkillEvidenceConfig
{
    /// <summary>The largest task gist a deployment may configure.</summary>
    /// <remarks>
    /// The gist is the one piece of user text a record keeps, so raising the cap far enough would turn a
    /// short, redacted summary back into a transcript.
    /// </remarks>
    public const int MaxTaskGistChars = 1000;

    /// <summary>The longest retention period, in days, a deployment may configure.</summary>
    public const int MaxRetentionDays = 365;

    /// <summary>The <see cref="StoreProvider"/> value for the graph-backed store.</summary>
    public const string GraphStoreProvider = "graph";

    /// <summary>The <see cref="StoreProvider"/> value for the process-local in-memory store.</summary>
    public const string InMemoryStoreProvider = "in_memory";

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
    public string StoreProvider { get; set; } = GraphStoreProvider;

    /// <summary>
    /// The most characters of the user's request kept as the record's task gist. The text is redacted
    /// first and shortened after, so a redaction marker never reaches past the cap. Default 280, at most
    /// <see cref="MaxTaskGistChars"/>.
    /// </summary>
    public int TaskGistMaxChars { get; set; } = 280;

    /// <summary>
    /// How many days a record is kept after it was written; the store expires it after that. Default 30,
    /// at most <see cref="MaxRetentionDays"/>.
    /// </summary>
    public int RetentionDays { get; set; } = 30;
}
