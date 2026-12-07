using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Application.AI.Common.Interfaces.Telemetry;
using Domain.Common.Config;
using Domain.Common.Telemetry;
using FluentAssertions;
using Infrastructure.AI.Telemetry.Redaction;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using Presentation.Common.Extensions;
using Presentation.Common.Telemetry;
using Xunit;

namespace Presentation.Common.Tests.Telemetry;

/// <summary>
/// Pins how long a standalone host (the console, EvalRunner, FoundryHost, ExecutionApi) may spend
/// flushing telemetry when it exits, and that the flush still sends what it can within that time.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why it matters.</strong> Every host exports over OTLP by default. Left to the SDK, each
/// provider's disposal waits up to 5 seconds for its exporter, so against a silent collector a console
/// run hung for about 10 seconds at exit (measured by the first test before the cap), and on Windows a
/// refused connection alone costs about 2 seconds per address. Either way the shared logger's own
/// 2-second shutdown wait is exceeded.
/// </para>
/// <para>
/// <strong>And only when the host starts.</strong> The providers are built when the hosted service
/// starts, not when something merely lists the hosted services. Test compositions list them without
/// starting them, and building the providers there would make every such test contact a collector.
/// </para>
/// <para>
/// <strong>How the collector is faked.</strong> A loopback listener accepts connections and then never
/// answers, so the exporter's request hangs until its deadline. That reproduces the slow case on every
/// platform; a refused connection would not, because it fails instantly on Linux. The exporter timeout
/// is set well above the cap, so only the cap can make the host exit in time. The slow-collector test
/// instead needs to tell signals apart, so it uses <see cref="SignalAwareOtlpCollector"/>, a minimal
/// HTTP/2 server that never answers trace exports and answers metrics and logs after a delay.
/// </para>
/// <para>
/// The shutdown is driven the way the hosts drive it: start the hosted services, stop them, dispose the
/// container. <see cref="OpenTelemetryServiceCollectionExtensions.AddOpenTelemetry"/> swaps both
/// process-wide propagators, hence the collection and the restore in <see cref="Dispose"/>.
/// </para>
/// </remarks>
[Collection(GlobalPropagatorCollection.Name)]
public sealed class DesktopTelemetryShutdownTests : IDisposable
{
    // RFC 9113 §3.4: every HTTP/2 client connection, and so every OTLP gRPC export, starts with these bytes.
    private const string Http2ClientPreface = "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n";

    // NamedPipeLoggerProvider waits this long for its worker at shutdown; the telemetry flush must fit inside it.
    private static readonly TimeSpan LoggerShutdownWait = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan ExporterTimeout = TimeSpan.FromSeconds(10);

    // A slow but working collector: well inside the exit budget, but slower than the ~0.45 s that was left
    // for metrics and logs when the providers shut down in turn behind a stalled trace export (measured).
    private static readonly TimeSpan SlowCollectorAnswer = TimeSpan.FromMilliseconds(600);

    // One instrument for the class: the harness meter is process-wide, so a per-test instrument would pile up.
    private static readonly System.Diagnostics.Metrics.Counter<long> ShutdownProbeCounter =
        AppInstrument.Meter.CreateCounter<long>("shutdown_cap_probe");

    private readonly OpenTelemetry.Context.Propagation.TextMapPropagator _originalPropagator =
        OpenTelemetry.Context.Propagation.Propagators.DefaultTextMapPropagator;

    private readonly DistributedContextPropagator _originalActivityPropagator =
        DistributedContextPropagator.Current;

    private readonly TcpListener _collector = new(IPAddress.Loopback, 0);

    public DesktopTelemetryShutdownTests() => _collector.Start();

    public void Dispose()
    {
        _collector.Stop();
        OpenTelemetry.Sdk.SetDefaultTextMapPropagator(_originalPropagator);
        DistributedContextPropagator.Current = _originalActivityPropagator;
    }

    [Fact]
    public async Task Dispose_CollectorNeverAnswers_FinishesWithinTheLoggerShutdownWait()
    {
        var (elapsed, connections) = await MeasureShutdownAgainstSilentCollectorAsync(logExport: false);

        connections.Should().BePositive(
            "the exporter must have tried to send; otherwise a fast exit proves nothing about the cap");
        elapsed.Should().BeLessThan(LoggerShutdownWait,
            $"a silent collector must not hold the host's exit for the exporter's {ExporterTimeout.TotalSeconds:0} s timeout");
    }

    [Fact]
    public async Task Dispose_LogExportOnAndCollectorNeverAnswers_FinishesWithinTheLoggerShutdownWait()
    {
        var (elapsed, connections) = await MeasureShutdownAgainstSilentCollectorAsync(logExport: true);

        connections.Should().BePositive(
            "the exporters must have tried to send; otherwise a fast exit proves nothing about the cap");
        elapsed.Should().BeLessThan(LoggerShutdownWait,
            "the optional logs exporter is part of the exit flush and must be capped with traces and metrics");
    }

    [Fact]
    public async Task Dispose_TraceExportStallsAndCollectorIsSlow_MetricsAndLogsAreAnsweredBeforeExit()
    {
        await using var collector = await SignalAwareOtlpCollector.StartAsync(SlowCollectorAnswer);
        var provider = BuildStandaloneHost(logExport: true, endpoint: collector.Endpoint);
        var telemetry = await StartTelemetryAsync(provider);
        using (AppInstrument.Source.StartActivity("stalled-trace-probe")) { }
        ShutdownProbeCounter.Add(1);
        provider.GetRequiredService<ILoggerFactory>().CreateLogger("shutdown-cap").LogWarning("shutdown cap probe");

        await telemetry.StopAsync(CancellationToken.None);
        await provider.DisposeAsync();

        // Read at once: a real host ends its process here, so an export still waiting for its answer is lost.
        var answered = collector.SignalsAnswered;
        collector.SignalsReceived.Should().Contain(SignalAwareOtlpCollector.Traces,
            "the trace export must have reached the collector and stalled; otherwise this proves nothing");
        answered.Should().Contain([SignalAwareOtlpCollector.Metrics, SignalAwareOtlpCollector.Logs],
            "a stalled trace export must not use up the exit time that metrics and logs need to be answered");
    }

    [Fact]
    public async Task Dispose_FlushIncomplete_WarningReachesLocalLogsButNotTheTelemetryLogsPipeline()
    {
        var telemetryLogs = new CategoryCapturingProcessor();
        var localLogs = new CategoryCapturingLoggerProvider();
        using var silentCollector = new CancellationTokenSource();
        var heldConnections = HoldConnectionsSilentlyAsync(silentCollector.Token);
        var provider = BuildStandaloneHost(logExport: true, configure: services =>
        {
            services.AddOpenTelemetry().WithLogging(builder => builder.AddProcessor(telemetryLogs));
            services.AddLogging(logging => logging.AddProvider(localLogs));
        });
        var telemetry = await StartTelemetryAsync(provider);
        using (AppInstrument.Source.StartActivity("unsent-probe")) { }

        await telemetry.StopAsync(CancellationToken.None);
        await provider.DisposeAsync();
        silentCollector.Cancel();
        await heldConnections;

        var guardCategory = typeof(DesktopTelemetryShutdown).FullName;
        localLogs.Categories.Should().Contain(guardCategory,
            "the exit warning must still reach the console and the other local log outputs");
        telemetryLogs.Categories.Should().Contain(typeof(DesktopTelemetryHostedService).FullName,
            "the capturing processor must be in the pipeline; otherwise its missing the warning proves nothing");
        telemetryLogs.Categories.Should().NotContain(guardCategory,
            "the telemetry logs pipeline is already shut down when the warning is written, so it can never send it; letting it through only adds a first-use cost to the exit (0.2 to 0.45 s measured)");
    }

    [Fact]
    public async Task Dispose_CollectorAnswers_StillExportsPendingTelemetry()
    {
        var provider = BuildStandaloneHost();
        var telemetry = await StartTelemetryAsync(provider);
        var firstBytes = ReadFirstConnectionAsync();

        using (AppInstrument.Source.StartActivity("shutdown-flush-probe")) { }
        await telemetry.StopAsync(CancellationToken.None);
        await provider.DisposeAsync();

        // The preface proves an exporter connected for the exit flush; it cannot tell spans from metrics.
        (await firstBytes).Should().Be(Http2ClientPreface,
            "capping the exit flush must not stop it from exporting what is pending");
    }

    [Fact]
    public async Task Dispose_HostedServicesListedButNeverStarted_NeverContactsCollector()
    {
        var provider = BuildStandaloneHost();
        _ = provider.GetServices<IHostedService>().ToList();
        using (AppInstrument.Source.StartActivity("never-started-probe")) { }

        await provider.DisposeAsync();

        // Disposal flushes synchronously, so a built provider would already have connected; a connection
        // the kernel accepted shows as pending even though the test never called Accept.
        _collector.Pending().Should().BeFalse(
            "a composition that lists its hosted services without starting them must not build the providers");
    }

    /// <summary>
    /// Starts a host against the silent collector, emits a span (and a log record when
    /// <paramref name="logExport"/> is on), then times the stop and container disposal the hosts run at exit.
    /// </summary>
    private async Task<(TimeSpan Elapsed, int Connections)> MeasureShutdownAgainstSilentCollectorAsync(bool logExport)
    {
        using var silentCollector = new CancellationTokenSource();
        var heldConnections = HoldConnectionsSilentlyAsync(silentCollector.Token);
        var provider = BuildStandaloneHost(logExport);
        var telemetry = await StartTelemetryAsync(provider);
        using (AppInstrument.Source.StartActivity("shutdown-cap-probe")) { }
        if (logExport)
            provider.GetRequiredService<ILoggerFactory>().CreateLogger("shutdown-cap").LogWarning("shutdown cap probe");

        var clock = Stopwatch.StartNew();
        await telemetry.StopAsync(CancellationToken.None);
        await provider.DisposeAsync();
        clock.Stop();

        silentCollector.Cancel();
        return (clock.Elapsed, await heldConnections);
    }

    private ServiceProvider BuildStandaloneHost(
        bool logExport = false, string? endpoint = null, Action<IServiceCollection>? configure = null)
    {
        var appConfig = new AppConfig();
        var otlp = appConfig.Observability.Exporters.Otlp;
        otlp.Enabled = true;
        otlp.Endpoint = endpoint ?? $"http://127.0.0.1:{((IPEndPoint)_collector.LocalEndpoint).Port}";
        otlp.Timeout = ExporterTimeout;
        appConfig.Observability.Logs.OtelExportEnabled = logExport;

        var services = new ServiceCollection();
        if (logExport)
            services.AddSingleton<IContentRedactionFilter, DefaultContentRedactionFilter>();
        services.AddLogging();
        services.AddOpenTelemetry(appConfig);
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static async Task<IHostedService> StartTelemetryAsync(IServiceProvider provider)
    {
        var telemetry = provider.GetServices<IHostedService>().OfType<DesktopTelemetryHostedService>().Single();
        await telemetry.StartAsync(CancellationToken.None);
        return telemetry;
    }

    /// <summary>
    /// Accepts every connection and never answers, so each export hangs until its deadline. Returns how
    /// many connections were accepted once <paramref name="stop"/> fires.
    /// </summary>
    private async Task<int> HoldConnectionsSilentlyAsync(CancellationToken stop)
    {
        var held = new List<TcpClient>();
        try
        {
            while (true)
                held.Add(await _collector.AcceptTcpClientAsync(stop));
        }
        catch (OperationCanceledException)
        {
            return held.Count;
        }
        finally
        {
            held.ForEach(client => client.Dispose());
        }
    }

    /// <summary>Accepts the first connection and returns its opening bytes, or an empty string after 10 s.</summary>
    private async Task<string> ReadFirstConnectionAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            using var client = await _collector.AcceptTcpClientAsync(timeout.Token);
            var buffer = new byte[Http2ClientPreface.Length];
            await client.GetStream().ReadExactlyAsync(buffer, timeout.Token);
            return Encoding.ASCII.GetString(buffer);
        }
        catch (OperationCanceledException)
        {
            return string.Empty;
        }
    }

    /// <summary>Records the category of every log record that reaches the telemetry logs pipeline.</summary>
    private sealed class CategoryCapturingProcessor : BaseProcessor<LogRecord>
    {
        private readonly ConcurrentQueue<string?> _categories = new();

        public IReadOnlyCollection<string?> Categories => _categories.ToArray();

        public override void OnEnd(LogRecord data) => _categories.Enqueue(data.CategoryName);
    }

    /// <summary>A local log output, like the console, that records the category of every log entry.</summary>
    private sealed class CategoryCapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _categories = new();

        public IReadOnlyCollection<string> Categories => _categories.ToArray();

        public ILogger CreateLogger(string categoryName) => new CategoryLogger(categoryName, _categories);

        public void Dispose()
        {
        }

        private sealed class CategoryLogger(string category, ConcurrentQueue<string> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => sink.Enqueue(category);
        }
    }
}
