using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Resilience;
using Domain.AI.Resilience;
using Domain.Common.Config;
using Domain.Common.Config.AI.Resilience;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly.CircuitBreaker;

namespace Infrastructure.AI.Resilience;

/// <summary>
/// Composes a <see cref="ResilientChatClient"/> from the configured fallback chain.
/// Reads provider entries from <see cref="ResilienceConfig.FallbackChain"/>, creates
/// raw <see cref="IChatClient"/> instances via <see cref="IChatClientFactory"/>,
/// wraps each in a per-provider Polly resilience pipeline, and caches the result.
/// </summary>
/// <remarks>
/// <para>
/// When <see cref="ResilienceConfig.Enabled"/> is false, returns the primary provider's
/// raw client directly — no Polly wrapping, no fallback chain, no overhead.
/// </para>
/// <para>
/// The client is built on first use. Callers at the same time share one build, and a successful build is kept, so
/// changes to the fallback chain or its resilience settings then need a restart. A failed build is not kept. The next
/// call tries again.
/// </para>
/// <para>
/// A chain member whose client cannot be created does not fail the chain. A <see cref="DeferredChatClient"/> takes
/// its place and tries again when it is called. The exception is an unexpected error (see
/// <see cref="UnexpectedProviderSetupException.IsUnexpected"/>), which fails the whole build, because a backup's
/// answer would hide it.
/// </para>
/// </remarks>
public sealed class ResilientChatClientProvider : IResilientChatClientProvider
{
    private readonly IChatClientFactory _chatClientFactory;
    private readonly IOptionsMonitor<ResilienceConfig> _resilienceConfig;
    private readonly IOptionsMonitor<AppConfig> _appConfig;
    private readonly PollyProviderHealthMonitor _healthMonitor;
    private readonly IProviderErrorClassifier _errorClassifier;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ResilientChatClientProvider> _logger;
    private readonly SharedBuild<IChatClient> _sharedClient;

    /// <summary>Creates a new resilient chat client provider.</summary>
    /// <param name="chatClientFactory">Factory for creating raw per-provider clients.</param>
    /// <param name="resilienceConfig">Resilience configuration from Options pattern.</param>
    /// <param name="appConfig">App configuration — used to honor the configured agent framework when resilience is disabled.</param>
    /// <param name="healthMonitor">Concrete health monitor for <see cref="PollyProviderHealthMonitor.ReportStateChange"/> wiring.</param>
    /// <param name="errorClassifier">Decides what the pipelines retry, count, and fall back on.</param>
    /// <param name="loggerFactory">Logger factory for creating typed loggers for composed clients.</param>
    /// <param name="logger">Logger for chain composition events.</param>
    public ResilientChatClientProvider(
        IChatClientFactory chatClientFactory,
        IOptionsMonitor<ResilienceConfig> resilienceConfig,
        IOptionsMonitor<AppConfig> appConfig,
        PollyProviderHealthMonitor healthMonitor,
        IProviderErrorClassifier errorClassifier,
        ILoggerFactory loggerFactory,
        ILogger<ResilientChatClientProvider> logger)
    {
        _chatClientFactory = chatClientFactory;
        _resilienceConfig = resilienceConfig;
        _appConfig = appConfig;
        _healthMonitor = healthMonitor;
        _errorClassifier = errorClassifier;
        _loggerFactory = loggerFactory;
        _logger = logger;
        _sharedClient = new SharedBuild<IChatClient>(BuildClientAsync);
    }

    /// <inheritdoc/>
    public Task<IChatClient> GetResilientChatClientAsync(CancellationToken ct = default) =>
        _sharedClient.GetAsync(ct);

    private Task<IChatClient> BuildClientAsync()
    {
        var config = _resilienceConfig.CurrentValue;

        return config.Enabled ? ComposeChainAsync(config) : CreatePrimaryClientAsync();
    }

    private async Task<IChatClient> CreatePrimaryClientAsync()
    {
        // Honor the configured agent framework, not FallbackChain[0]. FallbackChain is purely
        // a resilience concern; when resilience is off it must not override the primary provider.
        var framework = _appConfig.CurrentValue.AI?.AgentFramework;
        var primaryClientType = framework?.ClientType
            ?? throw new InvalidOperationException(
                "AppConfig.AI.AgentFramework.ClientType is not configured.");
        var primaryDeployment = framework!.DefaultDeployment
            ?? throw new InvalidOperationException(
                "AppConfig.AI.AgentFramework.DefaultDeployment is not configured.");
        _logger.LogWarning(
            "Resilience disabled — returning raw client for {ClientType}/{Deployment}",
            primaryClientType, primaryDeployment);
        return await _chatClientFactory.GetChatClientAsync(primaryClientType, primaryDeployment);
    }

    private async Task<IChatClient> ComposeChainAsync(ResilienceConfig config)
    {
        var chain = config.FallbackChain;

        if (chain.Length == 0)
            throw new InvalidOperationException(
                "ResilienceConfig.FallbackChain is empty. Configure at least one provider.");

        var providers = new List<ResilientChatClient.ProviderEntry>(chain.Length);

        foreach (var entry in chain)
        {
            var client = await CreateMemberClientAsync(
                entry, TimeSpan.FromSeconds(config.Timeout.PerAttemptSeconds));
            providers.Add(CreateProviderEntry(entry.DeploymentId, client, config));

            _logger.LogDebug("Created provider entry {DeploymentId} ({ClientType})",
                entry.DeploymentId, entry.ClientType);
        }

        var providerNames = string.Join(", ", chain.Select(c => c.DeploymentId));
        _logger.LogInformation("Composed resilient chat client with {Count} providers: {ProviderNames}",
            providers.Count, providerNames);

        return new ResilientChatClient(providers, _healthMonitor, _errorClassifier,
            _loggerFactory.CreateLogger<ResilientChatClient>());
    }

    /// <summary>Creates a member's client, or a stand-in when it fails with anything but an unexpected error.</summary>
    /// <param name="entry">The member to create.</param>
    /// <param name="timeLimit">The limit for each attempt, including a stand-in's later attempts.</param>
    private async Task<IChatClient> CreateMemberClientAsync(FallbackProviderConfig entry, TimeSpan timeLimit)
    {
        try
        {
            return await CreateClientAsync();
        }
        catch (Exception ex) when (!UnexpectedProviderSetupException.IsUnexpected(_errorClassifier, ex))
        {
            _logger.LogWarning(ex,
                "Could not set up {DeploymentId} in the fallback chain. It will be tried again when it is called",
                entry.DeploymentId);
            return new DeferredChatClient(CreateClientAsync, _errorClassifier);
        }

        async Task<IChatClient> CreateClientAsync()
        {
            using var deadline = new CancellationTokenSource(timeLimit);

            try
            {
                // Chain members must not retry internally: their Polly pipelines are the single
                // retry authority. Leaving the SDK's own retry on would multiply attempts and
                // let the circuit breaker only ever see already-exhausted calls.
                return await _chatClientFactory.GetChatClientWithoutProviderRetryAsync(
                    entry.ClientType, entry.DeploymentId, deadline.Token);
            }
            catch (Exception ex) when (deadline.IsCancellationRequested && WasCancelled(ex))
            {
                // Without this, a provider that does not respond would look like an unexpected error or rejected
                // credentials, because SDKs report being stopped in different ways. Any other error keeps its own
                // meaning, however late it is, so a rejection or a code error is not mistaken for a timeout.
                throw new TimeoutException(
                    $"Setting up {entry.DeploymentId} took longer than {timeLimit.TotalSeconds} seconds.", ex);
            }
        }
    }

    /// <summary>Whether an error is a cancellation, or has one anywhere among its causes.</summary>
    private static bool WasCancelled(Exception error) => error switch
    {
        OperationCanceledException => true,
        AggregateException aggregate => aggregate.InnerExceptions.Any(WasCancelled),
        _ => error.InnerException is { } cause && WasCancelled(cause)
    };

    private ResilientChatClient.ProviderEntry CreateProviderEntry(
        string deploymentId, IChatClient client, ResilienceConfig config)
    {
        var pipeline = ProviderResiliencePipelineBuilder.Build(
            providerName: deploymentId,
            config: config,
            classifier: _errorClassifier,
            out _,
            onCircuitStateChanged: newState => _healthMonitor.ReportStateChange(deploymentId, newState),
            logger: _logger);

        // Polly v8 CircuitBreakerStateProvider can only bind to one circuit breaker strategy,
        // so the stream pipeline needs its own instance.
        var streamStateProvider = new CircuitBreakerStateProvider();
        var streamPipeline = ProviderResiliencePipelineBuilder.BuildForStreamInitiation(
            providerName: deploymentId,
            config: config,
            classifier: _errorClassifier,
            sharedStateProvider: streamStateProvider,
            onCircuitStateChanged: newState => _healthMonitor.ReportStateChange(deploymentId, newState),
            logger: _logger);

        return new ResilientChatClient.ProviderEntry(deploymentId, client, pipeline, streamPipeline);
    }
}
