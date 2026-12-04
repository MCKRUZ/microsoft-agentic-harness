using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Application.AI.Common.Interfaces.Resilience;
using Application.AI.Common.OpenTelemetry.Metrics;
using Domain.AI.Resilience;
using Domain.AI.Telemetry.Conventions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.CircuitBreaker;

namespace Infrastructure.AI.Resilience;

/// <summary>
/// An <see cref="IChatClient"/> wrapper that iterates through an ordered provider fallback chain,
/// executing each provider through its own per-provider Polly resilience pipeline. Transparently
/// handles retries, circuit breaker tripping, provider failover, and <see cref="FallbackMetadata"/>
/// attachment to responses.
/// </summary>
/// <remarks>
/// <para>
/// The cross-provider fallback is a simple iteration loop, NOT a Polly fallback strategy.
/// Each provider's pipeline handles per-provider retry, circuit breaking, and timeout.
/// When a provider's pipeline throws (meaning all retries are exhausted or circuit is open),
/// the loop advances to the next provider.
/// </para>
/// <para>
/// <b>Only a provider's own circuit breaker can block a call to it.</b> The health monitor must not. It stores health
/// by name, so providers with the same name share it, and so do normal and streaming calls. A breaker also leaves the
/// open state only when a call reaches it after its break, so a skipped provider would never recover.
/// </para>
/// <para>
/// Thread-safe for concurrent calls — all mutable state is per-call (stack-local).
/// </para>
/// <para>
/// Streaming fallback note: if a provider fails mid-stream after yielding chunks, those chunks
/// are already delivered to the consumer. The next provider starts a fresh stream. Consumers
/// needing atomic responses should use <see cref="GetResponseAsync"/> instead.
/// </para>
/// <para>
/// <b>Not every failure is worth falling back on.</b> When
/// <see cref="IProviderErrorClassifier"/> reports a failure as fatal for the whole chain — a
/// rejected credential, an exhausted balance, a disabled account — the loop stops immediately
/// and throws <see cref="ProviderFatalErrorException"/>. Rotating providers cannot fix a cause
/// that lives in shared configuration; it only spends wall-clock and replaces an actionable
/// error with "all providers exhausted".
/// </para>
/// <para>
/// <b>A caller cancellation is not a provider failure at all.</b> When the classifier reports
/// <see cref="ProviderFailureClassification.IsCallerCancellation"/>, the loop stops immediately
/// and rethrows the original exception unchanged — no <see cref="ProviderFatalErrorException"/>,
/// no <see cref="ProviderExhaustedException"/>, no attempt at the next provider. Nobody is
/// waiting for a response, so advancing the chain would only spend wall-clock, and wrapping the
/// exception would misreport a withdrawal as a provider or chain failure.
/// </para>
/// <para>
/// <b>An unexpected error while setting up a provider stops the loop too.</b> The original exception is rethrown
/// unchanged, because another provider's answer would hide what is probably a code error.
/// </para>
/// <para>
/// When every provider fails, <see cref="ProviderExhaustedException"/> carries the most useful failure as its cause:
/// a settings error first, then any other failure, and an open breaker's error only when there is nothing else.
/// </para>
/// </remarks>
public sealed class ResilientChatClient : IChatClient
{
    /// <summary>Well-known key for <see cref="FallbackMetadata"/> in response additional properties.</summary>
    public const string FallbackMetadataKey = "FallbackMetadata";

    private static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(60);

    private readonly IReadOnlyList<ProviderEntry> _providers;
    private readonly IProviderHealthMonitor _healthMonitor;
    private readonly IProviderErrorClassifier _errorClassifier;
    private readonly ILogger<ResilientChatClient>? _logger;

    /// <summary>
    /// Creates a resilient chat client wrapping an ordered provider fallback chain.
    /// </summary>
    /// <param name="providers">Ordered provider entries. First is primary, rest are fallbacks.</param>
    /// <param name="healthMonitor">Supplies the circuit states reported in the response metadata. It never decides
    /// which providers are called.</param>
    /// <param name="errorClassifier">Decides whether a provider failure is worth falling back on.</param>
    /// <param name="logger">Optional logger.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="providers"/> is empty.</exception>
    public ResilientChatClient(
        IReadOnlyList<ProviderEntry> providers,
        IProviderHealthMonitor healthMonitor,
        IProviderErrorClassifier errorClassifier,
        ILogger<ResilientChatClient>? logger = null)
    {
        if (providers.Count == 0)
            throw new ArgumentException("At least one provider is required.", nameof(providers));

        ArgumentNullException.ThrowIfNull(errorClassifier);

        _providers = providers;
        _healthMonitor = healthMonitor;
        _errorClassifier = errorClassifier;
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var failures = new ChainFailures();

        foreach (var provider in _providers)
        {
            try
            {
                var response = await provider.Pipeline.ExecuteAsync(
                    async ct => await provider.Client.GetResponseAsync(messages, options, ct),
                    cancellationToken);

                AttachMetadata(response, provider.Name, failures.Providers);
                RecordAnswer(provider.Name, failures);

                return response;
            }
            catch (UnexpectedProviderSetupException ex)
            {
                RethrowOriginal(ex, provider.Name);
            }
            catch (Exception ex)
            {
                var classification = _errorClassifier.Classify(ex, cancellationToken);

                if (classification.IsCallerCancellation)
                    throw;

                if (TryBuildChainFatal(ex, classification, provider.Name, failures.Providers) is { } fatal)
                    throw fatal;

                _logger?.Log(LevelFor(ex), ex, "Provider {Provider} failed, attempting next", provider.Name);
                failures.Add(provider.Name, ex);
            }
        }

        throw CreateExhausted(failures);
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var failures = new ChainFailures();

        foreach (var provider in _providers)
        {
            if (await StartStreamAsync(provider, messages, options, failures, cancellationToken) is not { } stream)
                continue;

            // Null means the stream failed part way. False is a success, even for a stream with no updates.
            bool? hasUpdate = stream.HasFirst;

            await using (stream.Updates)
            {
                while (hasUpdate is true)
                {
                    yield return stream.Updates.Current;
                    hasUpdate = await MoveNextAsync(stream.Updates, provider.Name, failures, cancellationToken);
                }
            }

            if (hasUpdate is false)
            {
                RecordAnswer(provider.Name, failures);
                yield break;
            }
        }

        throw CreateExhausted(failures);
    }

    /// <summary>
    /// Starts one provider's stream and reads its first update. Returns null, with the failure recorded, when the
    /// chain should try the next provider.
    /// </summary>
    /// <remarks>
    /// Drives the FIRST network interaction (the real request) inside the resilience pipeline.
    /// <see cref="IChatClient.GetStreamingResponseAsync"/> only builds a lazy iterator and performs no I/O, so
    /// wrapping the bare call would leave retry, circuit breaker and timeout observing only instant successes.
    /// </remarks>
    private async Task<(IAsyncEnumerator<ChatResponseUpdate> Updates, bool HasFirst)?> StartStreamAsync(
        ProviderEntry provider, IEnumerable<ChatMessage> messages, ChatOptions? options,
        ChainFailures failures, CancellationToken cancellationToken)
    {
        IAsyncEnumerator<ChatResponseUpdate>? updates = null;
        try
        {
            var hasFirst = await provider.StreamPipeline.ExecuteAsync(async _ =>
            {
                // A retry re-invokes this delegate; dispose any enumerator from the prior attempt.
                await DisposeAsync(updates);
                updates = null;

                // Create the stream with the long-lived outer token, NOT Polly's per-attempt token: that token's
                // CancellationTokenSource is recycled once ExecuteAsync returns, but the caller reads the stream
                // after that.
                updates = provider.Client
                    .GetStreamingResponseAsync(messages, options, cancellationToken)
                    .GetAsyncEnumerator(cancellationToken);
                return await updates.MoveNextAsync();
            }, cancellationToken);

            return (updates!, hasFirst);
        }
        catch (UnexpectedProviderSetupException ex)
        {
            await DisposeAsync(updates);
            RethrowOriginal(ex, provider.Name);
        }
        catch (Exception ex)
        {
            // Build the decision before disposing, but act after: the failed attempt's enumerator must be released
            // whichever way this goes. TryBuildChainFatal returns null for a caller cancellation.
            var classification = _errorClassifier.Classify(ex, cancellationToken);
            var fatal = TryBuildChainFatal(ex, classification, provider.Name, failures.Providers);
            await DisposeAsync(updates);

            if (classification.IsCallerCancellation)
                throw;

            if (fatal is not null)
                throw fatal;

            _logger?.Log(LevelFor(ex), ex, "Stream initiation failed for provider {Provider}", provider.Name);
            failures.Add(provider.Name, ex);
        }

        return null;
    }

    /// <summary>
    /// Moves a started stream on. Returns null, with the failure recorded, when the chain should try the next
    /// provider. The caller disposes the stream.
    /// </summary>
    private async ValueTask<bool?> MoveNextAsync(
        IAsyncEnumerator<ChatResponseUpdate> updates,
        string providerName,
        ChainFailures failures,
        CancellationToken cancellationToken)
    {
        try
        {
            return await updates.MoveNextAsync();
        }
        catch (Exception ex)
        {
            var classification = _errorClassifier.Classify(ex, cancellationToken);

            if (classification.IsCallerCancellation)
                throw;

            if (TryBuildChainFatal(ex, classification, providerName, failures.Providers) is { } fatal)
                throw fatal;

            _logger?.Log(LevelFor(ex), ex, "Mid-stream failure for provider {Provider}", providerName);
            failures.Add(providerName, ex);
            return null;
        }
    }

    private static ValueTask DisposeAsync(IAsyncEnumerator<ChatResponseUpdate>? updates) =>
        updates?.DisposeAsync() ?? ValueTask.CompletedTask;

    /// <summary>
    /// Stops the chain with the error that setting up a provider failed with, as the same exception object. Another
    /// provider's answer, or a wrapper, could hide what is probably a code error.
    /// </summary>
    [DoesNotReturn]
    private void RethrowOriginal(UnexpectedProviderSetupException exception, string providerName)
    {
        var original = exception.InnerException!;
        _logger?.LogError(
            original, "Setting up provider {Provider} failed with an unexpected error, stopping the chain", providerName);
        ExceptionDispatchInfo.Throw(original);
    }

    /// <summary>An open breaker repeats for every call until its break ends, so it is not worth a warning.</summary>
    private static LogLevel LevelFor(Exception exception) =>
        exception is BrokenCircuitException ? LogLevel.Debug : LogLevel.Warning;

    /// <summary>Counts a fallback when another provider failed before this one answered.</summary>
    private static void RecordAnswer(string providerName, ChainFailures failures)
    {
        if (failures.Providers.Count > 0)
        {
            ResilienceMetrics.FallbackActivations.Add(1,
                new KeyValuePair<string, object?>(ResilienceConventions.ProviderName, providerName));
        }
    }

    /// <summary>Counts and creates the error for a call that every provider failed.</summary>
    private static ProviderExhaustedException CreateExhausted(ChainFailures failures)
    {
        ResilienceMetrics.DegradationEvents.Add(1);

        // There is always a cause: the chain is never empty, and it only moves on after recording a failure.
        return new ProviderExhaustedException(failures.Providers, DefaultRetryAfter, failures.Cause!);
    }

    /// <inheritdoc/>
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceType == typeof(ChatClientMetadata))
            return new ChatClientMetadata(nameof(ResilientChatClient));
        return null;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        foreach (var provider in _providers)
        {
            provider.Client.Dispose();
        }
    }

    /// <summary>
    /// Converts a failure into the exception that must abandon the chain, or
    /// <see langword="null"/> when the chain should continue to the next provider.
    /// </summary>
    /// <remarks>
    /// Takes the classification rather than re-deriving it from <paramref name="exception"/>:
    /// every call site already classifies the exception once to decide
    /// <see cref="ProviderFailureClassification.IsCallerCancellation"/>, and classifying twice
    /// per failed attempt would repeat the exception-chain walks and message scan for no
    /// reason.
    /// <para>
    /// The provider's own message is written to the log here and deliberately not carried on
    /// the thrown exception's message — provider error text has been observed to echo back
    /// credential fragments, and this exception may reach an API response.
    /// </para>
    /// </remarks>
    private ProviderFatalErrorException? TryBuildChainFatal(
        Exception exception,
        ProviderFailureClassification classification,
        string providerName,
        IReadOnlyList<string> failedProviders)
    {
        if (!classification.StopsChain)
            return null;

        // A replaced classifier can return a chain-fatal verdict with no reason code — the record
        // struct's constructor defaults it to null. Null-forgiving it here would hand a consumer
        // an exception whose non-nullable ReasonCode is null and whose sentence trails off at
        // "non-retryable error ()", failing at the moment the real error is being reported.
        var reasonCode = string.IsNullOrWhiteSpace(classification.ReasonCode)
            ? ProviderFatalReason.Configuration
            : classification.ReasonCode;

        var fatal = new ProviderFatalErrorException(
            providerName, reasonCode, exception, failedProviders);

        // Log the exception's own sentence rather than re-composing it. The operator-facing
        // wording then has exactly one author, and the log cannot drift from what the caller sees.
        _logger?.LogError(exception, "{FatalError} Provider message: {ProviderMessage}",
            fatal.Message, exception.Message);

        // The request failed outright, exactly as it does when the chain is exhausted, so it
        // belongs in the same counter — otherwise a fleet-wide bad credential looks like zero
        // degradation on the dashboard.
        ResilienceMetrics.DegradationEvents.Add(1);

        return fatal;
    }

    private void AttachMetadata(ChatResponse response, string activeProvider, IReadOnlyList<string> failedProviders)
    {
        var metadata = new FallbackMetadata
        {
            ActiveProvider = activeProvider,
            IsFallback = failedProviders.Count > 0,
            FailedProviders = failedProviders.ToArray(),
            DisabledCapabilities = ImmutableHashSet<string>.Empty,
            CircuitStates = _healthMonitor.GetAllProviderHealth()
        };

        response.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        response.AdditionalProperties[FallbackMetadataKey] = metadata;
    }

    /// <summary>
    /// Represents a single provider entry in the fallback chain with its associated
    /// resilience pipelines.
    /// </summary>
    /// <param name="Name">Logical provider identifier (e.g., "azure-openai", "anthropic").</param>
    /// <param name="Client">The underlying chat client for this provider.</param>
    /// <param name="Pipeline">The per-provider typed Polly pipeline for <see cref="GetResponseAsync"/> calls.</param>
    /// <param name="StreamPipeline">The per-provider non-generic Polly pipeline for stream initiation. Built via <see cref="ProviderResiliencePipelineBuilder.BuildForStreamInitiation"/>.</param>
    public sealed record ProviderEntry(
        string Name,
        IChatClient Client,
        ResiliencePipeline<ChatResponse> Pipeline,
        ResiliencePipeline StreamPipeline);
}
