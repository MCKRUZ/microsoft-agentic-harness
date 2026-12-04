using Application.AI.Common.Exceptions;
using Polly.CircuitBreaker;

namespace Infrastructure.AI.Resilience;

/// <summary>
/// The providers that failed during one call to a <see cref="ResilientChatClient"/>, and the most useful cause.
/// </summary>
internal sealed class ChainFailures
{
    private readonly List<string> _providers = [];

    /// <summary>The providers that failed, in the order they failed.</summary>
    public IReadOnlyList<string> Providers => _providers;

    /// <summary>The failure that best explains what to fix, or null when no provider has failed.</summary>
    public Exception? Cause { get; private set; }

    /// <summary>Records a failure. It becomes the cause unless the current one is more useful.</summary>
    /// <param name="provider">The name of the provider that failed.</param>
    /// <param name="error">What it failed with.</param>
    public void Add(string provider, Exception error)
    {
        _providers.Add(provider);

        if (Cause is null || Usefulness(error) >= Usefulness(Cause))
            Cause = error;
    }

    /// <summary>
    /// Ranks a settings error first, even inside another error, because it says what to fix. Any other open
    /// breaker's error is last, because it only says that earlier calls failed, even when it wraps one of their
    /// errors.
    /// </summary>
    private static int Usefulness(Exception error)
    {
        if (AiProviderNotConfiguredException.FindIn(error) is not null)
            return 2;

        return error is BrokenCircuitException ? 0 : 1;
    }
}
