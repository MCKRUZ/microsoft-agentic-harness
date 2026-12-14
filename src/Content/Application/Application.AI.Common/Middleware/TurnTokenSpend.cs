using Application.AI.Common.Services;

namespace Application.AI.Common.Middleware;

/// <summary>
/// The tokens one user message has spent so far, across every model call its tool loop makes, including the calls of
/// any helper agent that runs inside one of its tools.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="TurnTokenScopeMiddleware"/> opens one per message and publishes it as <see cref="Current"/> for the
/// calls beneath it; <see cref="TurnTokenCeilingMiddleware"/> adds each call's usage to it and compares the total with
/// the turn's ceiling. The agent pipeline is built once per agent and reused across messages, so the total cannot live
/// on a middleware instance.
/// </para>
/// <para>
/// It is ambient (<see cref="AsyncLocal{T}"/>) rather than passed in <c>ChatOptions</c> so that a helper agent run
/// inside a tool finds its parent's total and spends from it: the parent's tool call flows its execution context into
/// the helper, while a fresh <c>ChatOptions</c> carries nothing across. Each publication is scoped
/// (<see cref="Begin"/>), so two messages run one after the other never share a total.
/// </para>
/// <para>
/// It is not <c>LlmUsageCapture</c>, the per-turn usage record the turn handlers report from: that one is set only by
/// some handlers and replaced for each delegated helper, so it holds no live total a helper shares with its parent.
/// The two can differ, as they count cache reads differently.
/// </para>
/// </remarks>
public sealed class TurnTokenSpend
{
    private static readonly AsyncLocal<TurnTokenSpend?> Ambient = new();

    private long _tokens;
    private int _ceilingReported;

    /// <summary>Gets the total open for the current message, or <see langword="null"/> outside one.</summary>
    public static TurnTokenSpend? Current => Ambient.Value;

    /// <summary>Gets the tokens spent so far.</summary>
    public long Tokens => Interlocked.Read(ref _tokens);

    /// <summary>Adds one call's tokens to the total.</summary>
    /// <param name="tokens">The tokens the call used; negative values are ignored.</param>
    public void Add(long tokens)
    {
        if (tokens > 0)
            Interlocked.Add(ref _tokens, tokens);
    }

    /// <summary>
    /// Marks that the ceiling has been reported for this message, so the warning and the counter fire once per message
    /// however many agents and calls share it.
    /// </summary>
    /// <returns><see langword="true"/> the first time only.</returns>
    public bool TryMarkCeilingReported() => Interlocked.Exchange(ref _ceilingReported, 1) == 0;

    /// <summary>Publishes <paramref name="spend"/> as <see cref="Current"/> until the returned handle is disposed.</summary>
    /// <param name="spend">The total to publish.</param>
    /// <returns>A handle that restores the previous total.</returns>
    internal static IDisposable Begin(TurnTokenSpend spend) => AmbientScope.Begin(Ambient, spend);
}
