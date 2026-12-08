namespace Domain.AI.SkillEvidence;

/// <summary>
/// A privacy-filtered record of how the skills on one agent turn performed: which skills were in play and
/// how strongly, which tools ran and how each ended, and how the turn ended. The evidence base for later
/// proposing edits to a skill's <c>SKILL.md</c> from production use.
/// </summary>
/// <remarks>
/// <para>
/// Captured at the end of each turn by <c>SkillEvidenceCaptureBehavior</c>, with no model call. It sits
/// beside <see cref="WorkMemory.WorkEpisode"/> rather than extending it: a work episode is one user's
/// lesson corpus and keeps the raw user message, while skill evidence feeds a change that reaches every
/// user of a skill, so it keeps only redacted, structural data. The two cross-link through
/// <c>(ConversationId, TurnNumber)</c>.
/// </para>
/// <para>
/// No tool argument, tool output or assistant response is stored. The one piece of user text is
/// <see cref="TaskGist"/>, which is shortened and redacted before it is stored.
/// </para>
/// <para>
/// <see cref="OwnerId"/> and <see cref="TenantId"/> are read-side provenance: the store fills them from the
/// stored record, and a value a caller sets is overwritten or ignored.
/// </para>
/// </remarks>
public sealed record SkillTurnEvidence
{
    /// <summary>Unique identifier for this record. Also the pseudonymous handle a proposal cites.</summary>
    public required Guid EvidenceId { get; init; }

    /// <summary>The agent that ran the turn.</summary>
    public required string AgentId { get; init; }

    /// <summary>The conversation the turn belonged to.</summary>
    public required string ConversationId { get; init; }

    /// <summary>The 1-based turn number within the conversation.</summary>
    public required int TurnNumber { get; init; }

    /// <summary>When the turn completed.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>
    /// When the record expires: <see cref="CreatedAt"/> plus <c>SkillEvidenceConfig.RetentionDays</c>. A
    /// store stops returning the record after this and its retention sweep deletes it.
    /// </summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Every skill declared on the agent for this turn, with version and exposure.</summary>
    public required IReadOnlyList<SkillEvidenceSkill> Skills { get; init; }

    /// <summary>Every tool call the turn made, without arguments or output.</summary>
    public IReadOnlyList<SkillToolUse> ToolUses { get; init; } = [];

    /// <summary>The tool name of every call governance denied during the turn.</summary>
    public IReadOnlyList<string> DeniedToolNames { get; init; } = [];

    /// <summary>How the turn ended.</summary>
    public required SkillEvidenceOutcome Outcome { get; init; }

    /// <summary>
    /// The user's request, shortened to <c>SkillEvidenceConfig.TaskGistMaxChars</c> and passed through
    /// every redaction category before it is stored, so a later proposal can tell what kind of task this
    /// was without verbatim personal content.
    /// </summary>
    public required string TaskGist { get; init; }

    /// <summary>
    /// Whether the prompt-injection scanner flagged the request. A flagged record is kept for counting and
    /// incident response but is never shown to a proposer.
    /// </summary>
    public required bool TaskGistFlagged { get; init; }

    /// <summary>Prompt (input) tokens consumed across the turn's model calls.</summary>
    public required int InputTokens { get; init; }

    /// <summary>Completion (output) tokens produced across the turn's model calls.</summary>
    public required int OutputTokens { get; init; }

    /// <summary>The owner the stored record is attributed to; filled by the store, never by the caller.</summary>
    public string? OwnerId { get; init; }

    /// <summary>The tenant the stored record belongs to; filled by the store, never by the caller.</summary>
    public string? TenantId { get; init; }
}
