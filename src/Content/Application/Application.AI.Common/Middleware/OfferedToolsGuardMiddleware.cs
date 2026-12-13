using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Application.AI.Common.Middleware;

/// <summary>
/// Stops the tool loop from running a call to a function the model was not offered on that call. When any call in a
/// reply names such a function, it marks every call in that reply informational, which the loop does not run.
/// </summary>
/// <remarks>
/// <para>
/// The tool loop (<see cref="FunctionInvokingChatClient"/>) matches each call the model makes against its own tool
/// list, not against the tools a middleware below it sent. So a middleware that withholds a function for one call
/// (the token ceiling, unmet skill prerequisites) does not stop the loop running it when the model names it anyway,
/// from a name it saw earlier. This guard closes that for every such middleware at once: it sits last before the
/// response cache, sees the options that actually go to the model, and marks each call to a function those options
/// do not offer.
/// </para>
/// <para>
/// It marks the whole reply, not only the bad call. The loop never writes a result for an informational call, so if it
/// ran the other calls and went round again, the next request would carry a call with no result, which providers
/// reject. Marking every call ends the loop instead, as the loop's own handling of an unknown function did. When the
/// reply streams, every update from the first one that carries a call is held back until the reply is complete, so the
/// decision covers every call before the loop sees any of them; the loop takes each call as its update arrives. Held
/// updates go on in the order they came, which the loop's own hold-back already imposed on everything above it.
/// </para>
/// <para>
/// Only functions are guarded (<see cref="AIFunctionDeclaration"/>): a tool the provider runs itself does not come back
/// as a call for the loop. The loop treats a call made on its own last round the same way, so this changes nothing
/// there.
/// </para>
/// </remarks>
public sealed class OfferedToolsGuardMiddleware : DelegatingChatClient
{
    /// <summary>Initializes a new instance of the <see cref="OfferedToolsGuardMiddleware"/> class.</summary>
    /// <param name="innerClient">The client to wrap.</param>
    public OfferedToolsGuardMiddleware(IChatClient innerClient)
        : base(innerClient)
    {
    }

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var offered = OfferedFunctions(options);
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        StopReplyIfAnyCallNotOffered(response.Messages.SelectMany(m => m.Contents), offered);
        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var offered = OfferedFunctions(options);
        var heldBack = new List<ChatResponseUpdate>();
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            if (heldBack.Count > 0 || update.Contents.OfType<FunctionCallContent>().Any())
                heldBack.Add(update);
            else
                yield return update;
        }

        StopReplyIfAnyCallNotOffered(heldBack.SelectMany(u => u.Contents), offered);
        foreach (var update in heldBack)
            yield return update;
    }

    private static HashSet<string> OfferedFunctions(ChatOptions? options) =>
        options?.Tools is { Count: > 0 } tools
            ? tools.OfType<AIFunctionDeclaration>().Select(t => t.Name).ToHashSet(StringComparer.Ordinal)
            : [];

    private static void StopReplyIfAnyCallNotOffered(IEnumerable<AIContent> contents, HashSet<string> offered)
    {
        var calls = contents.OfType<FunctionCallContent>().ToList();
        if (calls.TrueForAll(call => offered.Contains(call.Name)))
            return;

        foreach (var call in calls)
            call.InformationalOnly = true;
    }
}
