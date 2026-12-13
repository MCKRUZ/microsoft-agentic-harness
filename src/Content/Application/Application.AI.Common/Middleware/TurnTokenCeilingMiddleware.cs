using System.Diagnostics;
using System.Runtime.CompilerServices;
using Application.AI.Common.Extensions;
using Application.AI.Common.OpenTelemetry.Metrics;
using Domain.AI.Telemetry.Conventions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Application.AI.Common.Middleware;

/// <summary>
/// Holds one user message's tool loop to its token ceiling. It adds every model call's tokens to the message's total
/// (<see cref="TurnTokenSpend"/>), and once the total reaches the ceiling it sends the next call without the function
/// tools, so the model has nothing to call and gives its final answer.
/// </summary>
/// <remarks>
/// <para>
/// Sits directly below the function-invoking client, where it sees each model call of the loop. Removing the tools is
/// what that client itself does on its last round (<c>PrepareOptionsForLastIteration</c>): it drops every
/// <see cref="AIFunctionDeclaration"/>, keeps tools the provider runs itself, and clears the tool mode when nothing is
/// left. The loop then ends the ordinary way, with an answer and no error. A tool call the model makes anyway is
/// marked informational and not run. The caller's <see cref="ChatOptions"/> is never changed; a copy is sent.
/// </para>
/// <para>
/// A call counts the tokens <see cref="UsageDetailsExtensions.TotalTokens"/> reads from its reported usage: the
/// provider's total, or input plus output when it reports no total. Cache reads and writes a provider reports separately
/// (Claude, whose client reports no total) are not counted; a provider that includes cached input in its
/// input count (the OpenAI style) has it counted. The check runs before each call, so a message can go over by the
/// call that crosses the ceiling, plus the final answer. Helpers started side by side in one round of tool calls each
/// check the total before any of them has added to it, so each can go over by its own call plus its answer.
/// </para>
/// <para>
/// The first time the ceiling binds in a message it logs a warning and adds one to
/// <see cref="TokenUsageMetrics.TurnTokenCeilingReached"/>. A call made outside an open total (no
/// <see cref="TurnTokenScopeMiddleware"/> above) passes through unchanged.
/// </para>
/// </remarks>
public sealed class TurnTokenCeilingMiddleware : DelegatingChatClient
{
    private readonly int _maxTurnTokens;
    private readonly ILogger _logger;
    private readonly string _agentName;

    /// <summary>Initializes a new instance of the <see cref="TurnTokenCeilingMiddleware"/> class.</summary>
    /// <param name="innerClient">The client to wrap.</param>
    /// <param name="maxTurnTokens">The most tokens one message may spend before its tools are removed; positive.</param>
    /// <param name="logger">Logger for the warning when the ceiling binds.</param>
    /// <param name="agentName">
    /// The agent this pipeline serves, named in the warning and the counter; <c>unknown</c> when the agent has no name,
    /// as the factory's other middlewares name it.
    /// </param>
    public TurnTokenCeilingMiddleware(
        IChatClient innerClient,
        int maxTurnTokens,
        ILogger<TurnTokenCeilingMiddleware> logger,
        string? agentName)
        : base(innerClient)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTurnTokens);
        ArgumentNullException.ThrowIfNull(logger);
        _maxTurnTokens = maxTurnTokens;
        _logger = logger;
        _agentName = agentName ?? "unknown";
    }

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var spend = TurnTokenSpend.Current;
        var sent = WithinCeiling(spend, options);
        var response = await base.GetResponseAsync(messages, sent, cancellationToken);
        spend?.Add(response.Usage.TotalTokens());
        if (!ReferenceEquals(sent, options))
            foreach (var message in response.Messages)
                MarkCallsNotToRun(message.Contents);
        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var spend = TurnTokenSpend.Current;
        var sent = WithinCeiling(spend, options);
        await foreach (var update in base.GetStreamingResponseAsync(messages, sent, cancellationToken))
        {
            // Usage arrives as its own content item, usually in the last update; counted as it arrives so a
            // consumer that stops reading early still leaves the total right.
            foreach (var usage in update.Contents.OfType<UsageContent>())
                spend?.Add(usage.Details.TotalTokens());
            if (!ReferenceEquals(sent, options))
                MarkCallsNotToRun(update.Contents);
            yield return update;
        }
    }

    /// <summary>
    /// Marks the tool calls in a reply to a call sent without its tools as informational, so the tool loop does not
    /// run them.
    /// </summary>
    /// <remarks>
    /// The tool loop checks a call against its own tool list, not the one this middleware sent, so a model that asks
    /// for a tool it was not offered would otherwise have the call run and the loop go on. The library treats its own
    /// last round the same way: it does not run calls made then.
    /// </remarks>
    private static void MarkCallsNotToRun(IList<AIContent> contents)
    {
        foreach (var call in contents.OfType<FunctionCallContent>())
            call.InformationalOnly = true;
    }

    /// <summary>The options to send: unchanged below the ceiling, a copy without function tools at or above it.</summary>
    private ChatOptions? WithinCeiling(TurnTokenSpend? spend, ChatOptions? options)
    {
        if (spend is null || spend.Tokens < _maxTurnTokens || options?.Tools is not { Count: > 0 } tools)
            return options;

        var remaining = tools.Where(t => t is not AIFunctionDeclaration).ToList();
        if (remaining.Count == tools.Count)
            return options;

        ReportOnce(spend);
        var copy = options.Clone();
        copy.Tools = remaining.Count > 0 ? remaining : null;
        if (remaining.Count == 0)
            copy.ToolMode = null;
        return copy;
    }

    private void ReportOnce(TurnTokenSpend spend)
    {
        if (!spend.TryMarkCeilingReported())
            return;

        _logger.LogWarning(
            "Agent {AgentName}: this message has spent {Tokens} tokens, reaching its token ceiling of {Ceiling} "
            + "(AgentFramework:DefaultTokenBudget). Its tools are removed so it gives its final answer now. "
            + "Raise the budget if this cuts real work short.",
            _agentName,
            spend.Tokens,
            _maxTurnTokens);

        TokenUsageMetrics.TurnTokenCeilingReached.Add(1, new TagList { { AgentConventions.Name, _agentName } });
    }
}
