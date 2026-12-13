using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Application.AI.Common.Middleware;

/// <summary>
/// Stops the tool loop from running a call to a function the model was not offered on that call. With its
/// <see cref="InvokeFunctionAsync"/> set as the loop's <see cref="FunctionInvokingChatClient.FunctionInvoker"/>, such a
/// call is answered "not available" instead of being run, so the model can carry on. When the model was offered no
/// function at all, every call is marked informational and the loop ends.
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
/// gives every call a result, and the model learns the tool is not available yet. The tag is kept beside the call
/// (by reference), never on it, so it is not serialized or sent to the provider; a cached reply is tagged afresh. The
/// informational mark below is a property of the call, so a streamed reply can be saved to the response cache with it.
/// </para>
/// <para>
/// When no function is offered at all (past the token ceiling, or the loop's own last round), answering would let the
/// loop go round again and keep spending, so every call is marked informational instead and the loop ends, as it does
/// on its last round. A name the loop does not know at all never reaches the invoker:
/// <see cref="FunctionInvokingChatClient.TerminateOnUnknownCalls"/> decides what happens to it.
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
    private static readonly object Tag = new();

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
        $"Error: tool '{toolName}' is not available yet. Use the tools offered to you now; it may become available once earlier steps are done.";

    /// <summary>
    /// The tool loop's invoker for a pipeline that includes this guard: answers a withheld call with
    /// <see cref="NotAvailable"/>, and invokes every other call as the loop would.
    /// </summary>
    /// <param name="context">The invocation the tool loop is about to make.</param>
    /// <param name="cancellationToken">Cancels the invocation.</param>
    /// <returns>The function's result, or the not-available text.</returns>
    public static ValueTask<object?> InvokeFunctionAsync(
        FunctionInvocationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return IsWithheld(context.CallContent)
            ? new ValueTask<object?>(NotAvailable(context.Function.Name))
            : context.Function.InvokeAsync(context.Arguments, cancellationToken);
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
                call.InformationalOnly = true;
            else if (!offered.Contains(call.Name))
                Withheld.AddOrUpdate(call, Tag);
        }
    }
}
