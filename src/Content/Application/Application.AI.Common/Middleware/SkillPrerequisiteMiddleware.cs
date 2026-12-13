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
/// Positioned in the chat client pipeline below the tool loop, as the last middleware before the distributed
/// cache. Each call to the LLM re-evaluates prerequisite
/// state, so tools can unlock mid-turn as prerequisites complete.
/// </para>
/// <para>
/// A skill is considered complete when:
/// <list type="bullet">
///   <item>It has no <c>CompletionTool</c> declared (always complete), or</item>
///   <item>Its <c>CompletionTool</c> has been run by the tool loop (tracked via <see cref="ISkillCompletionTracker"/>):
///   the model asked for it in its last reply, and the loop's next call to the model ends with that call's result.
///   The result counts whatever it says, including an error or a refusal. Asking is not enough, because the loop does
///   not run every call the model asks for: not on its last round, not after the token ceiling, not a withheld tool.
///   Nor is a result found anywhere else in the history: a saved conversation replays an unrun call with a placeholder
///   result, and a caller could supply one. So a completion tool that runs with no model call after it in that turn
///   (a tool that ends the loop, the loop stopping on repeated errors, the turn being cancelled) is not counted, and the
///   skill stays incomplete until the tool runs again.</item>
/// </list>
/// </para>
/// <para>
/// This middleware sits below the tool loop, which matches each call against its own tool list, not against the
/// tools sent here. So a call to a withheld tool, which the model can name because it saw it earlier, is marked
/// informational; otherwise the loop would run it and the prerequisite would not hold.
/// </para>
/// </remarks>
public sealed class SkillPrerequisiteMiddleware : DelegatingChatClient
{
    private readonly ISkillCompletionTracker _tracker;
    private readonly SkillPrerequisiteMap _map;
    private readonly string _conversationId;
    private readonly ILogger _logger;

    // The completion-tool calls in the model's last reply through this middleware, by call id: the loop's next call
    // carries their results if it ran them.
    private readonly ConcurrentDictionary<string, string> _pendingCompletionCalls = new(StringComparer.Ordinal);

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
    }

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var history = messages as IList<ChatMessage> ?? messages.ToList();
        DetectCompletions(history);
        var blockedTools = GetBlockedToolNames();
        options = FilterBlockedTools(options, blockedTools);

        var response = await base.GetResponseAsync(history, options, cancellationToken);

        foreach (var message in response.Messages)
            ObserveReply(message.Contents, blockedTools);

        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var history = messages as IList<ChatMessage> ?? messages.ToList();
        DetectCompletions(history);
        var blockedTools = GetBlockedToolNames();
        options = FilterBlockedTools(options, blockedTools);

        await foreach (var chunk in base.GetStreamingResponseAsync(history, options, cancellationToken))
        {
            ObserveReply(chunk.Contents, blockedTools);
            yield return chunk;
        }
    }

    /// <summary>
    /// Marks the calls a reply makes to withheld tools as informational, so the tool loop does not run them, and
    /// remembers the completion-tool calls it may run.
    /// </summary>
    private void ObserveReply(IList<AIContent> contents, HashSet<string> blockedTools)
    {
        foreach (var call in contents.OfType<FunctionCallContent>())
        {
            if (blockedTools.Contains(call.Name))
                call.InformationalOnly = true;
            else if (!string.IsNullOrEmpty(call.CallId) && IsCompletionTool(call.Name))
                _pendingCompletionCalls[call.CallId] = call.Name;
        }
    }

    private bool IsCompletionTool(string toolName) =>
        _map.Skills.Values.Any(entry =>
            string.Equals(entry.CompletionTool, toolName, StringComparison.OrdinalIgnoreCase));

    private ChatOptions? FilterBlockedTools(ChatOptions? options, HashSet<string> blockedTools)
    {
        if (options?.Tools is not { Count: > 0 } || blockedTools.Count == 0)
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
        if (_pendingCompletionCalls.IsEmpty)
            return;

        var toolsRun = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = history.Count - 1; i >= 0 && history[i].Role == ChatRole.Tool; i--)
        {
            foreach (var result in history[i].Contents.OfType<FunctionResultContent>())
            {
                if (_pendingCompletionCalls.TryGetValue(result.CallId, out var toolName))
                    toolsRun.Add(toolName);
            }
        }

        // Only the last reply's calls can be run by this call's loop; a call left out has not run and never will.
        _pendingCompletionCalls.Clear();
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
