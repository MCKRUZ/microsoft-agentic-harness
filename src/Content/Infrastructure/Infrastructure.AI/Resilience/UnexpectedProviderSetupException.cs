using Application.AI.Common.Interfaces.Resilience;
using Domain.AI.Resilience;

namespace Infrastructure.AI.Resilience;

/// <summary>
/// Carries an unexpected error from setting up a fallback chain member out through its Polly pipeline to
/// <see cref="ResilientChatClient"/>, which stops the chain and rethrows the original error.
/// </summary>
/// <remarks>
/// The original error's type and wording cannot show that it happened during setup. Without this wrapper it would be
/// handled like an error from a call to the provider, and the next model's answer could hide it.
/// </remarks>
/// <param name="original">The error the setup failed with. It becomes the inner exception.</param>
internal sealed class UnexpectedProviderSetupException(Exception original)
    : Exception("Setting up a provider failed with an unexpected error.", original)
{
    /// <summary>
    /// Whether a setup error is one the chain must not work around: an error the classifier does not recognise,
    /// such as a code error, or a cancellation that is not a timeout.
    /// </summary>
    /// <remarks>
    /// Setup never gets a caller's token, so a cancellation during setup is never the caller's. That is why
    /// cancellations are checked here by type, and why the classifier gets no token. The chain's own time limit for
    /// setup is reported as a <see cref="TimeoutException"/>, so it is not unexpected.
    /// </remarks>
    /// <param name="classifier">Classifies the error.</param>
    /// <param name="error">The error the setup failed with.</param>
    public static bool IsUnexpected(IProviderErrorClassifier classifier, Exception error)
    {
        var kind = classifier.Classify(error, CancellationToken.None).Kind;

        return kind is ProviderFailureKind.Unknown or ProviderFailureKind.CallerCancelled
            || (error is OperationCanceledException && kind is not ProviderFailureKind.Transient);
    }
}
