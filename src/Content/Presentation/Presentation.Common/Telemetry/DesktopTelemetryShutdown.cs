using System.Diagnostics;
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
/// <see cref="Dispose"/> shares <see cref="ShutdownBudget"/> between the providers instead. A healthy
/// collector answers well inside it; telemetry that cannot be sent in time is dropped rather than
/// holding the process.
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
    /// The most time the exit flush may take, across every provider together. Kept under the
    /// 2-second wait the named-pipe logger allows its own worker at shutdown.
    /// </summary>
    internal static readonly TimeSpan ShutdownBudget = TimeSpan.FromSeconds(1);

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
    /// Shuts down the tracer, meter and (when present) logs providers in turn, sharing
    /// <see cref="ShutdownBudget"/> between them.
    /// </summary>
    public void Dispose()
    {
        var elapsed = Stopwatch.StartNew();
        var tracesSent = _tracerProvider.Shutdown(RemainingMilliseconds(elapsed));
        var metricsSent = _meterProvider.Shutdown(RemainingMilliseconds(elapsed));
        var logsSent = _loggerProvider?.Shutdown(RemainingMilliseconds(elapsed)) ?? true;

        if (!tracesSent || !metricsSent || !logsSent)
        {
            _logger.LogWarning(
                "Telemetry flush at exit did not finish within {BudgetMs} ms (traces: {TracesSent}, metrics: {MetricsSent}, logs: {LogsSent}); unsent telemetry was dropped.",
                (int)ShutdownBudget.TotalMilliseconds, tracesSent, metricsSent, logsSent);
        }
    }

    private static int RemainingMilliseconds(Stopwatch elapsed) =>
        (int)Math.Max(0, (ShutdownBudget - elapsed.Elapsed).TotalMilliseconds);
}
