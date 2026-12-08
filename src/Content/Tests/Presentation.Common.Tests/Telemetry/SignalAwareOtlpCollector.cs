using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Presentation.Common.Tests.Telemetry;

/// <summary>
/// A loopback OTLP/gRPC collector that never answers trace exports and answers metrics and logs exports
/// after a set delay, recording which signals arrived and which it finished answering.
/// </summary>
/// <remarks>
/// <para>
/// The OTLP exporters send all three signals to one endpoint over HTTP/2, and only the gRPC method path
/// says which signal a request carries. A raw socket cannot read that path without decoding HTTP/2
/// header compression, so this runs a minimal Kestrel server that serves cleartext HTTP/2. Answers are a
/// valid empty gRPC reply: an empty length-prefixed message and <c>grpc-status: 0</c>.
/// </para>
/// <para>
/// A signal counts as answered once its reply has been sent. Counting arrivals alone would prove nothing:
/// the exporters send their request even when given no time to wait, and on loopback it arrives at once.
/// What a short exit budget loses is the wait for the answer. The exporters do not cancel a request when
/// their shutdown gives up, so it is the caller's timing that makes the difference: read
/// <see cref="SignalsAnswered"/> the moment the host's disposal returns, as a process exit would, and an
/// answer that comes later is not counted.
/// </para>
/// </remarks>
internal sealed class SignalAwareOtlpCollector : IAsyncDisposable
{
    internal const string Traces = "traces";
    internal const string Metrics = "metrics";
    internal const string Logs = "logs";

    private static readonly IReadOnlyDictionary<string, string> SignalByPath = new Dictionary<string, string>
    {
        ["/opentelemetry.proto.collector.trace.v1.TraceService/Export"] = Traces,
        ["/opentelemetry.proto.collector.metrics.v1.MetricsService/Export"] = Metrics,
        ["/opentelemetry.proto.collector.logs.v1.LogsService/Export"] = Logs,
    };

    private readonly WebApplication _app;
    private readonly TimeSpan _answerDelay;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ConcurrentDictionary<string, byte> _received = new();
    private readonly ConcurrentDictionary<string, byte> _answered = new();

    private SignalAwareOtlpCollector(WebApplication app, TimeSpan answerDelay)
    {
        _app = app;
        _answerDelay = answerDelay;
    }

    /// <summary>The <c>http://127.0.0.1:port</c> endpoint the exporters should send to.</summary>
    internal string Endpoint { get; private set; } = string.Empty;

    /// <summary>The signals whose export reached the collector.</summary>
    internal IReadOnlyCollection<string> SignalsReceived => _received.Keys.ToArray();

    /// <summary>The signals whose export the collector finished answering.</summary>
    internal IReadOnlyCollection<string> SignalsAnswered => _answered.Keys.ToArray();

    /// <summary>Starts the collector.</summary>
    /// <param name="answerDelay">How long to wait before answering a metrics or logs export.</param>
    internal static async Task<SignalAwareOtlpCollector> StartAsync(TimeSpan answerDelay)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2));

        var collector = new SignalAwareOtlpCollector(builder.Build(), answerDelay);
        collector._app.Run(collector.AnswerAsync);
        await collector._app.StartAsync();

        collector.Endpoint = collector._app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return collector;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync();
        await _app.StopAsync();
        await _app.DisposeAsync();
        _shutdown.Dispose();
    }

    private async Task AnswerAsync(HttpContext context)
    {
        var signal = SignalByPath.GetValueOrDefault(context.Request.Path.Value ?? string.Empty, "unknown");
        _received.TryAdd(signal, 0);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _shutdown.Token);
        try
        {
            await context.Request.Body.CopyToAsync(Stream.Null, stop.Token);
            await Task.Delay(signal == Traces ? Timeout.InfiniteTimeSpan : _answerDelay, stop.Token);

            context.Response.ContentType = "application/grpc";
            context.Response.AppendTrailer("grpc-status", "0");
            await context.Response.Body.WriteAsync(new byte[5], stop.Token);
            await context.Response.CompleteAsync();
            _answered.TryAdd(signal, 0);
        }
        catch (OperationCanceledException)
        {
            // The client stopped waiting, or the collector is shutting down: nothing was answered.
        }
    }
}
