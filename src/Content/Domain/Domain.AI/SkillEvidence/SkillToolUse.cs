namespace Domain.AI.SkillEvidence;

/// <summary>
/// One tool call within a turn, reduced to what skill evidence needs: which tool, in what order, and how
/// it ended. Deliberately carries no arguments and no output, so no conversation content is stored.
/// </summary>
/// <param name="ToolName">The invoked tool's name.</param>
/// <param name="Status">How the call ended, as far as the turn boundary can tell.</param>
/// <param name="RoundOrdinal">The call's zero-based position among the turn's tool calls.</param>
public sealed record SkillToolUse(string ToolName, ToolUseStatus Status, int RoundOrdinal);
