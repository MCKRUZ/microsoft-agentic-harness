namespace Application.AI.Common.Evaluation.Models;

/// <summary>
/// Why a <see cref="ToolCallEvidence"/> might not show every tool call. A copy with none of these shows them all.
/// </summary>
/// <remarks>
/// A fixed list, so that a metric can report why its evidence was incomplete without printing anything from the calls.
/// More than one can apply.
/// </remarks>
[Flags]
public enum ToolCallEvidenceGaps
{
    /// <summary>Nothing is missing.</summary>
    None = 0,

    /// <summary>The turn made more than <see cref="ToolCallEvidence.MaxCalls"/> calls; only the earliest are kept.</summary>
    TooManyCalls = 1,

    /// <summary>A call or result could not be extracted or matched to its partner by a unique ID.</summary>
    UnmatchedCalls = 2,

    /// <summary>
    /// The turn held content of a kind that might show tool use but is not a plain call or result, such as a tool the
    /// model provider ran itself or a call that needed approval (see <see cref="ToolCallEvidence.CanShowToolUse"/>).
    /// </summary>
    UnrecognizedContent = 4,

    /// <summary>Work ran whose calls are not here, such as a delegated agent or a capture opened inside this one.</summary>
    UnseenWork = 8,

    /// <summary>
    /// A second turn tried to claim the capture after the first had: a nested turn, or the same turn run again by a
    /// retry or a replay. The copy holds only the first claimant's calls.
    /// </summary>
    ClaimedTwice = 16
}
