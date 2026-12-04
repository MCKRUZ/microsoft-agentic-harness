namespace Domain.AI.SkillEvidence;

/// <summary>
/// What the turn boundary can tell about how one tool call ended, from the call's own message pair.
/// </summary>
/// <remarks>
/// A governance denial and a tool's own reported failure both come back to the model as ordinary result
/// text, so at this layer they are indistinguishable from a success and record <see cref="Returned"/>.
/// Denials are recorded separately, per turn, from the governance trace
/// (<see cref="TurnSkillActivity.DeniedToolNames"/>). A tool's own non-throwing failure is not recorded.
/// </remarks>
public enum ToolUseStatus
{
    /// <summary>A result came back. It may be a success, a tool-reported failure, or a denial message.</summary>
    Returned,

    /// <summary>The call has no matching result in the turn (for example, the turn hit its iteration limit).</summary>
    NoResult,

    /// <summary>The tool threw while running.</summary>
    Threw
}
