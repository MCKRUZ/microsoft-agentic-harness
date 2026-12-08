using System.Net;
using Anthropic.Exceptions;
using Domain.Common.Config.AI;
using FluentAssertions;
using Infrastructure.AI.Factories;
using Infrastructure.AI.Tests.Factories.Support;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Tests.Common;
using Xunit;

namespace Infrastructure.AI.Tests.Factories;

/// <summary>
/// Pins that a Claude call never waits more than 60 seconds because the server asked it to. The Claude SDK waits
/// as long as it is asked to before it tries again, up to about 24 days, and not every caller has a time limit.
/// </summary>
/// <remarks>
/// Every call goes through the real SDK, because the limit works only if it reads every form the SDK does.
/// Without the limit, a long wait ends only when <see cref="_timeout"/> does.
/// </remarks>
public sealed class AnthropicRetryWaitTests : IDisposable
{
    private const string InSeconds = "Retry-After";
    private const string InMilliseconds = "Retry-After-Ms";
    private const string ShouldRetry = "X-Should-Retry";

    private static readonly AIAgentFrameworkClientType[] ClaudeTypes =
        [AIAgentFrameworkClientType.Anthropic, AIAgentFrameworkClientType.AnthropicDirect];

    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(15));
    private readonly CapturingLogger<ChatClientFactory> _logger = new();
    private readonly List<ChatClientFactory> _factories = [];

    public static TheoryData<AIAgentFrameworkClientType, bool> EveryPath
    {
        get
        {
            var data = new TheoryData<AIAgentFrameworkClientType, bool>();
            foreach (var clientType in ClaudeTypes)
            {
                data.Add(clientType, false);
                data.Add(clientType, true);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task Call_ServerAsksForALongWait_FailsAtOnceWithTheServersOwnError(
        AIAgentFrameworkClientType clientType, bool streaming)
    {
        using var server = new AnthropicStubServer(Busy((InSeconds, "7200")));

        var failure = await Record.ExceptionAsync(() => SendAsync(server, clientType, streaming));

        AssertServersOwnError(failure, HttpStatusCode.TooManyRequests);
        server.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData(408)]
    [InlineData(409)]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(529)]
    public async Task Call_AnyStatusTheSdkRetries_StillHasTheLimit(int status)
    {
        using var server = new AnthropicStubServer(Busy(status, (InSeconds, "7200")));

        var failure = await Record.ExceptionAsync(() => SendAsync(server));

        AssertServersOwnError(failure, (HttpStatusCode)status);
        server.Requests.Should().ContainSingle();
    }

    /// <summary>
    /// Each form of wait the SDK reads, and two headers that disagree, in either order. The SDK would ignore
    /// <c>1e300</c>, but the limit deliberately counts it as too long.
    /// </summary>
    [Theory]
    [InlineData(InSeconds, "61", null, null)]
    [InlineData(InSeconds, "60.5", null, null)]
    [InlineData(InSeconds, " 7.2e3 ", null, null)]
    [InlineData(InSeconds, "4000000000", null, null)]
    [InlineData(InSeconds, "1e300", null, null)]
    [InlineData(InSeconds, "Fri, 31 Dec 2100 23:59:59 GMT", null, null)]
    [InlineData(InSeconds, "2100-12-31T23:59:59", null, null)]
    [InlineData(InMilliseconds, "60500", null, null)]
    [InlineData(InMilliseconds, "7200000", InSeconds, "1")]
    [InlineData(InMilliseconds, "1", InSeconds, "7200")]
    [InlineData(InMilliseconds, "soon", InSeconds, "7200")]
    [InlineData(InMilliseconds, "NaN", InSeconds, "7200")]
    [InlineData(InMilliseconds, "7200000", InSeconds, "NaN")]
    public async Task Call_LongWaitInAnyFormTheSdkReads_IsNotTriedAgain(
        string header, string value, string? otherHeader, string? otherValue)
    {
        using var server = new AnthropicStubServer(Busy(Headers(header, value, otherHeader, otherValue)));

        var failure = await Record.ExceptionAsync(() => SendAsync(server));

        AssertServersOwnError(failure, HttpStatusCode.TooManyRequests);
        server.Requests.Should().ContainSingle();
    }

    /// <summary>
    /// Windows only, because only there does the test server send a repeated header as separate lines. Elsewhere
    /// it joins them into one, which the next test covers. <see cref="ClaudeRetryWaitLimitHandlerTests"/> checks
    /// that the longest of separate values wins on every system.
    /// </summary>
    [SkippableTheory]
    [InlineData(InMilliseconds, "1", "7200000")]
    [InlineData(InSeconds, "1", "7200")]
    public async Task Call_RepeatedHeaderHidesALongWait_IsNotTriedAgain(string header, string first, string second)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "only Windows sends a repeated header as separate lines");
        using var server = new AnthropicStubServer(Busy((header, first), (header, second)));

        var failure = await Record.ExceptionAsync(() => SendAsync(server));

        AssertServersOwnError(failure, HttpStatusCode.TooManyRequests);
        server.Requests.Should().ContainSingle();
    }

    /// <summary>
    /// A server, or a proxy on the way, may join a repeated header into one line. No one reads that as a number,
    /// so the call may be tried again after a short wait, but must never wait long. A joined seconds value can still
    /// read as a date: "1, 7200" is 1 January 7200, which the limit must stop.
    /// </summary>
    [Theory]
    [InlineData(InMilliseconds, "1, 7200000")]
    [InlineData(InSeconds, "1, 7200")]
    public async Task Call_RepeatedHeaderJoinedIntoOneLine_NeverWaitsLong(string header, string joined)
    {
        using var server = new AnthropicStubServer(Busy((header, joined)));

        var failure = await Record.ExceptionAsync(() => SendAsync(server));

        AssertServersOwnError(failure, HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(400)]
    public async Task Call_ServerInsistsOnARetryAfterALongWait_IsNotTriedAgain(int status)
    {
        // The SDK obeys this header for any status, even one it would never retry itself.
        using var server = new AnthropicStubServer(Busy(status, (ShouldRetry, "true"), (InSeconds, "7200")));

        var failure = await Record.ExceptionAsync(() => SendAsync(server));

        AssertServersOwnError(failure, (HttpStatusCode)status);
        server.Requests.Should().ContainSingle();
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task Call_GoodReplyAsksForALongWaitAndARetry_KeepsTheReply(
        AIAgentFrameworkClientType clientType, bool streaming)
    {
        // The SDK obeys the retry header even on a good reply, and would throw that reply away.
        using var server = new AnthropicStubServer(
            AnthropicStubReply.Text("hello back").WithHeaders((ShouldRetry, "true"), (InSeconds, "7200")));

        var response = await SendAsync(server, clientType, streaming);

        response.Text.Should().Be("hello back");
        server.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task Call_OnlyTheRetryIsToldToWaitALongTime_StopsThere()
    {
        using var server = new AnthropicStubServer(
            Busy((InMilliseconds, "1")), Busy((InSeconds, "7200")), AnthropicStubReply.Text("too late"));

        var failure = await Record.ExceptionAsync(() => SendAsync(server));

        AssertServersOwnError(failure, HttpStatusCode.TooManyRequests);
        server.Requests.Should().HaveCount(2);
    }

    /// <summary>The limit must not stop the retries it allows, or those where the SDK chooses its own short wait.</summary>
    [Theory]
    [InlineData(InMilliseconds, "1")]
    [InlineData(InSeconds, "0.01")]
    [InlineData(InSeconds, "0")]
    [InlineData(InSeconds, "-7200")]
    [InlineData(InSeconds, "soon")]
    [InlineData(InSeconds, "NaN")]
    [InlineData(InSeconds, "Fri, 31 Dec 1999 23:59:59 GMT")]
    [InlineData("X-Other", "7200")]
    public async Task Call_ServerAsksForAShortWaitOrNone_TriesAgain(string header, string value)
    {
        using var server = new AnthropicStubServer(Busy((header, value)), AnthropicStubReply.Text("hello back"));

        var response = await SendAsync(server);

        response.Text.Should().Be("hello back");
        server.Requests.Should().HaveCount(2);
        Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData(InSeconds, "60")]
    [InlineData(InMilliseconds, "60000")]
    public async Task Call_ServerAsksForExactlyTheLimit_StillWaits(string header, string value)
    {
        using var server = new AnthropicStubServer(Busy((header, value)));
        var call = SendAsync(server);
        while (server.Requests.Count == 0)
            await Task.Delay(10, _timeout.Token);

        // Without a wait the call would fail, or try again, well inside this time.
        var ended = await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None));

        ended.Should().NotBeSameAs(call);
        server.Requests.Should().ContainSingle();
        await _timeout.CancelAsync();
        (await Record.ExceptionAsync(() => call)).Should().BeAssignableTo<OperationCanceledException>();
    }

    [Fact]
    public async Task Call_ServerSaysNotToRetry_IsStillObeyed()
    {
        using var server = new AnthropicStubServer(Busy((ShouldRetry, "false"), (InMilliseconds, "1")));

        var failure = await Record.ExceptionAsync(() => SendAsync(server));

        AssertServersOwnError(failure, HttpStatusCode.TooManyRequests);
        server.Requests.Should().ContainSingle();
        Warnings.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task Call_ServerAsksForALongWait_LogsTheWaitAndTheLimit(
        AIAgentFrameworkClientType clientType, bool streaming)
    {
        // The error is the server's own, so only the log says why the call was not tried again.
        using var server = new AnthropicStubServer(Busy((InSeconds, "7200")));

        await Record.ExceptionAsync(() => SendAsync(server, clientType, streaming));

        Warnings.Should().ContainSingle().Which.Should().Contain("at least 7200 seconds").And.Contain("60 seconds");
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task CallWithoutProviderRetry_ServerAsksForALongWait_IsUnchanged(
        AIAgentFrameworkClientType clientType, bool streaming)
    {
        // A fallback chain retries by its own rules, so a warning that the call won't be tried again could be wrong.
        using var server = new AnthropicStubServer(Busy((InSeconds, "7200")));
        var chat = await CreateFactory(clientType, server).GetChatClientWithoutProviderRetryAsync(
            clientType, AnthropicLoopback.Model, _timeout.Token);

        var failure = await Record.ExceptionAsync(() => SendAsync(chat, streaming));

        AssertServersOwnError(failure, HttpStatusCode.TooManyRequests);
        server.Requests.Should().ContainSingle();
        Warnings.Should().BeEmpty();
    }

    public void Dispose()
    {
        foreach (var factory in _factories)
            factory.Dispose();
        _timeout.Dispose();
    }

    private IEnumerable<string> Warnings =>
        _logger.Entries.Where(e => e.Level >= LogLevel.Warning).Select(e => e.Message);

    private static AnthropicStubReply Busy(params (string Name, string Value)[] headers) => Busy(429, headers);

    private static AnthropicStubReply Busy(int status, params (string Name, string Value)[] headers) =>
        AnthropicStubReply.Error(status, "rate_limit_error", "the server's own words").WithHeaders(headers);

    private static (string, string)[] Headers(string name, string value, string? otherName, string? otherValue) =>
        otherName is null ? [(name, value)] : [(name, value), (otherName, otherValue!)];

    /// <summary>Fails if the call waited until the test's time ran out, or if the server's reply was lost.</summary>
    private static void AssertServersOwnError(Exception? failure, HttpStatusCode status)
    {
        var error = failure.Should().BeAssignableTo<AnthropicApiException>().Subject;
        error.StatusCode.Should().Be(status);
        error.Message.Should().Contain("the server's own words");
    }

    private ChatClientFactory CreateFactory(AIAgentFrameworkClientType clientType, AnthropicStubServer server)
    {
        var factory = AnthropicLoopback.CreateFactory(clientType, server, logger: _logger);
        _factories.Add(factory);
        return factory;
    }

    private async Task<ChatResponse> SendAsync(
        AnthropicStubServer server,
        AIAgentFrameworkClientType clientType = AIAgentFrameworkClientType.AnthropicDirect,
        bool streaming = false) =>
        await SendAsync(
            await CreateFactory(clientType, server).GetChatClientAsync(
                clientType, AnthropicLoopback.Model, _timeout.Token),
            streaming);

    private async Task<ChatResponse> SendAsync(IChatClient chat, bool streaming) =>
        streaming
            ? await chat.GetStreamingResponseAsync("hi", null, _timeout.Token).ToChatResponseAsync(_timeout.Token)
            : await chat.GetResponseAsync("hi", null, _timeout.Token);
}
