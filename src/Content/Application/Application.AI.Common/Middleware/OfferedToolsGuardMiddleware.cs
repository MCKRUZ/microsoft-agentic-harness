using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Application.AI.Common.Middleware;

/// <summary>
/// Stops the tool loop from running a call to a function the model was not offered on that call. It marks such a
/// call informational, which the loop does not run.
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
        foreach (var message in response.Messages)
            MarkCallsNotOffered(message.Contents, offered);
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
            MarkCallsNotOffered(update.Contents, offered);
            yield return update;
        }
    }

    private static HashSet<string> OfferedFunctions(ChatOptions? options) =>
        options?.Tools is { Count: > 0 } tools
            ? tools.OfType<AIFunctionDeclaration>().Select(t => t.Name).ToHashSet(StringComparer.Ordinal)
            : [];

    private static void MarkCallsNotOffered(IList<AIContent> contents, HashSet<string> offered)
    {
        foreach (var call in contents.OfType<FunctionCallContent>())
        {
            if (!offered.Contains(call.Name))
                call.InformationalOnly = true;
        }
    }
}
