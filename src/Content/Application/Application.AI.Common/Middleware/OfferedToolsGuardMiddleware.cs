using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Application.AI.Common.Middleware;

/// <summary>
/// Stops the tool loop from running a call to a function the model was not offered on that call. With its
/// <see cref="InvokeFunctionAsync"/> set as the loop's <see cref="FunctionInvokingChatClient.FunctionInvoker"/>, such a
/// call is answered "not available" instead of being run, so the model can carry on. When the model was offered no
/// function at all, every call is answered the same way and the loop ends there.
/// </summary>
/// <remarks>
/// <para>
/// The tool loop (<see cref="FunctionInvokingChatClient"/>) matches each call the model makes against its own tool
/// list, not against the tools a middleware below it sent. So a middleware that withholds a function for one call
/// (the token ceiling, unmet skill prerequisites) does not stop the loop running it when the model names it anyway,
/// from a name it saw earlier. This guard closes that for every such middleware at once: it sits last before the
/// response cache, sees the options that actually go to the model, and tags each call to a function those options do
/// not offer (<see cref="IsWithheld"/>).
/// </para>
/// <para>
/// A tagged call is answered, not dropped. The loop writes no result for a call it skips, so skipping one call while
/// running the others would send the model a call with no result next round, which providers reject. Answering it
/// gives every call a result, and the model learns the tool is not available. The tag is kept beside the call (by
/// reference), never on it, so the guard changes no object the response cache saves or the provider is sent; a cached
/// reply is tagged afresh. (The loop itself marks each call it has processed informational, after the cache has saved
/// the reply.)
/// </para>
/// <para>
/// When no function is offered at all (past the token ceiling), letting the loop go round again would keep spending,
/// so the invoker also ends the loop (<see cref="FunctionInvocationContext.Terminate"/>) after answering. On the loop's
/// own last round it runs no call, so nothing reaches the invoker and those calls are left without a result, as the
/// loop always leaves them. A name the loop does not know at all never reaches the invoker either:
/// <see cref="FunctionInvokingChatClient.TerminateOnUnknownCalls"/> decides what happens to it.
/// </para>
/// <para>
/// The invoker is required: a pipeline that adds this guard without setting <see cref="InvokeFunctionAsync"/> on its
/// tool loop runs tagged calls like any other. Run calls concurrently
/// (<see cref="FunctionInvokingChatClient.AllowConcurrentInvocation"/>), as the agent factory does: when calls run one
/// at a time, the loop stops at the first call that ends it, so later calls in the same reply get no result.
/// </para>
/// <para>
/// Only functions are guarded (<see cref="AIFunctionDeclaration"/>): a tool the provider runs itself does not come back
/// as a call for the loop. Calls are tagged as each update passes, before the loop runs any of them, since the loop
/// runs a reply's calls only once the reply is complete.
/// </para>
/// </remarks>
public sealed class OfferedToolsGuardMiddleware : DelegatingChatClient
{
    private static readonly ConditionalWeakTable<FunctionCallContent, object> Withheld = new();

    // Why a call was tagged: its function was not offered while others were (answer, carry on), or no function was
    // offered at all (answer, then end the loop).
    private static readonly object NotOffered = new();
    private static readonly object NoneOffered = new();

    /// <summary>Initializes a new instance of the <see cref="OfferedToolsGuardMiddleware"/> class.</summary>
    /// <param name="innerClient">The client to wrap.</param>
    public OfferedToolsGuardMiddleware(IChatClient innerClient)
        : base(innerClient)
    {
    }

    /// <summary>
    /// Gets whether <paramref name="call"/> names a function the model was not offered on the call that produced it.
    /// </summary>
    /// <param name="call">A call from a reply that passed through this guard.</param>
    /// <returns><see langword="true"/> when the call must not run.</returns>
    public static bool IsWithheld(FunctionCallContent call) => Withheld.TryGetValue(call, out _);

    /// <summary>The result the model receives in place of running a withheld call.</summary>
    /// <param name="toolName">The function the model asked for.</param>
    /// <returns>The text returned as the call's result.</returns>
    public static string NotAvailable(string toolName) =>
        $"Error: tool '{toolName}' is not available for this step and did not run. Use only the tools offered to you now.";

    /// <summary>
    /// The tool loop's invoker for a pipeline that includes this guard: answers a withheld call with
    /// <see cref="NotAvailable"/>, ending the loop as well when the model was offered no function, and invokes every
    /// other call as the loop would.
    /// </summary>
    /// <param name="context">The invocation the tool loop is about to make.</param>
    /// <param name="cancellationToken">Cancels the invocation.</param>
    /// <returns>The function's result, or the not-available text.</returns>
    public static ValueTask<object?> InvokeFunctionAsync(
        FunctionInvocationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!Withheld.TryGetValue(context.CallContent, out var reason))
            return context.Function.InvokeAsync(context.Arguments, cancellationToken);

        if (ReferenceEquals(reason, NoneOffered))
            context.Terminate = true;
        return new ValueTask<object?>(NotAvailable(context.Function.Name));
    }

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var offered = OfferedFunctions(options);
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        foreach (var message in response.Messages)
            GuardCalls(message.Contents, offered);
        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var offered = OfferedFunctions(options);
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            GuardCalls(update.Contents, offered);
            yield return update;
        }
    }

    private static HashSet<string> OfferedFunctions(ChatOptions? options) =>
        options?.Tools is { Count: > 0 } tools
            ? tools.OfType<AIFunctionDeclaration>().Select(t => t.Name).ToHashSet(StringComparer.Ordinal)
            : [];

    private static void GuardCalls(IList<AIContent> contents, HashSet<string> offered)
    {
        foreach (var call in contents.OfType<FunctionCallContent>())
        {
            if (offered.Count == 0)
                Withheld.AddOrUpdate(call, NoneOffered);
            else if (!offered.Contains(call.Name))
                Withheld.AddOrUpdate(call, NotOffered);
        }
    }
}
