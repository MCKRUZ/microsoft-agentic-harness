using System.Runtime.CompilerServices;
using Application.AI.Common.Exceptions;
using Application.AI.Common.Interfaces;
using Azure.Identity;
using Domain.AI.Resilience;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using Domain.Common.Config.AI.Resilience;
using FluentAssertions;
using Infrastructure.AI.Resilience;
using Infrastructure.AI.Tests.Factories.Support;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests.Resilience;

/// <summary>
/// Tests how a whole fallback chain copes when a model cannot be built, has bad settings, or fails and recovers.
/// </summary>
/// <remarks>
/// Tests about settings use the real client factory. A mock one builds a client whatever the settings are, so it
/// would hide a setting that stops the chain from being built.
/// </remarks>
public sealed class FallbackChainFailureTests : IDisposable
{
    private const string BadKey = "not a key";
    private const string Secret = "s3cret";
    private const string MalformedAddress = "not-an-address?key=" + Secret;

    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task GetChain_SetupHitsAnUnexpectedError_FailsEvenWithAWorkingModel_AndTheNextCallBuildsItAgain(
        int errorIndex)
    {
        var error = UnexpectedError(errorIndex);
        var builds = 0;
        var provider = CreateProvider(
            ResilienceTestSupport.CreateConfig(),
            ("main", () => builds++ == 0
                ? Task.FromException<IChatClient>(error)
                : Task.FromResult<IChatClient>(new SwitchableChatClient("main"))),
            ("backup", () => Task.FromResult<IChatClient>(new SwitchableChatClient("backup"))));

        var first = await Record.ExceptionAsync(() => provider.GetResilientChatClientAsync());
        var chain = await provider.GetResilientChatClientAsync();

        first.Should().BeSameAs(error);
        (await SendAsync(chain, streaming: false)).Should().Be("main");
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task Chain_SettingAModelUpAgainHitsAnUnexpectedError_EveryCallFailsWithIt_UntilItIsFixed(
        int errorIndex, bool streaming)
    {
        var error = UnexpectedError(errorIndex);
        Exception? failure = new HttpRequestException("temporary");
        var builds = 0;
        var backup = new SwitchableChatClient("backup");
        // Two counted failures would open the breaker. The calls after that would then use the backup instead.
        using var chain = await CreateProvider(
            ResilienceTestSupport.CreateConfig(minimumThroughput: 2),
            ("main", () =>
            {
                builds++;
                return failure is null
                    ? Task.FromResult<IChatClient>(new SwitchableChatClient("main"))
                    : Task.FromException<IChatClient>(failure);
            }),
            ("backup", () => Task.FromResult<IChatClient>(backup)))
            .GetResilientChatClientAsync();

        failure = error;
        for (var call = 0; call < 6; call++)
            (await Record.ExceptionAsync(() => SendAsync(chain, streaming))).Should().BeSameAs(error);

        backup.CallCount.Should().Be(0, "an unexpected error must not be hidden by a backup's answer");
        builds.Should().Be(7, "each call tries once, because repeating an unexpected error may not be safe");

        failure = null;
        (await SendAsync(chain, streaming)).Should().Be("main");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Chain_AModelCannotBeBuiltAtFirst_TheBackupAnswersUntilItCan(bool badSetting, bool streaming)
    {
        var broken = true;
        var builds = 0;
        // A bad setting must not open the breaker. A provider that is down may, so that case never reaches it.
        var config = ResilienceTestSupport.CreateConfig(minimumThroughput: badSetting ? 2 : 100);
        using var chain = await CreateProvider(
            config,
            ("main", () =>
            {
                builds++;
                if (!broken)
                    return Task.FromResult<IChatClient>(new SwitchableChatClient("main"));
                return Task.FromException<IChatClient>(badSetting
                    ? new AiProviderNotConfiguredException("Set the key.")
                    : new HttpRequestException("temporary"));
            }),
            ("backup", () => Task.FromResult<IChatClient>(new SwitchableChatClient("backup"))))
            .GetResilientChatClientAsync();

        for (var call = 0; call < 6; call++)
            (await SendAsync(chain, streaming)).Should().Be("backup");

        broken = false;
        (await SendAsync(chain, streaming)).Should().Be("main");

        var buildsWhenItWorked = builds;
        (await SendAsync(chain, streaming)).Should().Be("main");
        builds.Should().Be(buildsWhenItWorked, "a model that was built must be kept");
    }

    [Fact]
    public async Task Chain_ManyCallsWhileAModelIsBeingSetUpAgain_SetItUpOnce()
    {
        var builds = 0;
        var release = new TaskCompletionSource();
        using var chain = await CreateProvider(
            ResilienceTestSupport.CreateConfig(),
            ("main", async () =>
            {
                if (Interlocked.Increment(ref builds) == 1)
                    throw new HttpRequestException("temporary");
                await release.Task;
                return new SwitchableChatClient("main");
            }))
            .GetResilientChatClientAsync();

        var calls = Enumerable.Range(0, 8).Select(_ => SendAsync(chain, streaming: false)).ToList();
        release.SetResult();

        (await Task.WhenAll(calls)).Should().AllBe("main");
        builds.Should().Be(2, "one build failed, and the calls must share the next one");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chain_OneCallerCancelsWhileAModelIsBeingSetUpAgain_OnlyThatCallStops(bool streaming)
    {
        var builds = 0;
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var backup = new SwitchableChatClient("backup");
        using var chain = await CreateProvider(
            ResilienceTestSupport.CreateConfig(),
            ("main", async () =>
            {
                if (Interlocked.Increment(ref builds) == 1)
                    throw new HttpRequestException("temporary");
                started.TrySetResult();
                await release.Task;
                return new SwitchableChatClient("main");
            }),
            ("backup", () => Task.FromResult<IChatClient>(backup)))
            .GetResilientChatClientAsync();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_timeout.Token);

        var cancelled = SendAsync(chain, streaming, cancel.Token);
        var other = SendAsync(chain, streaming);
        await started.Task.WaitAsync(_timeout.Token);
        await cancel.CancelAsync();
        var failure = await Record.ExceptionAsync(() => cancelled.WaitAsync(_timeout.Token));
        release.SetResult();

        failure.Should().BeAssignableTo<OperationCanceledException>();
        _timeout.IsCancellationRequested.Should().BeFalse("the call must stop when its caller cancels");
        (await other).Should().Be("main");
        backup.CallCount.Should().Be(0, "nobody is waiting for the cancelled call");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Chain_AStreamFailsToStart_EveryAttemptIsDisposed(int kind)
    {
        // The first lets a backup answer. The other two stop the chain in different places.
        Exception error = kind switch
        {
            0 => new HttpRequestException("down", null, System.Net.HttpStatusCode.ServiceUnavailable),
            1 => new HttpRequestException("refused", null, System.Net.HttpStatusCode.Unauthorized),
            _ => new UnexpectedProviderSetupException(new NotSupportedException("code error"))
        };
        var updates = new Mock<IAsyncEnumerator<ChatResponseUpdate>>();
        updates.Setup(u => u.MoveNextAsync()).Returns(() => ValueTask.FromException<bool>(error));
        using var chain = await CreateChainWithStreamAsync(updates, new SwitchableChatClient("backup"));

        await Record.ExceptionAsync(() => SendAsync(chain, streaming: true));

        var attempts = updates.Invocations.Count(i => i.Method.Name == nameof(updates.Object.MoveNextAsync));
        attempts.Should().BePositive();
        updates.Verify(u => u.DisposeAsync(), Times.Exactly(attempts));
    }

    [Fact]
    public async Task Chain_AStreamHasNoUpdates_ItIsTheAnswer_AndNoBackupIsUsed()
    {
        var updates = new Mock<IAsyncEnumerator<ChatResponseUpdate>>();
        updates.Setup(u => u.MoveNextAsync()).Returns(() => ValueTask.FromResult(false));
        var backup = new SwitchableChatClient("backup");
        using var chain = await CreateChainWithStreamAsync(updates, backup);

        (await SendAsync(chain, streaming: true)).Should().BeEmpty();

        backup.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task GetChain_AModelCannotBeBuilt_LogsWhichOneAndWhy()
    {
        var logger = new Mock<ILogger<ResilientChatClientProvider>>();
        using var chain = await CreateProvider(
            ResilienceTestSupport.CreateConfig(), logger.Object,
            ("broken", () => Task.FromException<IChatClient>(new AiProviderNotConfiguredException("Set the key."))),
            ("backup", () => Task.FromResult<IChatClient>(new SwitchableChatClient("backup"))))
            .GetResilientChatClientAsync();

        logger.Verify(l => l.Log(
            LogLevel.Warning, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains("broken")),
            It.IsNotNull<AiProviderNotConfiguredException>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Fact]
    public async Task GetChain_CalledManyTimesAtOnce_BuildsItOnce()
    {
        var builds = 0;
        var release = new TaskCompletionSource();
        var factory = new Mock<IChatClientFactory>();
        factory.Setup(f => f.GetChatClientWithoutProviderRetryAsync(
                It.IsAny<AIAgentFrameworkClientType>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                Interlocked.Increment(ref builds);
                await release.Task;
                return new FakeChatClient("ok");
            });
        var provider = CreateProvider(
            factory.Object, ResilienceTestSupport.CreateConfig(), (AIAgentFrameworkClientType.OpenAI, "a"));
        using var start = new Barrier(8);

        var calls = Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait(_timeout.Token);
            return provider.GetResilientChatClientAsync();
        }, _timeout.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToList();
        var pending = await Task.WhenAll(calls);
        release.SetResult();
        var chains = await Task.WhenAll(pending);

        builds.Should().Be(1);
        chains.Distinct().Should().ContainSingle();
    }

    public static TheoryData<AIAgentFrameworkClientType, bool, bool> ModelsThatCannotBeBuilt
    {
        get
        {
            var data = new TheoryData<AIAgentFrameworkClientType, bool, bool>();
            foreach (var clientType in new[]
                {
                    AIAgentFrameworkClientType.AnthropicDirect, AIAgentFrameworkClientType.Anthropic,
                    AIAgentFrameworkClientType.OpenAI, AIAgentFrameworkClientType.AzureOpenAI,
                    AIAgentFrameworkClientType.AzureAIInference, AIAgentFrameworkClientType.PersistentAgents,
                    AIAgentFrameworkClientType.FoundryDirectResponses
                })
            foreach (var first in new[] { true, false })
            foreach (var streaming in new[] { false, true })
                data.Add(clientType, first, streaming);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(ModelsThatCannotBeBuilt))]
    public async Task Chain_OneModelCannotBeBuilt_TheOtherStillAnswers(
        AIAgentFrameworkClientType broken, bool first, bool streaming)
    {
        using var factory = AnthropicLoopback.CreateFactory(broken, "http://127.0.0.1:1", c => c.ApiKey = "");
        (AIAgentFrameworkClientType, string)[] members =
            [(broken, "broken"), (AIAgentFrameworkClientType.Echo, "echo")];
        var provider = CreateProvider(
            factory, ResilienceTestSupport.CreateConfig(), first ? members : [members[1], members[0]]);

        using var chain = await provider.GetResilientChatClientAsync();

        (await SendAsync(chain, streaming)).Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Chain_OneModelHasAMalformedAddress_TheOtherStillAnswers(bool first, bool streaming)
    {
        const AIAgentFrameworkClientType broken = AIAgentFrameworkClientType.AzureAIInference;
        using var factory = AnthropicLoopback.CreateFactory(
            broken, "http://127.0.0.1:1", c => c.Endpoint = MalformedAddress);
        (AIAgentFrameworkClientType, string)[] members =
            [(broken, "broken"), (AIAgentFrameworkClientType.Echo, "echo")];
        using var chain = await CreateProvider(
                factory, ResilienceTestSupport.CreateConfig(), first ? members : [members[1], members[0]])
            .GetResilientChatClientAsync();

        (await SendAsync(chain, streaming)).Should().NotBeEmpty();
    }

    [Fact]
    public async Task Chain_TheOnlyModelHasAMalformedAddress_NamesTheSetting_WithoutShowingItsValue()
    {
        const AIAgentFrameworkClientType broken = AIAgentFrameworkClientType.AzureAIInference;
        using var factory = AnthropicLoopback.CreateFactory(
            broken, "http://127.0.0.1:1", c => c.Endpoint = MalformedAddress);
        using var chain = await CreateProvider(
            factory, ResilienceTestSupport.CreateConfig(), (broken, "broken")).GetResilientChatClientAsync();

        var failure = await Record.ExceptionAsync(() => SendAsync(chain, streaming: false));

        SettingsError(failure)?.Message.Should().Contain("AppConfig:AI:AgentFramework:Endpoint");
        SettingsError(failure).Should().NotBeNull();
        failure!.ToString().Should().NotContain(Secret);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chain_NoModelCanBeBuilt_EveryCallNamesTheSetting(bool streaming)
    {
        using var factory = AnthropicLoopback.CreateFactory(
            AIAgentFrameworkClientType.Anthropic, "http://127.0.0.1:1", c => c.ApiKey = "");
        using var chain = await CreateProvider(
            factory, ResilienceTestSupport.CreateConfig(minimumThroughput: 2),
            (AIAgentFrameworkClientType.Anthropic, "a"), (AIAgentFrameworkClientType.AnthropicDirect, "b"))
            .GetResilientChatClientAsync();

        for (var call = 0; call < 6; call++)
        {
            var failure = await Record.ExceptionAsync(() => SendAsync(chain, streaming));
            (SettingsError(failure)?.Message ?? "").Should().Contain("AppConfig:AI:AgentFramework:ApiKey");
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Chain_OneModelHasABadSettingAndTheOtherIsDown_EveryCallNamesTheSetting(
        bool badSettingFirst, bool streaming)
    {
        (string, Func<Task<IChatClient>>) bad = ("bad", () => Task.FromException<IChatClient>(
            new AiProviderNotConfiguredException("Set the key.")));
        (string, Func<Task<IChatClient>>) down = ("down", () => Task.FromResult<IChatClient>(
            new SwitchableChatClient("down") { Failing = true }));
        // The other model's breaker opens after two failures, so most of these calls come after that.
        using var chain = await CreateProvider(
            ResilienceTestSupport.CreateConfig(minimumThroughput: 2), badSettingFirst ? [bad, down] : [down, bad])
            .GetResilientChatClientAsync();

        for (var call = 0; call < 6; call++)
        {
            var failure = await Record.ExceptionAsync(() => SendAsync(chain, streaming));
            failure.Should().BeOfType<ProviderExhaustedException>();
            SettingsError(failure)?.Message.Should().Be("Set the key.");
            SettingsError(failure).Should().NotBeNull();
        }
    }

    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic, false)]
    [InlineData(AIAgentFrameworkClientType.Anthropic, true)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, false)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, true)]
    public async Task Chain_TheOnlyModelHasABadKey_EveryCallSaysToCheckTheKey(
        AIAgentFrameworkClientType clientType, bool streaming)
    {
        using var factory = AnthropicLoopback.CreateFactory(
            clientType, "http://127.0.0.1:1", c => c.ApiKey = BadKey);
        var config = ResilienceTestSupport.CreateConfig(minimumThroughput: 2);
        using var chain = await CreateProvider(factory, config, (clientType, "claude"))
            .GetResilientChatClientAsync();

        // The breaker opens after two failures that count, so most of these calls come after that.
        var failures = new List<Exception?>();
        for (var call = 0; call < 6; call++)
            failures.Add(await Record.ExceptionAsync(() => SendAsync(chain, streaming)));

        failures.Select(f => SettingsError(f) is not null).Should().AllBeEquivalentTo(true);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task Chain_SettingAModelUpHangs_ABackupAnswers(int errorIndex, bool streaming)
    {
        // The main model hangs while the chain is built, and again when it is set up inside each call.
        var provider = CreateProviderWithTimeLimit(
            stopped => StoppedError(errorIndex, stopped), new SwitchableChatClient("backup"));

        using var chain = await provider.GetResilientChatClientAsync(_timeout.Token);

        (await SendAsync(chain, streaming)).Should().Be("backup");
    }

    // Only streams are tested. A normal call stops waiting at the time limit, before it can see this error.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Chain_SettingAModelUpIsRejectedAfterTheTimeLimit_TheStreamFails_AndNoBackupIsUsed(int errorIndex)
    {
        Exception rejection = errorIndex switch
        {
            0 => new HttpRequestException("refused", null, System.Net.HttpStatusCode.Unauthorized),
            1 => new HttpRequestException("refused", null, System.Net.HttpStatusCode.PaymentRequired),
            _ => new AuthenticationFailedException("refused")
        };
        var backup = new SwitchableChatClient("backup");
        using var chain = await CreateProviderWithTimeLimit(_ => rejection, backup)
            .GetResilientChatClientAsync(_timeout.Token);

        var failure = await Record.ExceptionAsync(() => SendAsync(chain, streaming: true));

        failure.Should().BeOfType<ProviderFatalErrorException>().Which.InnerException.Should().BeSameAs(rejection);
        backup.CallCount.Should().Be(0, "the backup may use the same credentials");
    }

    [Fact]
    public async Task GetChain_SetupHitsACodeErrorAfterTheTimeLimit_FailsWithIt()
    {
        var error = UnexpectedError(0);
        var provider = CreateProviderWithTimeLimit(_ => error, new SwitchableChatClient("backup"));

        var failure = await Record.ExceptionAsync(() => provider.GetResilientChatClientAsync(_timeout.Token));

        failure.Should().BeSameAs(error);
    }

    // Only streams are tested, for the same reason.
    [Fact]
    public async Task Chain_ASettingsErrorIsCombinedWithTheTimeLimit_TheStreamNamesTheSetting()
    {
        var settingsError = new AiProviderNotConfiguredException("Set the key.");
        using var chain = await CreateProviderWithTimeLimit(
                stopped => new AggregateException(stopped, settingsError),
                new SwitchableChatClient("backup") { Failing = true })
            .GetResilientChatClientAsync(_timeout.Token);

        var failure = await Record.ExceptionAsync(() => SendAsync(chain, streaming: true));

        AiProviderNotConfiguredException.FindIn(failure).Should().BeSameAs(settingsError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chain_FailedModelRecovers_IsUsedAgainAfterTheBreak(bool streaming)
    {
        var main = new SwitchableChatClient("main") { Failing = true };
        var config = ResilienceTestSupport.CreateConfig(minimumThroughput: 2);
        config.CircuitBreaker.BreakDurationSeconds = 1;
        using var chain = await CreateChainAsync(config, ("main", main), ("backup", new("backup")));

        (await SendAsync(chain, streaming)).Should().Be("backup");
        var callsBeforeTheBreak = main.CallCount;
        (await SendAsync(chain, streaming)).Should().Be("backup");
        main.CallCount.Should().Be(callsBeforeTheBreak, "its breaker is open, so it must not be called");

        main.Failing = false;
        await Task.Delay(TimeSpan.FromSeconds(1.5), _timeout.Token);

        (await SendAsync(chain, streaming)).Should().Be("main");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chain_TwoModelsShareAName_OneFailing_TheOtherStillAnswers(bool streaming)
    {
        var config = ResilienceTestSupport.CreateConfig(minimumThroughput: 2);
        using var chain = await CreateChainAsync(
            config, ("shared", new("main") { Failing = true }), ("shared", new("backup")));

        for (var call = 0; call < 4; call++)
            (await SendAsync(chain, streaming)).Should().Be("backup");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chain_OneKindOfCallIsBlocked_TheOtherKindStillUsesTheModel(bool blockStreaming)
    {
        var main = new SwitchableChatClient("main") { Failing = true };
        using var chain = await CreateChainAsync(
            ResilienceTestSupport.CreateConfig(minimumThroughput: 2), ("main", main), ("backup", new("backup")));

        (await SendAsync(chain, blockStreaming)).Should().Be("backup");
        main.Failing = false;

        (await SendAsync(chain, blockStreaming)).Should().Be("backup", "its breaker is open for this kind of call");
        (await SendAsync(chain, !blockStreaming)).Should().Be("main");
    }

    public void Dispose() => _timeout.Dispose();

    /// <summary>
    /// An error that a backup must not hide: a code error, or a cancellation that no caller asked for. The last
    /// one's wording would otherwise make it look like this model's own problem.
    /// </summary>
    private static Exception UnexpectedError(int index) => index switch
    {
        0 => new NotSupportedException("code error"),
        1 => new OperationCanceledException("cancelled"),
        _ => new OperationCanceledException("access denied")
    };

    /// <summary>
    /// The ways an SDK could report being stopped: a cancellation, a cancellation combined with errors from earlier
    /// tries, or a failed sign-in caused by one. None of them looks like a timeout. The last would otherwise look like
    /// rejected credentials.
    /// </summary>
    private static Exception StoppedError(int index, OperationCanceledException stopped) => index switch
    {
        0 => stopped,
        1 => new AggregateException("Retry failed after 2 tries.", new TaskCanceledException(), stopped),
        _ => new AuthenticationFailedException(
            "sign-in failed", new AggregateException(new InvalidOperationException("first try"), stopped))
    };

    /// <summary>
    /// Creates a provider with a one-second time limit. Each time its main model is set up, it waits for the limit,
    /// and then fails with the error that <paramref name="createError"/> makes from the cancellation.
    /// </summary>
    private static ResilientChatClientProvider CreateProviderWithTimeLimit(
        Func<OperationCanceledException, Exception> createError, SwitchableChatClient backup)
    {
        var factory = new Mock<IChatClientFactory>();
        factory.Setup(f => f.GetChatClientWithoutProviderRetryAsync(
                AIAgentFrameworkClientType.OpenAI, "main", It.IsAny<CancellationToken>()))
            .Returns((AIAgentFrameworkClientType _, string _, CancellationToken token) => FailAtLimitAsync(token));
        factory.Setup(f => f.GetChatClientWithoutProviderRetryAsync(
                AIAgentFrameworkClientType.AzureOpenAI, "backup", It.IsAny<CancellationToken>()))
            .ReturnsAsync(backup);

        return CreateProvider(
            factory.Object, ResilienceTestSupport.CreateConfig(perAttemptSeconds: 1),
            (AIAgentFrameworkClientType.OpenAI, "main"), (AIAgentFrameworkClientType.AzureOpenAI, "backup"));

        async Task<IChatClient> FailAtLimitAsync(CancellationToken token)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            catch (OperationCanceledException stopped)
            {
                throw createError(stopped);
            }

            throw new NotSupportedException("the wait can only end by being cancelled");
        }
    }

    /// <summary>The first settings error among the exception and its causes, or null.</summary>
    private static AiProviderNotConfiguredException? SettingsError(Exception? exception)
    {
        while (exception is not null and not AiProviderNotConfiguredException)
            exception = exception.InnerException;

        return (AiProviderNotConfiguredException?)exception;
    }

    private Task<string> SendAsync(IChatClient chat, bool streaming) => SendAsync(chat, streaming, _timeout.Token);

    private static async Task<string> SendAsync(IChatClient chat, bool streaming, CancellationToken token)
    {
        ChatMessage[] messages = [new(ChatRole.User, "hi")];

        return streaming
            ? (await chat.GetStreamingResponseAsync(messages, cancellationToken: token)
                .ToChatResponseAsync(token)).Text
            : (await chat.GetResponseAsync(messages, cancellationToken: token)).Text;
    }

    /// <summary>Creates a chain whose main model streams <paramref name="updates"/>.</summary>
    private static Task<IChatClient> CreateChainWithStreamAsync(
        Mock<IAsyncEnumerator<ChatResponseUpdate>> updates, SwitchableChatClient backup)
    {
        var stream = new Mock<IAsyncEnumerable<ChatResponseUpdate>>();
        stream.Setup(s => s.GetAsyncEnumerator(It.IsAny<CancellationToken>())).Returns(updates.Object);
        var main = new Mock<IChatClient>();
        main.Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(stream.Object);

        return CreateProvider(
                ResilienceTestSupport.CreateConfig(),
                ("main", () => Task.FromResult(main.Object)),
                ("backup", () => Task.FromResult<IChatClient>(backup)))
            .GetResilientChatClientAsync();
    }

    private static Task<IChatClient> CreateChainAsync(
        ResilienceConfig config, params (string Name, SwitchableChatClient Client)[] members) =>
        CreateProvider(
            config,
            [.. members.Select(m => (m.Name, (Func<Task<IChatClient>>)(() => Task.FromResult<IChatClient>(m.Client))))])
        .GetResilientChatClientAsync();

    private static ResilientChatClientProvider CreateProvider(
        ResilienceConfig config, params (string Name, Func<Task<IChatClient>> Build)[] members) =>
        CreateProvider(config, NullLogger<ResilientChatClientProvider>.Instance, members);

    /// <summary>Uses the real chain, with a different client type for each member.</summary>
    private static ResilientChatClientProvider CreateProvider(
        ResilienceConfig config,
        ILogger<ResilientChatClientProvider> logger,
        params (string Name, Func<Task<IChatClient>> Build)[] members)
    {
        AIAgentFrameworkClientType[] types =
            [AIAgentFrameworkClientType.OpenAI, AIAgentFrameworkClientType.AzureOpenAI];
        var factory = new Mock<IChatClientFactory>();
        for (var i = 0; i < members.Length; i++)
        {
            var (type, member) = (types[i], members[i]);
            factory.Setup(f => f.GetChatClientWithoutProviderRetryAsync(
                    type, member.Name, It.IsAny<CancellationToken>()))
                .Returns(member.Build);
        }

        return CreateProvider(
            factory.Object, config, logger, [.. members.Select((m, i) => (types[i], m.Name))]);
    }

    private static ResilientChatClientProvider CreateProvider(
        IChatClientFactory factory,
        ResilienceConfig config,
        params (AIAgentFrameworkClientType Type, string Name)[] members) =>
        CreateProvider(factory, config, NullLogger<ResilientChatClientProvider>.Instance, members);

    private static ResilientChatClientProvider CreateProvider(
        IChatClientFactory factory,
        ResilienceConfig config,
        ILogger<ResilientChatClientProvider> logger,
        (AIAgentFrameworkClientType Type, string Name)[] members)
    {
        config.FallbackChain =
        [
            .. members.Select(m => new FallbackProviderConfig { ClientType = m.Type, DeploymentId = m.Name })
        ];

        return new ResilientChatClientProvider(
            factory,
            Mock.Of<IOptionsMonitor<ResilienceConfig>>(o => o.CurrentValue == config),
            Mock.Of<IOptionsMonitor<AppConfig>>(o => o.CurrentValue == new AppConfig()),
            new PollyProviderHealthMonitor(null),
            ResilienceTestSupport.CreateClassifier(config),
            NullLoggerFactory.Instance,
            logger);
    }

    /// <summary>Answers with its name, or fails as an unreachable provider would while it is failing.</summary>
    private sealed class SwitchableChatClient(string name) : IChatClient
    {
        public bool Failing { get; set; }

        public int CallCount { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Call();
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, name)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Call();
            yield return new ChatResponseUpdate(ChatRole.Assistant, name);
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }

        private void Call()
        {
            CallCount++;
            if (Failing)
                throw new HttpRequestException("unreachable", null, System.Net.HttpStatusCode.ServiceUnavailable);
        }
    }
}
