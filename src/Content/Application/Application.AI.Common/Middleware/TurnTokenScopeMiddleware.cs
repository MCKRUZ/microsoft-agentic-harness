using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Application.AI.Common.Middleware;

/// <summary>
/// Opens the token total for one user message (<see cref="TurnTokenSpend"/>), or joins the one already open when this
/// agent is a helper running inside another agent's tool. Sits outermost in the agent's chat pipeline, above the
/// tool loop, so every model call the loop makes for this message adds to the same total.
/// </summary>
/// <remarks>
/// On the streaming path the total is published again before every step of the inner stream. An async iterator
/// starts each step with its caller's execution context, so a value published once at the top would be gone by the
/// second step, and the tool loop's later calls would see no total at all.
/// </remarks>
public sealed class TurnTokenScopeMiddleware : DelegatingChatClient
{
    /// <summary>Initializes a new instance of the <see cref="TurnTokenScopeMiddleware"/> class.</summary>
    /// <param name="innerClient">The client to wrap: the agent's tool loop.</param>
    public TurnTokenScopeMiddleware(IChatClient innerClient)
        : base(innerClient)
    {
    }

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        // Async on purpose: an async method's changes to its execution context are undone when it returns, so the
        // total does not leak into the caller's next message. A synchronous pass-through would leak it.
        TurnTokenSpend.Publish(TurnTokenSpend.Current ?? new TurnTokenSpend());
        return await base.GetResponseAsync(messages, options, cancellationToken);
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var spend = TurnTokenSpend.Current ?? new TurnTokenSpend();
        TurnTokenSpend.Publish(spend);
        await using var updates = base.GetStreamingResponseAsync(messages, options, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            TurnTokenSpend.Publish(spend);
            if (!await updates.MoveNextAsync())
                yield break;
            yield return updates.Current;
        }
    }
}
