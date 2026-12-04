using Application.AI.Common.Evaluation.Models;
using Application.AI.Common.Helpers;
using Application.AI.Common.Middleware;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Application.AI.Common.Services;

// How a capture sees the calls of a turn that fails: the claiming turn arms it for its own agent's
// ToolCallEvidenceObserver, which reports every message of the agent's model calls while the turn runs.
public sealed partial class ToolCallEvidenceCapture
{
    private static readonly AsyncLocal<Watcher?> s_watching = new();

    private Observation? _observation;

    /// <summary>
    /// Lets <paramref name="capture"/> see the model calls of <paramref name="agent"/> for as long as the returned handle
    /// is held, so that the calls of a turn that fails can still be reported.
    /// </summary>
    /// <param name="capture">
    /// The capture the turn claimed, or null when it claimed none. Null still matters: it stops this turn's agent from
    /// reporting to a capture that an enclosing turn armed.
    /// </param>
    /// <param name="agent">The agent about to run the turn.</param>
    /// <param name="input">
    /// The messages the turn sends. Their content comes from earlier turns, so it is never counted as this turn's.
    /// </param>
    /// <returns>A handle that stops the watching when disposed. The capture keeps what it saw.</returns>
    /// <remarks>
    /// Nothing is watched when the agent has no <see cref="ToolCallEvidenceObserver"/>. A failed turn then gives no copy,
    /// because seeing nothing must not read as "no calls".
    /// </remarks>
    public static IDisposable Watch(ToolCallEvidenceCapture? capture, AIAgent agent, IEnumerable<ChatMessage> input)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(input);

        var observer = capture is null ? null : agent.GetService<ToolCallEvidenceObserver>();
        var watcher = observer is not null && capture!.TryStartObserving(input) ? new Watcher(capture, observer) : null;
        return AmbientScope.Begin(s_watching, watcher);
    }

    /// <summary>Reports the content of messages that <paramref name="observer"/> passed on.</summary>
    internal static void Observe(ToolCallEvidenceObserver observer, IEnumerable<ChatMessage> messages)
    {
        if (WatchedBy(observer) is { } capture)
            capture.Add(messages.SelectMany(message => message.Contents));
    }

    /// <summary>Reports content that <paramref name="observer"/> passed on.</summary>
    internal static void Observe(ToolCallEvidenceObserver observer, IEnumerable<AIContent> contents)
    {
        if (WatchedBy(observer) is { } capture)
            capture.Add(contents);
    }

    private static ToolCallEvidenceCapture? WatchedBy(ToolCallEvidenceObserver observer) =>
        s_watching.Value is { } watcher && ReferenceEquals(watcher.Observer, observer) ? watcher.Capture : null;

    private bool TryStartObserving(IEnumerable<ChatMessage> input)
    {
        var observation = new Observation(input);
        lock (_gate)
        {
            if (_closed || _observation is not null)
                return false;

            _observation = observation;
            return true;
        }
    }

    private void Add(IEnumerable<AIContent> contents)
    {
        lock (_gate)
        {
            if (!_closed)
                _observation?.Add(contents);
        }
    }

    private sealed record Watcher(ToolCallEvidenceCapture Capture, ToolCallEvidenceObserver Observer);

    /// <summary>The content one turn's model calls carried, in the order it was seen, each piece once.</summary>
    private sealed class Observation
    {
        private readonly HashSet<AIContent> _input = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<AIContent> _seen = new(ReferenceEqualityComparer.Instance);
        private readonly List<AIContent> _contents = [];

        public Observation(IEnumerable<ChatMessage> input) =>
            _input.UnionWith(input.SelectMany(message => message.Contents));

        // Each request repeats the calls and results of the rounds before it, so a piece is kept the first time only.
        public void Add(IEnumerable<AIContent> contents)
        {
            foreach (var content in contents)
            {
                if (ToolCallEvidence.CanShowToolUse(content) && !_input.Contains(content) && _seen.Add(content))
                    _contents.Add(content);
            }
        }

        public ToolCallEvidence ToEvidence()
        {
            var exchanges = _contents.Count == 0
                ? []
                : ToolCallTranscriptExtractor.Extract(
                    [new ChatMessage(ChatRole.Assistant, [.. _contents])], NullLogger.Instance);
            return ToolCallEvidence.From(exchanges, _contents);
        }
    }
}
