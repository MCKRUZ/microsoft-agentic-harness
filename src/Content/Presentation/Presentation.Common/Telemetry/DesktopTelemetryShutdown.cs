using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Presentation.Common.Telemetry;

/// <summary>
/// Shuts the desktop (console/worker) OpenTelemetry providers down within a fixed time when the host's
/// container is disposed, so a slow or silent collector cannot hold the process at exit.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why a cap.</strong> Shutting a provider down sends what is still buffered and, for metrics,
/// runs a final collection. Left to the SDK, each provider's disposal waits up to 5 seconds for its
/// exporter, so a console run with a silent collector hung for about 10 seconds at exit (about 7 more
/// with log export on), and a refused connection on Windows still costs about 2 seconds per address.
/// <see cref="Dispose"/> caps the flush at <see cref="ShutdownBudget"/> instead. A healthy collector
/// answers well inside it; telemetry that cannot be sent in time is dropped rather than holding the
/// process.
/// </para>
/// <para>
/// <strong>Why all at once.</strong> The providers are shut down at the same time, each on its own thread
/// with the whole budget. Shut down in turn, a trace export the collector never answered used the whole
/// budget; metrics and logs were still sent after it, but only the rest of the container's disposal,
/// about half a second (measured), was left for the collector to answer them before the process ended.
/// Dedicated threads rather than the thread pool: a busy pool at exit could start them late, and waiting
/// on pool tasks can run them one after another on the waiting thread, each with the whole budget. The
/// wait itself is capped at <see cref="ShutdownBudget"/> plus <see cref="OverrunGrace"/>, so a provider
/// that overruns its own timeout cannot hold the exit either.
/// </para>
/// <para>
/// <strong>Why a separate singleton, resolved at start.</strong> The container disposes singletons in the
/// reverse of the order it created them. This one takes the providers as constructor arguments, so it
/// is always created after them and disposed just before them: after every hosted service has stopped,
/// so the telemetry those services emit while stopping is still sent, and before the providers' own
/// disposal, which then finds them shut down and does not wait again.
/// <see cref="DesktopTelemetryHostedService.StartAsync"/> resolves it, which also builds the providers.
/// Nothing else resolves it, so a composition that never starts its hosted services never builds the
/// providers or contacts a collector.
/// </para>
/// </remarks>
internal sealed class DesktopTelemetryShutdown : IDisposable
{
    /// <summary>
    /// The most time the exit flush may take. Every provider gets all of it, in parallel. Kept under
    /// the 2-second wait the named-pipe logger allows its own worker at shutdown.
    /// </summary>
    internal static readonly TimeSpan ShutdownBudget = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long past <see cref="ShutdownBudget"/> the exit waits for a provider that overruns its own
    /// timeout before treating its telemetry as dropped.
    /// </summary>
    internal static readonly TimeSpan OverrunGrace = TimeSpan.FromMilliseconds(250);

    private readonly TracerProvider _tracerProvider;
    private readonly MeterProvider _meterProvider;
    private readonly LoggerProvider? _loggerProvider;
    private readonly ILogger<DesktopTelemetryShutdown> _logger;

    /// <summary>Initializes a new instance of the <see cref="DesktopTelemetryShutdown"/> class.</summary>
    /// <param name="tracerProvider">The desktop tracer provider to shut down at exit.</param>
    /// <param name="meterProvider">The desktop meter provider to shut down at exit.</param>
    /// <param name="logger">Logger for a flush that did not finish in time.</param>
    /// <param name="loggerProvider">
    /// The logs provider, registered only when <c>Observability:Logs:OtelExportEnabled</c> is on;
    /// <see langword="null"/> otherwise.
    /// </param>
    public DesktopTelemetryShutdown(
        TracerProvider tracerProvider,
        MeterProvider meterProvider,
        ILogger<DesktopTelemetryShutdown> logger,
        LoggerProvider? loggerProvider = null)
    {
        _tracerProvider = tracerProvider;
        _meterProvider = meterProvider;
        _logger = logger;
        _loggerProvider = loggerProvider;
    }

    /// <summary>
    /// Shuts down the tracer, meter and (when present) logs providers at the same time, each on its own
    /// thread within <see cref="ShutdownBudget"/>, and waits at most that plus <see cref="OverrunGrace"/>.
    /// </summary>
    public void Dispose()
    {
        var budgetMs = (int)ShutdownBudget.TotalMilliseconds;
        var traces = ShutDownOnOwnThread(() => _tracerProvider.Shutdown(budgetMs));
        var metrics = ShutDownOnOwnThread(() => _meterProvider.Shutdown(budgetMs));
        var logs = _loggerProvider is { } loggerProvider
            ? ShutDownOnOwnThread(() => loggerProvider.Shutdown(budgetMs))
            : Task.FromResult(true);
        Task.WaitAll([traces, metrics, logs], ShutdownBudget + OverrunGrace);

        var (tracesSent, metricsSent, logsSent) = (Sent(traces), Sent(metrics), Sent(logs));

        if (!tracesSent || !metricsSent || !logsSent)
        {
            _logger.LogWarning(
                "Telemetry flush at exit did not finish within {BudgetMs} ms (traces: {TracesSent}, metrics: {MetricsSent}, logs: {LogsSent}); unsent telemetry was dropped.",
                budgetMs, tracesSent, metricsSent, logsSent);
        }
    }

    private static Task<bool> ShutDownOnOwnThread(Func<bool> shutdown) =>
        Task.Factory.StartNew(shutdown, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // A shutdown still running when the wait ends counts as not sent.
    private static bool Sent(Task<bool> shutdown) => shutdown.IsCompletedSuccessfully && shutdown.Result;
}
