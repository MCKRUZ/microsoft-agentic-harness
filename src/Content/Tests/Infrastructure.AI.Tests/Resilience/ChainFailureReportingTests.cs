using Application.AI.Common.Exceptions;
using Application.AI.Common.Interfaces.Resilience;
using Domain.AI.Resilience;
using FluentAssertions;
using Infrastructure.AI.Resilience;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Moq;
using Polly;
using Polly.CircuitBreaker;
using Xunit;

namespace Infrastructure.AI.Tests.Resilience;

/// <summary>
/// Tests what operators are told when a fallback chain fails: the cause on the final error, and how each failure is
/// logged.
/// </summary>
public sealed class ChainFailureReportingTests
{
    private static readonly Exception Settings = new AiProviderNotConfiguredException("Set the key.");
    private static readonly Exception Wrapped = new InvalidOperationException("wrapper", Settings);
    private static readonly Exception Down = new HttpRequestException("first is down");
    private static readonly Exception AlsoDown = new HttpRequestException("second is down");
    private static readonly Exception Open = new BrokenCircuitException("open");

    private readonly Mock<ILogger<ResilientChatClient>> _logger = new();

    public static TheoryData<string, bool> Causes()
    {
        var cases = new TheoryData<string, bool>();
        foreach (var name in CauseCases.Keys)
        {
            cases.Add(name, false);
            cases.Add(name, true);
        }

        return cases;
    }

    /// <summary>What each provider fails with, in order, then the cause the final error must have.</summary>
    private static Dictionary<string, (Exception First, Exception Second, Exception Cause)> CauseCases => new()
    {
        ["settings, then down"] = (Settings, Down, Settings),
        ["down, then settings"] = (Down, Settings, Settings),
        ["wrapped settings, then down"] = (Wrapped, Down, Wrapped),
        ["settings, then open"] = (Settings, Open, Settings),
        ["down, then open"] = (Down, Open, Down),
        ["open, then down"] = (Open, Down, Down),
        ["both down"] = (Down, AlsoDown, AlsoDown),
        ["both open"] = (Open, Open, Open)
    };

    [Theory]
    [MemberData(nameof(Causes))]
    public async Task EveryProviderFails_TheCauseIsTheMostUsefulFailure(string name, bool streaming)
    {
        var (first, second, cause) = CauseCases[name];

        var failure = await CallAsync(streaming, Failing(first), Failing(second));

        failure.Should().BeOfType<ProviderExhaustedException>().Which.InnerException.Should().BeSameAs(cause);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABreakerIsOpen_IsLoggedAtDebug_AndAnotherFailureAtWarning(bool streaming)
    {
        await CallAsync(streaming, Failing(Open), Failing(Down));

        Logged(Open).Should().Equal(LogLevel.Debug);
        Logged(Down).Should().Equal(LogLevel.Warning);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SettingUpAProviderFailsUnexpectedly_TheOriginalErrorIsLoggedOnceAtError(bool streaming)
    {
        var error = new NotSupportedException("code error");
        using var deferred = new DeferredChatClient(
            () => Task.FromException<IChatClient>(error), ResilienceTestSupport.CreateClassifier());

        var failure = await CallAsync(streaming, deferred, Failing(Down));

        failure.Should().BeSameAs(error);
        Logged(error).Should().Equal(LogLevel.Error);
        _logger.Invocations.Should().HaveCount(1);
    }

    /// <summary>The level of each log entry that has this exception.</summary>
    private IEnumerable<LogLevel> Logged(Exception error) =>
        _logger.Invocations.Where(i => i.Arguments.Contains(error)).Select(i => (LogLevel)i.Arguments[0]);

    private async Task<Exception?> CallAsync(bool streaming, IChatClient first, IChatClient second)
    {
        using var chain = new ResilientChatClient(
            [Entry("first", first), Entry("second", second)],
            Mock.Of<IProviderHealthMonitor>(),
            ResilienceTestSupport.CreateClassifier(),
            _logger.Object);

        return await Record.ExceptionAsync(async () =>
        {
            if (streaming)
                await chain.GetStreamingResponseAsync([]).ToChatResponseAsync();
            else
                await chain.GetResponseAsync([]);
        });
    }

    private static ResilientChatClient.ProviderEntry Entry(string name, IChatClient client) =>
        new(name, client, ResiliencePipeline<ChatResponse>.Empty, ResiliencePipeline.Empty);

    private static IChatClient Failing(Exception error)
    {
        var client = new Mock<IChatClient>();
        client.Setup(c => c.GetResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(error);
        client.Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Throws(error);
        return client.Object;
    }
}
