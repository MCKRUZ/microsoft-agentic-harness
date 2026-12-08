using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Domain.Common.Config;
using Domain.Common.Telemetry;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Presentation.Common.Extensions;
using Xunit;

namespace Presentation.Common.Tests.Extensions;

/// <summary>
/// Proves a host on the standalone telemetry path (every host not listed in
/// <c>Observability:WebTelemetryProjects</c>: the console, EvalRunner, FoundryHost, ExecutionApi)
/// actually ships its traces and metrics to the configured OTLP endpoint, and ships nothing when
/// OTLP is disabled.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why a real socket instead of inspecting the providers.</strong> The standalone path builds
/// its <see cref="TracerProvider"/> and <see cref="MeterProvider"/> inside singleton factories on
/// <c>Sdk.CreateTracerProviderBuilder()</c>, so an exporter added there never appears in the outer
/// <see cref="ServiceCollection"/>, and the SDK exposes no public way to list a built provider's
/// exporters. A descriptor-set assertion would pass with or without the exporter. Instead each test
/// stands up a loopback listener as the "collector" and checks whether the process dials it: an OTLP
/// gRPC exporter opens the connection with the fixed HTTP/2 client preface, which the test reads back.
/// </para>
/// <para>
/// <strong>Why disposal, not <c>ForceFlush</c>.</strong> The console host has no <c>IHost</c>; it ends by
/// disposing its <see cref="ServiceProvider"/> (<c>await using</c> in its <c>Program.cs</c>). Disposing
/// the container disposes the provider singletons, which flushes pending spans and runs the metric
/// reader's final collection. Driving the export through disposal therefore also proves a short console
/// run does not lose its telemetry at exit.
/// </para>
/// <para>
/// The test process's entry assembly is the test host, which is not a listed web project, so the public
/// <see cref="OpenTelemetryServiceCollectionExtensions.AddOpenTelemetry"/> entry point takes the
/// standalone path here exactly as the console does. It also swaps both process-wide propagators, hence
/// the collection and the restore in <see cref="Dispose"/>.
/// </para>
/// </remarks>
[Collection(GlobalPropagatorCollection.Name)]
public sealed class OpenTelemetryStandaloneOtlpExportTests : IDisposable
{
    // RFC 9113 §3.4: every HTTP/2 client connection, and so every OTLP gRPC export, starts with these bytes.
    private const string Http2ClientPreface = "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n";

    private static readonly TimeSpan ConnectionWait = TimeSpan.FromSeconds(10);

    private readonly OpenTelemetry.Context.Propagation.TextMapPropagator _originalPropagator =
        OpenTelemetry.Context.Propagation.Propagators.DefaultTextMapPropagator;

    private readonly DistributedContextPropagator _originalActivityPropagator =
        DistributedContextPropagator.Current;

    private readonly TcpListener _collector = new(IPAddress.Loopback, 0);

    public OpenTelemetryStandaloneOtlpExportTests() => _collector.Start();

    public void Dispose()
    {
        _collector.Stop();
        OpenTelemetry.Sdk.SetDefaultTextMapPropagator(_originalPropagator);
        DistributedContextPropagator.Current = _originalActivityPropagator;
    }

    [Fact]
    public async Task AddOpenTelemetry_StandaloneHostOtlpEnabled_ExportsTracesToConfiguredEndpoint()
    {
        var provider = BuildStandaloneHost(otlpEnabled: true);
        _ = provider.GetRequiredService<TracerProvider>();
        var firstBytes = ReadFirstConnectionAsync();

        using (AppInstrument.Source.StartActivity("standalone-otlp-trace-probe")) { }
        await provider.DisposeAsync();

        (await firstBytes).Should().Be(Http2ClientPreface,
            "a standalone host with OTLP enabled must send its spans to Exporters:Otlp:Endpoint");
    }

    [Fact]
    public async Task AddOpenTelemetry_StandaloneHostOtlpEnabled_ExportsMetricsToConfiguredEndpoint()
    {
        // Only the MeterProvider is materialised, so any connection can come from the metrics exporter
        // alone. Runtime instrumentation always yields data points for the final collection.
        var provider = BuildStandaloneHost(otlpEnabled: true);
        _ = provider.GetRequiredService<MeterProvider>();
        var firstBytes = ReadFirstConnectionAsync();

        await provider.DisposeAsync();

        (await firstBytes).Should().Be(Http2ClientPreface,
            "a standalone host with OTLP enabled must send its metrics to Exporters:Otlp:Endpoint");
    }

    [Fact]
    public async Task AddOpenTelemetry_StandaloneHostOtlpDisabled_NeverContactsEndpoint()
    {
        var provider = BuildStandaloneHost(otlpEnabled: false);
        _ = provider.GetRequiredService<TracerProvider>();
        _ = provider.GetRequiredService<MeterProvider>();

        using (AppInstrument.Source.StartActivity("standalone-otlp-disabled-probe")) { }
        await provider.DisposeAsync();

        // Disposal flushes synchronously, so an exporter would already have connected; a connection the
        // kernel accepted shows as pending even though the test never called Accept.
        _collector.Pending().Should().BeFalse(
            "Exporters:Otlp:Enabled = false must leave the standalone path with no OTLP exporter");
    }

    private ServiceProvider BuildStandaloneHost(bool otlpEnabled)
    {
        var appConfig = new AppConfig();
        var otlp = appConfig.Observability.Exporters.Otlp;
        otlp.Enabled = otlpEnabled;
        otlp.Endpoint = $"http://127.0.0.1:{((IPEndPoint)_collector.LocalEndpoint).Port}";
        otlp.Timeout = TimeSpan.FromSeconds(5);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOpenTelemetry(appConfig);
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Accepts the first connection to the fake collector, returns its opening bytes, and closes it so
    /// the exporter fails fast instead of waiting out its timeout. Returns an empty string when nothing
    /// connects within <see cref="ConnectionWait"/>.
    /// </summary>
    private async Task<string> ReadFirstConnectionAsync()
    {
        using var timeout = new CancellationTokenSource(ConnectionWait);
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
}
