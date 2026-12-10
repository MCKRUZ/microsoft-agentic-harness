using Domain.Common.Config;
using Infrastructure.AI.BackgroundServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Infrastructure.AI.Persistence;

/// <summary>
/// Deletes the Agent Framework session files nothing has saved for
/// <c>AppConfig:AI:Conversations:AgentSessionRetention:RetainFor</c> (#901).
/// </summary>
/// <remarks>
/// Registered with the store by <see cref="AgentSessionStoreServiceCollectionExtensions.AddFileAgentSessionStore"/>, so
/// a host that keeps session files always runs it. The setting is read live on every tick.
/// </remarks>
internal sealed class AgentSessionRetentionService : PeriodicSweepService
{
    private static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(1);

    private readonly FileAgentSessionStore _store;
    private readonly IOptionsMonitor<AppConfig> _config;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AgentSessionRetentionService> _logger;

    /// <summary>Initializes a new <see cref="AgentSessionRetentionService"/>.</summary>
    /// <param name="store">The session store whose files are swept.</param>
    /// <param name="config">Supplies the period and interval, read live on every tick.</param>
    /// <param name="timeProvider">Drives the wait and the cutoff.</param>
    /// <param name="logger">Receives the per-sweep result and any failure.</param>
    public AgentSessionRetentionService(
        FileAgentSessionStore store,
        IOptionsMonitor<AppConfig> config,
        TimeProvider timeProvider,
        ILogger<AgentSessionRetentionService> logger)
        : base(MinInterval, timeProvider, logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(config);
        _store = store;
        _config = config;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override SweepRetentionSnapshot ReadRetention()
    {
        var retention = _config.CurrentValue.AI.Conversations.AgentSessionRetention;
        return new SweepRetentionSnapshot(retention.Enabled, retention.SweepInterval, retention.RetainFor);
    }

    /// <inheritdoc />
    /// <remarks>A period under a day is refused here as well as at startup, because a reloaded value is not re-validated.</remarks>
    protected override Task<int> SweepAsync(TimeSpan gracePeriod, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(gracePeriod, RetentionPeriodConfig.MinimumRetainFor);
        var result = _store.DeleteSessionsNotSavedSince(_timeProvider.GetUtcNow() - gracePeriod, cancellationToken);
        if (result.Skipped > 0)
            _logger.LogWarning(
                "Agent session retention could not delete {Count} expired session file(s); the next sweep retries them.",
                result.Skipped);

        return Task.FromResult(result.Deleted);
    }

    /// <inheritdoc />
    protected override string ReclaimedLogMessage => "Agent session retention deleted {Count} session file(s) past the retention period.";

    /// <inheritdoc />
    protected override string FailureLogMessage => "Agent session retention sweep failed; will retry on the next interval.";
}
