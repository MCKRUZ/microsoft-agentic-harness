namespace Domain.AI.SkillEvidence;

/// <summary>
/// The skill-relevant facts of one agent turn, as the turn handler observed them: which skills the model
/// loaded on demand, which tools it called and how each call ended, which calls governance denied, and how
/// the turn ended. Carried on the turn result for skill-evidence capture to read.
/// </summary>
/// <remarks>
/// Holds no conversation content: tool arguments and outputs are not carried, and the loaded-skill names
/// are the skill names the model passed to <c>load_skill</c>, which are configuration, not user text.
/// </remarks>
public sealed record TurnSkillActivity
{
    /// <summary>The activity of a turn that observed nothing (for example, a multi-agent turn).</summary>
    public static TurnSkillActivity Empty { get; } = new();

    /// <summary>The skill names the model passed to <c>load_skill</c> during the turn, in call order.</summary>
    public IReadOnlyList<string> LoadedSkillNames { get; init; } = [];

    /// <summary>Every tool call the turn made, in call order.</summary>
    public IReadOnlyList<SkillToolUse> ToolUses { get; init; } = [];

    /// <summary>
    /// The tool name of every call governance denied, in decision order. Kept apart from
    /// <see cref="ToolUses"/> because a denial reaches the model as ordinary result text, so the two lists
    /// cannot be paired call for call without guessing.
    /// </summary>
    public IReadOnlyList<string> DeniedToolNames { get; init; } = [];

    /// <summary>How the turn ended.</summary>
    public SkillEvidenceOutcome Outcome { get; init; } = SkillEvidenceOutcome.Succeeded;
}
