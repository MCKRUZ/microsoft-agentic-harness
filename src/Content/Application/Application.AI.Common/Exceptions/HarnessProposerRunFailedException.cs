using Application.Common.Exceptions;

namespace Application.AI.Common.Exceptions;

/// <summary>
/// Thrown by <see cref="Interfaces.MetaHarness.IHarnessProposer"/> when the proposer's agent run itself
/// failed, so there was no output to parse.
/// </summary>
/// <remarks>
/// Distinct from <see cref="HarnessProposalParsingException"/>: a failed run and an unreadable proposal have
/// different causes, and reporting the first as the second hid #1132 (every iteration after the first failed
/// to start, and each was recorded as unparseable output). The outer optimization loop catches both, marks the
/// candidate <c>HarnessCandidateStatus.Failed</c> and continues. The message carries only the run's stable
/// error code, never provider or model detail, because it reaches the learnings file and the next prompt.
/// </remarks>
public sealed class HarnessProposerRunFailedException : ApplicationExceptionBase
{
    /// <summary>Gets the stable error code the failed run reported.</summary>
    public string ErrorCode { get; }

    /// <summary>Initializes a new instance with the failed run's stable error code.</summary>
    /// <param name="errorCode">The stable code the run reported (for example <c>orchestration.run_failed</c>).</param>
    public HarnessProposerRunFailedException(string errorCode)
        : base($"The proposer run failed ({errorCode}).")
        => ErrorCode = errorCode;
}
