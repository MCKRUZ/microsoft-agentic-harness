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
/// <see cref="ClaimCurrent"/>, then <see cref="Record"/>. When nobody is scoring, there is nothing to claim and no copy
/// is made.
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
/// When the scorer's call ends, the capture closes and lets go of its copy. Work that is still running, such as a turn
/// that timed out, can no longer claim it or add to it.
/// </para>
/// </remarks>
public sealed class ToolCallEvidenceCapture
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
                return _evidence is not null;
        }
    }

    /// <summary>Runs <paramref name="dispatch"/> and returns its result with the tool calls its turn recorded.</summary>
    /// <param name="dispatch">Sends exactly one agent turn.</param>
    /// <returns>
    /// The result, and the evidence. The evidence is null when no turn claimed the capture or the turn recorded nothing,
    /// for example because it was refused, failed, or ran as a multi-agent turn.
    /// </returns>
    public static async Task<(TResult Result, ToolCallEvidence? Evidence)> RunAsync<TResult>(
        Func<Task<TResult>> dispatch)
    {
        ArgumentNullException.ThrowIfNull(dispatch);

        MarkUnseenWork();
        var capture = new ToolCallEvidenceCapture();
        try
        {
            TResult result;
            using (AmbientScope.Begin(s_current, capture))
                result = await dispatch().ConfigureAwait(false);

            return (result, capture.Close());
        }
        finally
        {
            capture.Close();
        }
    }

    /// <summary>
    /// Claims the capture for the calling turn. Returns null when nobody is scoring, another turn has claimed it, or it
    /// has closed. If another turn has claimed it, the copy becomes incomplete, because it won't hold this turn's calls.
    /// </summary>
    public static ToolCallEvidenceCapture? ClaimCurrent() =>
        s_current.Value is { } capture && capture.TryClaim() ? capture : null;

    /// <summary>Keeps a copy of the claiming turn's tool calls. Does nothing once the capture has closed.</summary>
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

    private ToolCallEvidence? Close()
    {
        lock (_gate)
        {
            var evidence = _gaps == ToolCallEvidenceGaps.None ? _evidence : _evidence?.WithGaps(_gaps);
            _evidence = null;
            _closed = true;
            return evidence;
        }
    }
}
