namespace Application.AI.Common.Exceptions;

/// <summary>
/// Thrown when an AI provider cannot be used because of its configuration. Something it needs — endpoint, API
/// key, or a registered SDK client — is missing or unusable, or a setting must be removed.
/// <see cref="Interfaces.IChatClientFactory"/> throws it when it cannot create a chat client, and
/// <see cref="Factories.AgentFactory"/> when the provider is not available. A Claude client throws it on each
/// call when its API key or address cannot be used, or when <c>ANTHROPIC_CUSTOM_HEADERS</c> is set.
/// </summary>
/// <remarks>
/// The message is actionable and secret-free: it says which settings to fix or remove. Callers may surface it
/// to users in Development to explain why an agent turn failed; production paths should keep responses
/// generic to avoid leaking configuration detail.
/// Derives from <see cref="InvalidOperationException"/> because a not-configured provider is an invalid
/// operation — callers that already catch <see cref="InvalidOperationException"/> continue to work,
/// while callers that need the classification can match this more specific type.
/// </remarks>
public sealed class AiProviderNotConfiguredException : InvalidOperationException
{
    /// <summary>Initializes a new instance with an actionable, secret-free message.</summary>
    public AiProviderNotConfiguredException(string message) : base(message) { }

    /// <summary>
    /// Finds a settings error in an exception: the exception itself, or any of its causes, including every error
    /// in an <see cref="AggregateException"/>.
    /// </summary>
    /// <remarks>
    /// Use it wherever the error may have been wrapped on its way up. Only the returned error's own message is
    /// known to be free of secrets. A wrapper's message is not.
    /// </remarks>
    /// <param name="exception">The exception to search. May be null.</param>
    /// <returns>The first settings error found, or null when there is none.</returns>
    public static AiProviderNotConfiguredException? FindIn(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is AiProviderNotConfiguredException settingsError)
                return settingsError;

            if (current is AggregateException aggregate)
                return aggregate.InnerExceptions.Select(FindIn).FirstOrDefault(found => found is not null);
        }

        return null;
    }
}
