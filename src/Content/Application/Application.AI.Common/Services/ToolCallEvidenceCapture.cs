using System.Runtime.CompilerServices;
using Application.AI.Common.Evaluation.Models;
using Application.AI.Common.Helpers;
using Microsoft.Extensions.AI;

namespace Application.AI.Common.Services;

/// <summary>
/// Carries one turn's <see cref="ToolCallEvidence"/> from the turn handler to the scorer that asked for it, without
/// putting it on the turn's result.
/// </summary>
/// <remarks>
/// <para>
/// The turn's result goes to live streams, stored conversations and background steps, so unredacted text must not be on
/// it. Instead, the scorer wraps the call in <see cref="RunAsync{TResult}"/>. The turn handler calls
/// <see cref="ClaimCurrent"/>, then <see cref="Watch"/> while its agent runs, then <see cref="Record"/> once the turn
/// has completed. When nobody is scoring, there is nothing to claim and no copy is made.
/// </para>
/// <para>
/// <b>Only one turn can claim it, once.</b> The handler claims it before running the agent, so a nested turn or a later
/// step cannot replace the outer turn's calls with its own. This is tracked on the shared object, not by clearing the
/// ambient value: a change to that value inside the handler would not reach the steps around it.
/// </para>
/// <para>
/// <b>Work it cannot see makes the copy incomplete.</b> A nested or later turn marks it by trying to claim it. A
/// capture opened inside another one marks the outer one, which is told nothing until the inner one closes. Other child
/// work, such as a delegated agent, marks it through <see cref="MarkUnseenWork"/>.
/// </para>
/// <para>
/// <b>A turn that does not complete gives a <see cref="FailedTurnToolCallEvidence"/> instead.</b> It holds what the
/// watched agent's model calls carried up to the moment the scorer stopped waiting, so it is made even when the turn
/// is still running at its deadline. A turn that recorded its calls and then failed gives them as a failed turn's. A
/// turn that was never watched gives neither.
/// </para>
/// <para>
/// When the scorer's call ends, the capture closes and lets go of its copy. Work that is still running, such as a turn
/// that timed out, can no longer claim it or add to it.
/// </para>
/// </remarks>
public sealed partial class ToolCallEvidenceCapture
{
    private static readonly AsyncLocal<ToolCallEvidenceCapture?> s_current = new();

    private readonly Lock _gate = new();
    private bool _claimed;
    private bool _closed;
    private ToolCallEvidenceGaps _gaps;
    private ToolCallEvidence? _evidence;

    private ToolCallEvidenceCapture()
    {
    }

    /// <summary>Whether a copy is held. Tests use it to check that the copy was let go.</summary>
    internal bool IsHoldingEvidence
    {
        get
        {
            lock (_gate)
                return _evidence is not null || _observation is not null;
        }
    }

    /// <summary>Runs <paramref name="dispatch"/> and returns its result with the tool calls its turn recorded.</summary>
    /// <param name="dispatch">Sends exactly one agent turn.</param>
    /// <param name="failedTurn">
    /// Receives the calls of a turn that did not complete, whether <paramref name="dispatch"/> returned or threw. It is
    /// never put on the exception, because exceptions are logged and reported. Null when the turn completed, was never
    /// watched, or no turn claimed the capture.
    /// </param>
    /// <returns>
    /// The result, and the evidence of a completed turn. The evidence is null when no turn claimed the capture, the turn
    /// did not complete, or it ran as a multi-agent turn.
    /// </returns>
    public static async Task<(TResult Result, ToolCallEvidence? Evidence)> RunAsync<TResult>(
        Func<Task<TResult>> dispatch, StrongBox<FailedTurnToolCallEvidence?>? failedTurn = null)
    {
        ArgumentNullException.ThrowIfNull(dispatch);

        MarkUnseenWork();
        var capture = new ToolCallEvidenceCapture();
        var completed = false;
        try
        {
            TResult result;
            using (AmbientScope.Begin(s_current, capture))
                result = await dispatch().ConfigureAwait(false);

            completed = true;
            var (evidence, failed) = capture.Close(dispatchThrew: false);
            Deliver(failedTurn, failed);
            return (result, evidence);
        }
        finally
        {
            if (!completed)
                Deliver(failedTurn, capture.Close(dispatchThrew: true).Failed);
        }
    }

    /// <summary>
    /// Claims the capture for the calling turn. Returns null when nobody is scoring, another turn has claimed it, or it
    /// has closed. If another turn has claimed it, the copy becomes incomplete, because it won't hold this turn's calls.
    /// </summary>
    public static ToolCallEvidenceCapture? ClaimCurrent() =>
        s_current.Value is { } capture && capture.TryClaim() ? capture : null;

    /// <summary>
    /// Keeps a copy of the claiming turn's tool calls, as the calls of a completed turn. Call it only once nothing in the
    /// turn can fail. Does nothing once the capture has closed.
    /// </summary>
    /// <param name="exchanges">The turn's extracted calls, before any treatment for saved records.</param>
    /// <param name="contents">The original content those calls were extracted from, to check that none is missing.</param>
    public void Record(IReadOnlyList<ToolExchange> exchanges, IEnumerable<AIContent> contents)
    {
        ArgumentNullException.ThrowIfNull(exchanges);
        ArgumentNullException.ThrowIfNull(contents);

        lock (_gate)
        {
            if (!_closed)
                _evidence = ToolCallEvidence.From(exchanges, contents);
        }
    }

    /// <summary>
    /// Marks the copy as incomplete because work is starting whose tool calls it will not hold. It can be called before
    /// or after <see cref="Record"/>, and does nothing when nobody is scoring.
    /// </summary>
    public static void MarkUnseenWork() => s_current.Value?.MarkIncomplete();

    private static void Deliver(StrongBox<FailedTurnToolCallEvidence?>? failedTurn, FailedTurnToolCallEvidence? failed)
    {
        if (failedTurn is not null)
            failedTurn.Value = failed;
    }

    // Kept apart from the evidence because the work can start before there is any.
    private void MarkIncomplete()
    {
        lock (_gate)
            _gaps |= ToolCallEvidenceGaps.UnseenWork;
    }

    private bool TryClaim()
    {
        lock (_gate)
        {
            if (_claimed || _closed)
            {
                _gaps |= _claimed ? ToolCallEvidenceGaps.ClaimedTwice : ToolCallEvidenceGaps.UnseenWork;
                return false;
            }

            _claimed = true;
            return true;
        }
    }

    private (ToolCallEvidence? Completed, FailedTurnToolCallEvidence? Failed) Close(bool dispatchThrew)
    {
        lock (_gate)
        {
            if (_closed)
                return (null, null);

            var completed = _evidence;
            var seen = _observation;
            _evidence = null;
            _observation = null;
            _closed = true;

            if (completed is not null && !dispatchThrew)
                return (Marked(completed), null);

            // A turn that recorded its calls and then failed reports exactly those calls.
            var calls = completed ?? seen?.ToEvidence();
            return (null, calls is null ? null : FailedTurnToolCallEvidence.From(Marked(calls)));
        }
    }

    private ToolCallEvidence Marked(ToolCallEvidence evidence) =>
        _gaps == ToolCallEvidenceGaps.None ? evidence : evidence.WithGaps(_gaps);
}
