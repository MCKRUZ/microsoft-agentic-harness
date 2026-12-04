using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Infrastructure.AI.Clients;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Infrastructure.AI.Tests.Factories;

/// <summary>
/// Pins what <see cref="ClaudeRetryWaitLimitHandler"/> leaves for the Claude SDK to read. The SDK reads the wait
/// again, later, with its own clock, so it must not be able to get a different answer from the one checked here.
/// </summary>
/// <remarks>
/// These call the handler directly, because a test cannot move the SDK's clock.
/// <see cref="AnthropicRetryWaitTests"/> covers the same limit through the real SDK.
/// </remarks>
public sealed class ClaudeRetryWaitLimitHandlerTests
{
    private const string InSeconds = "Retry-After";
    private const string InMilliseconds = "Retry-After-Ms";
    private const string ShouldRetry = "X-Should-Retry";

    /// <summary>
    /// A date can mean a different wait a moment later. A time with no date means today, so just before midnight
    /// it can be a moment away, and just after midnight almost a whole day away.
    /// </summary>
    [Theory]
    [InlineData("Fri, 31 Dec 1999 23:59:59 GMT")]
    [InlineData("1999-12-31T23:59:59")]
    [InlineData("00:00:00")]
    [InlineData("00:00:05")]
    [InlineData("12:00")]
    [InlineData("23:59:59")]
    [InlineData("31 Dec")]
    [InlineData("1 Jan")]
    public async Task Send_WaitIsADate_LeavesNoDateForTheSdkToReadAgain(string value)
    {
        using var alone = await SendAsync(null, (InSeconds, value));
        using var afterANumber = await SendAsync(null, (InMilliseconds, "soon"), (InSeconds, "1"), (InSeconds, value));

        AssertStoppedOrOnlyACheckedNumberIsLeft(alone);
        AssertStoppedOrOnlyACheckedNumberIsLeft(afterANumber);
    }

    [Theory]
    [InlineData("R")]
    [InlineData("o")]
    public async Task Send_AllowedDate_BecomesTheNumberThatWasChecked(string format)
    {
        var date = DateTimeOffset.UtcNow.AddSeconds(40).ToString(format, CultureInfo.InvariantCulture);

        using var response = await SendAsync(null, (InSeconds, date));

        Values(response, ShouldRetry).Should().BeEmpty();
        Values(response, InSeconds).Should().BeEmpty();
        Number(Values(response, InMilliseconds).Should().ContainSingle().Subject).Should().BeInRange(20_000, 40_000);
    }

    /// <summary>
    /// The SDK must wait for the value that was checked, which is the longest, whichever header has it. It is rounded
    /// up to a whole millisecond, which must not make a tiny wait zero, or take any wait past the limit.
    /// </summary>
    [Theory]
    [InlineData(InSeconds, "2", InMilliseconds, "30000", 30_000)]
    [InlineData(InSeconds, "30", InMilliseconds, "2000", 30_000)]
    [InlineData(InSeconds, "0.5", InSeconds, "60", 60_000)]
    [InlineData(InSeconds, "59.9999", InMilliseconds, "1", 60_000)]
    [InlineData(InMilliseconds, "0.0004", InSeconds, "0", 1)]
    public async Task Send_SeveralAllowedWaits_LeavesOnlyTheLongest(
        string header, string value, string otherHeader, string otherValue, double expectedMilliseconds)
    {
        using var response = await SendAsync(null, (header, value), (otherHeader, otherValue));

        Values(response, ShouldRetry).Should().BeEmpty();
        Values(response, InSeconds).Should().BeEmpty();
        Number(Values(response, InMilliseconds).Should().ContainSingle().Subject).Should().Be(expectedMilliseconds);
    }

    /// <summary>With no usable wait left to read, the SDK chooses its own short one.</summary>
    [Theory]
    [InlineData("soon")]
    [InlineData("NaN")]
    [InlineData("0")]
    [InlineData("-7200")]
    [InlineData("-Infinity")]
    public async Task Send_NoUsableWait_LeavesNothingToRead(string value)
    {
        using var response = await SendAsync(null, (InSeconds, value), (InMilliseconds, value));

        Values(response, ShouldRetry).Should().BeEmpty();
        Values(response, InSeconds).Should().BeEmpty();
        Values(response, InMilliseconds).Should().BeEmpty();
    }

    /// <summary>Each value really arrives on its own here. A web server may join repeated headers into one.</summary>
    [Theory]
    [InlineData(InSeconds, "1", "7200")]
    [InlineData(InSeconds, "7200", "1")]
    [InlineData(InMilliseconds, "1", "7200000")]
    [InlineData(InMilliseconds, "7200000", "1")]
    public async Task Send_RepeatedHeaderHidesALongWait_IsStopped(string header, string first, string second)
    {
        using var response = await SendAsync(null, (header, first), (header, second));

        Values(response, ShouldRetry).Should().Equal("false");
        Values(response, header).Should().Equal(first, second);
    }

    /// <summary>
    /// JSON has no number for infinity, so a log that writes JSON throws on one. If that error got out of the
    /// handler, the server's reply would be lost.
    /// </summary>
    [Theory]
    [InlineData(InSeconds, "Infinity")]
    [InlineData(InSeconds, "1e400")]
    [InlineData(InSeconds, "1e300")]
    [InlineData(InMilliseconds, "Infinity")]
    [InlineData(InMilliseconds, "1e400")]
    public async Task Send_WaitIsTooLargeForAJsonLog_IsStoppedAndKeepsTheReply(string header, string value)
    {
        var logger = new JsonLogger();

        using var response = await SendAsync(logger, (header, value));

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        Values(response, ShouldRetry).Should().Equal("false");

        // The longest the SDK would ever wait: int.MaxValue milliseconds.
        logger.Written.Should().ContainSingle().Which.Should().Contain("\"RequestedWaitSeconds\":2147483.647");
    }

    private static void AssertStoppedOrOnlyACheckedNumberIsLeft(HttpResponseMessage response)
    {
        // Whether a time of day is too far away depends on when the test runs, so both results are allowed.
        if (Values(response, ShouldRetry) is ["false"])
            return;

        Values(response, InSeconds).Should().BeEmpty();
        Values(response, InMilliseconds).Should().HaveCountLessThanOrEqualTo(1);
        Values(response, InMilliseconds).Select(Number).Where(wait => wait is not (> 0 and <= 60_000))
            .Should().BeEmpty();
    }

    private static double Number(string value) => double.Parse(value, CultureInfo.InvariantCulture);

    private static string[] Values(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? [.. values] : [];

    private static async Task<HttpResponseMessage> SendAsync(
        ILogger? logger, params (string Name, string Value)[] headers)
    {
        using var invoker = new HttpMessageInvoker(new ClaudeRetryWaitLimitHandler(new BusyServer(headers), logger));
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://localhost/");
        return await invoker.SendAsync(request, CancellationToken.None);
    }

    private sealed class BusyServer((string Name, string Value)[] headers) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            foreach (var (name, value) in headers)
                response.Headers.TryAddWithoutValidation(name, value).Should().BeTrue();
            return Task.FromResult(response);
        }
    }

    /// <summary>Writes each logged number the way .NET's own JSON console log does.</summary>
    private sealed class JsonLogger : ILogger
    {
        public List<string> Written { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Written.Add(JsonSerializer.Serialize(
                ((IEnumerable<KeyValuePair<string, object?>>)state!).ToDictionary(pair => pair.Key, pair => pair.Value)));
    }
}
