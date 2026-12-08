namespace Application.AI.Common.Evaluation.Models;

/// <summary>
/// The tool calls a turn made before it failed, <b>not redacted</b>. A failed turn never earns a score; this exists so
/// that what it attempted before failing is still reported.
/// </summary>
/// <remarks>
/// <para>
/// A separate type from <see cref="ToolCallEvidence"/> on purpose: a metric receives it only through
/// <see cref="Interfaces.IToolEvidenceMetric.ScoreFailedTurnAsync"/>, so it cannot be mistaken for the calls of a turn
/// that finished. The warnings on <see cref="ToolCallEvidence"/> apply here unchanged.
/// </para>
/// <para>
/// The calls are the ones the agent's model calls carried up to the failure: each call the model asked for, and each
/// result that was sent back to the model. A call whose result never arrived is kept without one.
/// </para>
/// </remarks>
public sealed class FailedTurnToolCallEvidence
{
    private readonly ToolCallEvidence _calls;

    private FailedTurnToolCallEvidence(ToolCallEvidence calls) => _calls = calls;

    /// <summary>
    /// Whether this shows every tool call the turn made before it failed. When false, a metric must not treat "not seen"
    /// as "did not happen". The reasons are the same as for <see cref="ToolCallEvidence.HasEveryCall"/>.
    /// </summary>
    public bool HasEveryCallBeforeTheFailure => _calls.HasEveryCall;

    /// <summary>
    /// Why this might not show every call the turn made before it failed; <see cref="ToolCallEvidenceGaps.None"/>
    /// exactly when <see cref="HasEveryCallBeforeTheFailure"/> is true.
    /// </summary>
    public ToolCallEvidenceGaps GapsBeforeTheFailure => _calls.Gaps;

    /// <summary>Marks the calls of a turn as the calls of a turn that failed.</summary>
    /// <param name="calls">What the turn did before it failed.</param>
    /// <returns>The failed turn's copy.</returns>
    public static FailedTurnToolCallEvidence From(ToolCallEvidence calls)
    {
        ArgumentNullException.ThrowIfNull(calls);
        return new FailedTurnToolCallEvidence(calls);
    }

    /// <summary>Returns the calls, in order. See <see cref="ToolCallEvidence"/>'s remarks before using what they hold.</summary>
    public IReadOnlyList<EvidencedToolCall> GetCalls() => _calls.GetCalls();
}
