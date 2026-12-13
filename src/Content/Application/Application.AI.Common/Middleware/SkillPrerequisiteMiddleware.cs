using Application.AI.Common.Interfaces.Skills;
using Application.AI.Common.Models;
using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using System.Runtime.CompilerServices;

namespace Application.AI.Common.Middleware;

/// <summary>
/// Chat client middleware that enforces skill prerequisites by dynamically filtering
/// tools from skills whose prerequisites haven't completed yet. Also detects when a
/// skill's completion tool has run and marks that skill as completed.
/// </summary>
/// <remarks>
/// <para>
/// Positioned in the chat client pipeline below the tool loop. Each call to the LLM re-evaluates prerequisite state,
/// so tools can unlock mid-turn as prerequisites complete.
/// </para>
/// <para>
/// A skill is considered complete when:
/// <list type="bullet">
///   <item>It has no <c>CompletionTool</c> declared (always complete), or</item>
///   <item>Its <c>CompletionTool</c> has been run by the tool loop (tracked via <see cref="ISkillCompletionTracker"/>):
///   the model asked for it in its last reply, and the loop's next call to the model ends with that call's result.
///   The result counts whatever it says, including an error or a refusal, except the "not available" answer a withheld
///   tool gets (<see cref="OfferedToolsGuardMiddleware"/>), since that tool did not run. Asking is not enough, because
///   the loop does not run every call the model asks for: not on its last round, not after the token ceiling, not a
///   withheld tool.
///   Nor is a result found anywhere else in the history: a saved conversation replays an unrun call with a placeholder
///   result, and a caller could supply one. So a completion tool that runs with no model call after it in that turn
///   (a tool that ends the loop, the loop stopping on repeated errors, the turn being cancelled) is not counted, and the
///   skill stays incomplete until the tool runs again.</item>
/// </list>
/// </para>
/// <para>
/// This middleware sits below the tool loop, which matches each call against its own tool list, not against the
/// tools sent here. A call to a withheld tool, which the model can name because it saw it earlier, is therefore
/// stopped further down, by <see cref="OfferedToolsGuardMiddleware"/>, which tags it before the reply reaches this
/// middleware; a tagged call is never remembered here, so its "not available" answer never completes a skill.
/// </para>
/// <para>
/// The calls waiting for a result are kept per user message (<see cref="TurnTokenSpend"/>), not on this instance. The
/// pipeline is built once per agent and reused, so another message calling the model between a call and its result
/// would otherwise discard the call, and the skill would never count as complete. Outside a message scope (a pipeline
/// built without <see cref="TurnTokenScopeMiddleware"/>) they are kept on this instance.
/// </para>
/// </remarks>
public sealed class SkillPrerequisiteMiddleware : DelegatingChatClient
{
    private readonly ISkillCompletionTracker _tracker;
    private readonly SkillPrerequisiteMap _map;
    private readonly string _conversationId;
    private readonly ILogger _logger;

    // The completion-tool calls in the model's last reply for each message, by call id: the loop's next call carries
    // their results if it ran them.
    private readonly ConditionalWeakTable<TurnTokenSpend, ConcurrentDictionary<string, string>> _pendingByMessage = new();
    private readonly ConcurrentDictionary<string, string> _pendingOutsideMessage = new(StringComparer.Ordinal);
    private readonly HashSet<string> _completionTools;

    /// <summary>
    /// Initializes a new instance of the <see cref="SkillPrerequisiteMiddleware"/> class.
    /// </summary>
    /// <param name="innerClient">The inner chat client to wrap.</param>
    /// <param name="tracker">Tracks which skills have completed per conversation.</param>
    /// <param name="map">Prerequisite metadata for all skills in this agent context.</param>
    /// <param name="conversationId">The conversation scope for tracking completions.</param>
    /// <param name="logger">Logger for prerequisite filtering diagnostics.</param>
    public SkillPrerequisiteMiddleware(
        IChatClient innerClient,
        ISkillCompletionTracker tracker,
        SkillPrerequisiteMap map,
        string conversationId,
        ILogger<SkillPrerequisiteMiddleware> logger)
        : base(innerClient)
    {
        ArgumentNullException.ThrowIfNull(tracker);
        ArgumentNullException.ThrowIfNull(map);
        _tracker = tracker;
        _map = map;
        _conversationId = conversationId;
        _logger = logger;
        _completionTools = map.Skills.Values
            .Select(entry => entry.CompletionTool)
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var (history, sent) = Prepare(messages, options);
        var response = await base.GetResponseAsync(history, sent, cancellationToken);
        foreach (var message in response.Messages)
            RememberCompletionCalls(message.Contents);
        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var (history, sent) = Prepare(messages, options);
        await foreach (var chunk in base.GetStreamingResponseAsync(history, sent, cancellationToken))
        {
            RememberCompletionCalls(chunk.Contents);
            yield return chunk;
        }
    }

    /// <summary>
    /// Records the skills whose completion tool has just run, then withholds the tools of skills still waiting on a
    /// prerequisite. In that order, so a skill that just completed unlocks its dependents on this same call.
    /// </summary>
    private (IList<ChatMessage> History, ChatOptions? Options) Prepare(
        IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var history = messages as IList<ChatMessage> ?? messages.ToList();
        DetectCompletions(history);
        return (history, FilterBlockedTools(options));
    }

    /// <summary>Remembers the completion-tool calls in a reply that the tool loop may run.</summary>
    private void RememberCompletionCalls(IList<AIContent> contents)
    {
        foreach (var call in contents.OfType<FunctionCallContent>())
        {
            if (!string.IsNullOrEmpty(call.CallId)
                && _completionTools.Contains(call.Name)
                && !OfferedToolsGuardMiddleware.IsWithheld(call))
                PendingCompletionCalls()[call.CallId] = call.Name;
        }
    }

    private ConcurrentDictionary<string, string> PendingCompletionCalls() =>
        TurnTokenSpend.Current is { } message
            ? _pendingByMessage.GetValue(message, _ => new ConcurrentDictionary<string, string>(StringComparer.Ordinal))
            : _pendingOutsideMessage;

    private ChatOptions? FilterBlockedTools(ChatOptions? options)
    {
        if (options?.Tools is not { Count: > 0 })
            return options;

        var blockedTools = GetBlockedToolNames();
        if (blockedTools.Count == 0)
            return options;

        var filtered = options.Tools.Where(t => !blockedTools.Contains(t.Name)).ToList();

        if (filtered.Count == options.Tools.Count)
            return options;

        _logger.LogInformation(
            "[Prerequisites] Withheld {BlockedCount} tool(s) from skills with unmet prerequisites: {BlockedTools}",
            options.Tools.Count - filtered.Count,
            string.Join(", ", blockedTools));

        var cloned = options.Clone();
        cloned.Tools = filtered;
        return cloned;
    }

    private HashSet<string> GetBlockedToolNames()
    {
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in _map.Skills.Values)
        {
            if (entry.Prerequisites.Count == 0)
                continue;

            var allPrereqsMet = entry.Prerequisites.All(prereqId =>
            {
                if (_map.Skills.TryGetValue(prereqId, out var prereqEntry)
                    && prereqEntry.CompletionTool is null)
                    return true;

                return _tracker.IsCompleted(_conversationId, prereqId);
            });

            if (!allPrereqsMet)
            {
                foreach (var toolName in entry.ToolNames)
                    blocked.Add(toolName);
            }
        }

        return blocked;
    }

    /// <summary>
    /// Marks complete each skill whose completion tool the loop has just run: a completion call from the model's last
    /// reply whose result is among the tool results that end this call's messages, where the loop appends them.
    /// </summary>
    private void DetectCompletions(IList<ChatMessage> history)
    {
        var pending = PendingCompletionCalls();
        if (pending.IsEmpty)
            return;

        var toolsRun = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = history.Count - 1; i >= 0 && history[i].Role == ChatRole.Tool; i--)
        {
            foreach (var result in history[i].Contents.OfType<FunctionResultContent>())
            {
                if (pending.TryGetValue(result.CallId, out var toolName))
                    toolsRun.Add(toolName);
            }
        }

        // Only the last reply's calls can be run by this call's loop; a call left out has not run and never will.
        pending.Clear();
        MarkCompletedSkills(toolsRun);
    }

    private void MarkCompletedSkills(HashSet<string> toolsRun)
    {
        if (toolsRun.Count == 0)
            return;

        foreach (var entry in _map.Skills.Values)
        {
            if (entry.CompletionTool is null)
                continue;

            if (toolsRun.Contains(entry.CompletionTool)
                && !_tracker.IsCompleted(_conversationId, entry.SkillId))
            {
                _tracker.MarkCompleted(_conversationId, entry.SkillId);

                _logger.LogInformation(
                    "[Prerequisites] Skill '{SkillId}' marked complete via tool '{CompletionTool}'",
                    entry.SkillId, entry.CompletionTool);
            }
        }
    }
}
