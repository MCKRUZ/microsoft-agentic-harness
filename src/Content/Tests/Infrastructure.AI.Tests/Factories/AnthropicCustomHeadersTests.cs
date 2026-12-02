using System.Collections.Concurrent;
using Application.AI.Common.Exceptions;
using Application.AI.Common.Interfaces;
using Domain.AI.Resilience;
using Domain.Common.Config.AI;
using FluentAssertions;
using Infrastructure.AI.Clients;
using Infrastructure.AI.Tests.Factories.Support;
using Infrastructure.AI.Tests.Resilience;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Infrastructure.AI.Tests.Factories;

/// <summary>
/// Pins that Claude calls fail while <c>ANTHROPIC_CUSTOM_HEADERS</c> is set. The Claude SDK adds that setting's
/// headers to every request, and one of them can be another login, which would be sent beside the harness's own.
/// </summary>
/// <remarks>
/// The SDK reads the setting once and keeps the result, so each test uses a <see cref="FreshClaudeCode"/>. The
/// tests named <c>Sdk_</c> show what the SDK does without the harness. If one fails after an SDK update, check
/// that the harness still blocks every header the SDK can send.
/// </remarks>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class AnthropicCustomHeadersTests : IDisposable
{
    private const string Setting = "ANTHROPIC_CUSTOM_HEADERS";
    private const string Value = "made-up-header-value";
    private const string ExtraHeader = "x-canary: " + Value;

    private static readonly AIAgentFrameworkClientType[] ClaudeTypes =
        [AIAgentFrameworkClientType.Anthropic, AIAgentFrameworkClientType.AnthropicDirect];

    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));
    private readonly string? _original = Environment.GetEnvironmentVariable(Setting);
    private readonly FreshClaudeCode _code = new();
    private readonly AnthropicStubServer _server = new(AnthropicStubReply.Text("hello back"));

    public AnthropicCustomHeadersTests() => Set(null);

    /// <summary>
    /// Values that must be blocked, for both Claude client types, without and with streaming. The last one has
    /// no header in it, but a later SDK could read it differently.
    /// </summary>
    public static TheoryData<AIAgentFrameworkClientType, string, bool> BlockedValues
    {
        get
        {
            var data = new TheoryData<AIAgentFrameworkClientType, string, bool>();
            foreach (var clientType in ClaudeTypes)
            {
                foreach (var value in new[]
                    { ExtraHeader, "Authorization: Bearer " + Value, "x-api-key: " + Value,
                      "anthropic-version: " + Value, "\n \n" + ExtraHeader, Value })
                {
                    data.Add(clientType, value, false);
                    data.Add(clientType, value, true);
                }
            }

            return data;
        }
    }

    /// <summary>Both Claude client types, with every combination of two true or false values.</summary>
    public static TheoryData<AIAgentFrameworkClientType, bool, bool> ClaudeTypesAndTwoFlags
    {
        get
        {
            var data = new TheoryData<AIAgentFrameworkClientType, bool, bool>();
            foreach (var clientType in ClaudeTypes)
            {
                data.Add(clientType, false, false);
                data.Add(clientType, false, true);
                data.Add(clientType, true, false);
                data.Add(clientType, true, true);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(BlockedValues))]
    public async Task Call_HeadersAreSet_FailsWithoutSendingOrRevealingThem(
        AIAgentFrameworkClientType clientType, string value, bool streaming)
    {
        Set(value);
        var factory = _code.CreateFactory(clientType, _server.BaseUrl);

        await AssertOnlyTheCallFailsAsync(factory, clientType, streaming);
    }

    /// <summary>The block must not stop an app that has no headers set.</summary>
    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic, null)]
    [InlineData(AIAgentFrameworkClientType.Anthropic, " ")]
    [InlineData(AIAgentFrameworkClientType.Anthropic, "\r\n")]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, null)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, " ")]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, "\r\n")]
    public async Task Call_NoHeadersAreSet_IsSentWithOnlyTheConfiguredKey(
        AIAgentFrameworkClientType clientType, string? value)
    {
        Set(value);
        var factory = _code.CreateFactory(clientType, _server.BaseUrl);

        await SendAsync(factory, clientType);

        factory.GetProviderStatus().IsConfigured.Should().BeTrue();
        AssertOnlyOurKeySent(clientType, requests: 1);
    }

    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect)]
    public async Task Call_HeadersAreAddedAfterTheFirstCall_AreNeverSent(AIAgentFrameworkClientType clientType)
    {
        await SendAsync(_code.CreateFactory(clientType, _server.BaseUrl), clientType);
        Set(ExtraHeader);

        await SendAsync(_code.CreateFactory(clientType, _server.BaseUrl), clientType);

        AssertOnlyOurKeySent(clientType, requests: 2);
    }

    /// <summary>
    /// The startup check makes the SDK read the setting too. Otherwise a header added before the first call would
    /// be sent, although startup had found none.
    /// </summary>
    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect)]
    public async Task Call_HeadersAreAddedBetweenStartupAndTheFirstCall_AreNeverSent(
        AIAgentFrameworkClientType clientType)
    {
        var factory = _code.CreateFactory(clientType, _server.BaseUrl);
        Set(ExtraHeader);

        await SendAsync(factory, clientType);

        AssertOnlyOurKeySent(clientType, requests: 1);
    }

    /// <summary>The same gap when another type is active, so startup does not check the setting.</summary>
    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect)]
    public async Task Call_ClaudeIsNotActive_AndHeadersAreAddedAfterStartup_Fails(
        AIAgentFrameworkClientType clientType)
    {
        var factory = _code.CreateFactory(
            clientType, _server.BaseUrl, c => c.ClientType = AIAgentFrameworkClientType.Echo);
        Set(ExtraHeader);

        await AssertOnlyTheCallFailsAsync(factory, clientType);
    }

    /// <summary>The SDK may still hold the headers after the setting is removed, so only a restart can help.</summary>
    [Theory]
    [MemberData(nameof(ClaudeTypesAndTwoFlags))]
    public async Task Call_HeadersAreRemovedWhileTheAppRuns_StillFails(
        AIAgentFrameworkClientType clientType, bool callFirst, bool useNewFactory)
    {
        Set(ExtraHeader);
        var factory = _code.CreateFactory(clientType, _server.BaseUrl);
        if (callFirst)
            await Record.ExceptionAsync(() => SendAsync(factory, clientType));
        Set(null);
        if (useNewFactory)
            factory = _code.CreateFactory(clientType, _server.BaseUrl);

        await AssertOnlyTheCallFailsAsync(factory, clientType);

        factory.GetProviderStatus().IsConfigured.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(ClaudeTypesAndTwoFlags))]
    public async Task FallbackChain_HeadersAreSet_TheOtherModelStillAnswers(
        AIAgentFrameworkClientType claude, bool claudeFirst, bool streaming)
    {
        Set(ExtraHeader);
        var factory = _code.CreateFactory(claude, _server.BaseUrl);
        AIAgentFrameworkClientType[] order = claudeFirst
            ? [claude, AIAgentFrameworkClientType.Echo]
            : [AIAgentFrameworkClientType.Echo, claude];

        using var chain = await AnthropicLoopback.CreateChainAsync(factory, order);
        var reply = await SendAsync(chain, streaming);

        reply.Text.Should().Be((await SendAsync(new EchoChatClient(), streaming)).Text).And.NotBeEmpty();
        _server.Requests.Count.Should().Be(0);
    }

    /// <summary>
    /// The health page, dashboard and startup log all show this entry. It has to say "remove", because their own
    /// wording is about settings that need a value.
    /// </summary>
    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect)]
    public void GetProviderStatus_HeadersAreSet_SaysToRemoveThemAndNeverShowsThem(
        AIAgentFrameworkClientType clientType)
    {
        Set(ExtraHeader);
        using var logs = new RecordingLoggerProvider();

        var status = _code.CreateFactory(clientType, _server.BaseUrl, logs: logs).GetProviderStatus();

        status.IsConfigured.Should().BeFalse();
        status.MissingSettings.Should().Equal($"{Setting} (remove it)");
        logs.Messages.Should().ContainSingle(m => m.Contains($"{Setting} (remove it)"));
        logs.Messages.Should().NotContain(m => m.Contains(Value));
    }

    [Fact]
    public void GetProviderStatus_HeadersAreSetAndTheKeyIsMissing_NamesBoth()
    {
        Set(ExtraHeader);
        var factory = _code.CreateFactory(
            AIAgentFrameworkClientType.AnthropicDirect, _server.BaseUrl, c => c.ApiKey = "");

        factory.GetProviderStatus().MissingSettings.Should()
            .Equal("AppConfig:AI:AgentFramework:ApiKey", $"{Setting} (remove it)");
    }

    /// <summary>
    /// A caller that chooses a model by availability must get the error from a blocked Claude, not an answer from a
    /// different model. So a blocked Claude must stay available and let the call fail.
    /// </summary>
    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect)]
    public void Availability_HeadersAreSet_DoesNotChangeForAnyType(AIAgentFrameworkClientType clientType)
    {
        var before = _code.CreateFactory(clientType, _server.BaseUrl).GetAvailableProviders();
        Set(ExtraHeader);

        var factory = new FreshClaudeCode().CreateFactory(clientType, _server.BaseUrl);

        before[clientType].Should().BeTrue();
        factory.GetAvailableProviders().Should().Equal(before);
        factory.GetMissingSettings(clientType).Should().BeEmpty();
    }

    /// <summary>Every type that is not Claude, including any added later.</summary>
    public static TheoryData<AIAgentFrameworkClientType> OtherTypes =>
        new(Enum.GetValues<AIAgentFrameworkClientType>().Except(ClaudeTypes));

    [Theory]
    [MemberData(nameof(OtherTypes))]
    public void GetProviderStatus_HeadersAreSet_DoesNotChangeForOtherTypes(AIAgentFrameworkClientType clientType)
    {
        var before = _code.CreateFactory(clientType, _server.BaseUrl).GetProviderStatus();
        Set(ExtraHeader);

        var after = new FreshClaudeCode().CreateFactory(clientType, _server.BaseUrl).GetProviderStatus();

        after.Should().BeEquivalentTo(before);
    }

    /// <summary>Shows why the block exists, and why removing the setting is not enough.</summary>
    [Fact]
    public async Task Sdk_HeadersAreSet_SendsThem_EvenAfterTheyAreRemoved()
    {
        Set(ExtraHeader);
        var chat = _code.CreateSdkClient(_server.BaseUrl);

        await SendAsync(chat, streaming: false);
        Set(null);
        await SendAsync(chat, streaming: false);

        _server.Requests.Select(r => r.Canary).Should().Equal(Value, Value);
    }

    /// <summary>Shows why headers added later do not need to be blocked.</summary>
    [Fact]
    public async Task Sdk_HeadersAreAddedAfterTheFirstCall_NeverSendsThem()
    {
        await SendAsync(_code.CreateSdkClient(_server.BaseUrl), streaming: false);
        Set(ExtraHeader);

        await SendAsync(_code.CreateSdkClient(_server.BaseUrl), streaming: false);

        _server.Requests.Select(r => r.Canary).Should().Equal(null, null);
    }

    public void Dispose()
    {
        Set(_original);
        _server.Dispose();
        _timeout.Dispose();
    }

    private static void Set(string? value) => Environment.SetEnvironmentVariable(Setting, value);

    /// <summary>Builds the client outside the expected failure, because an app must be able to build it.</summary>
    private async Task AssertOnlyTheCallFailsAsync(
        IChatClientFactory factory, AIAgentFrameworkClientType clientType, bool streaming = false)
    {
        var chat = await factory.GetChatClientAsync(clientType, AnthropicLoopback.Model, _timeout.Token);

        var failure = await Record.ExceptionAsync(() => SendAsync(chat, streaming));

        (failure?.ToString() ?? "").Should().NotContain(Value);
        failure.Should().BeOfType<AiProviderNotConfiguredException>()
            .Which.Message.Should().Contain(Setting).And.ContainEquivalentOf("remove").And.ContainEquivalentOf("restart");
        ResilienceTestSupport.CreateClassifier().Classify(failure!, CancellationToken.None).Kind.Should().Be(
            ProviderFailureKind.FatalForProvider, "it must not be retried, count against the model or stop a chain");
        _server.Requests.Count.Should().Be(0);
    }

    private void AssertOnlyOurKeySent(AIAgentFrameworkClientType clientType, int requests)
    {
        _server.Requests.Count.Should().Be(requests);
        _server.Requests.Select(r => r.Canary).Should().OnlyContain(canary => canary == null);
        foreach (var request in _server.Requests)
            AnthropicLoopback.AssertOnlyConfiguredKeySent(request, clientType);
    }

    private async Task<ChatResponse> SendAsync(
        IChatClientFactory factory, AIAgentFrameworkClientType clientType) =>
        await SendAsync(
            await factory.GetChatClientAsync(clientType, AnthropicLoopback.Model, _timeout.Token), streaming: false);

    private async Task<ChatResponse> SendAsync(IChatClient chat, bool streaming)
    {
        ChatMessage[] messages = [new(ChatRole.User, "hi")];

        return streaming
            ? await chat.GetStreamingResponseAsync(messages, null, _timeout.Token)
                .ToChatResponseAsync(_timeout.Token)
            : await chat.GetResponseAsync(messages, null, _timeout.Token);
    }

    /// <summary>Keeps every message and exception logged by a fresh copy, whose logger types the test cannot name.</summary>
    private sealed class RecordingLoggerProvider : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public IReadOnlyList<string> Messages => [.. _messages];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            _messages.Enqueue(formatter(state, exception) + exception);

        public void Dispose()
        {
        }
    }
}
