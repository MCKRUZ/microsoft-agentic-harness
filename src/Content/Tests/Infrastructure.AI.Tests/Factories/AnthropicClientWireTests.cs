using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic;
using Anthropic.Models.Messages;
using Application.AI.Common.Extensions;
using Domain.AI.Resilience;
using Domain.Common.Config.AI;
using Domain.Common.Config.AI.Resilience;
using FluentAssertions;
using Infrastructure.AI.Factories;
using Infrastructure.AI.Resilience;
using Infrastructure.AI.Tests.Factories.Support;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Tests.Common;
using Xunit;

namespace Infrastructure.AI.Tests.Factories;

/// <summary>
/// Sends real requests through both Claude client types, as <see cref="ChatClientFactory"/> builds them,
/// to a loopback server, and pins what the harness depends on in the request and the reply.
/// </summary>
/// <remarks>
/// Building a client proves nothing here. A Claude SDK compiled against a different
/// Microsoft.Extensions.AI than the one loaded builds and constructs cleanly, then throws
/// <see cref="MissingMethodException"/> on the first call, before anything is sent. Only a real call
/// shows it, and the live connectivity test is skipped wherever no API key is configured.
/// </remarks>
public sealed class AnthropicClientWireTests : IDisposable
{
    private static readonly AITool WeatherTool = AIFunctionFactory.Create(
        (string city) => "sunny", "get_weather", "Gets the weather for a city.");

    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));
    private readonly List<ChatClientFactory> _factories = [];

    /// <summary>Both Claude client types, each streaming and not.</summary>
    public static TheoryData<AIAgentFrameworkClientType, bool> EveryPath => new()
    {
        { AIAgentFrameworkClientType.Anthropic, false },
        { AIAgentFrameworkClientType.Anthropic, true },
        { AIAgentFrameworkClientType.AnthropicDirect, false },
        { AIAgentFrameworkClientType.AnthropicDirect, true },
    };

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task Call_WithoutTools_IsSentOnceAndReturnsTheReply(
        AIAgentFrameworkClientType clientType, bool streaming)
    {
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));
        var chat = await CreateAsync(clientType, server);

        var response = await SendAsync(chat, streaming, [new ChatMessage(ChatRole.User, "hi")]);

        response.Text.Should().Be("hello back");
        AssertSentOnce(server, clientType, streaming).Body["tools"].Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task Call_WithATool_IsSentOnceAndReturnsTheReply(
        AIAgentFrameworkClientType clientType, bool streaming)
    {
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));
        var chat = await CreateAsync(clientType, server);

        var response = await SendAsync(
            chat, streaming, [new ChatMessage(ChatRole.User, "hi")], new ChatOptions { Tools = [WeatherTool] });

        response.Text.Should().Be("hello back");
        var tool = AssertSentOnce(server, clientType, streaming).Body["tools"]!.AsArray()
            .Should().ContainSingle().Subject!;
        tool["name"]!.GetValue<string>().Should().Be("get_weather");
        tool["input_schema"]!["properties"]!["city"].Should().NotBeNull();
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task ToolCall_AndItsResult_KeepTheSameIdInTheNextRequest(
        AIAgentFrameworkClientType clientType, bool streaming)
    {
        using var server = new AnthropicStubServer(
            AnthropicStubReply.ToolUse("toolu_1", "get_weather", """{"city":"Oslo"}"""),
            AnthropicStubReply.Text("done"));
        var chat = await CreateAsync(clientType, server);
        var options = new ChatOptions { Tools = [WeatherTool] };
        List<ChatMessage> history = [new(ChatRole.User, "weather?")];

        var first = await SendAsync(chat, streaming, history, options);
        var call = first.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()
            .Should().ContainSingle().Subject;
        call.Name.Should().Be("get_weather");
        call.Arguments!["city"]!.ToString().Should().Be("Oslo");

        history.AddRange(first.Messages);
        history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "sunny")]));
        await SendAsync(chat, streaming, history, options);

        server.Requests.Should().HaveCount(2);
        var replayed = Blocks(server.Requests[1]);
        replayed.Single(b => TypeOf(b) == "tool_use")["id"]!.GetValue<string>().Should().Be("toolu_1");
        replayed.Single(b => TypeOf(b) == "tool_result")["tool_use_id"]!.GetValue<string>()
            .Should().Be("toolu_1");
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task Thinking_AndItsSignature_AreReplayedUnchanged(
        AIAgentFrameworkClientType clientType, bool streaming)
    {
        // The API rejects or drops a thinking block whose text or signature changed.
        using var server = new AnthropicStubServer(
            AnthropicStubReply.ThinkingThenText("step one", "sig-abc", "answer"),
            AnthropicStubReply.Text("done"));
        var chat = await CreateAsync(clientType, server);
        List<ChatMessage> history = [new(ChatRole.User, "question")];

        history.AddRange((await SendAsync(chat, streaming, history)).Messages);
        history.Add(new ChatMessage(ChatRole.User, "follow up"));
        await SendAsync(chat, streaming, history);

        server.Requests.Should().HaveCount(2);
        var thinking = Blocks(server.Requests[1]).Single(b => TypeOf(b) == "thinking");
        thinking["thinking"]!.GetValue<string>().Should().Be("step one");
        thinking["signature"]!.GetValue<string>().Should().Be("sig-abc");
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task ThinkingWithHiddenText_IsReplayedAsThinking_NotAsRedacted(
        AIAgentFrameworkClientType clientType, bool streaming)
    {
        // Current models hide thinking text by default: the block arrives with a signature and no text.
        // It is not a redacted block, and its signature is not redacted data.
        using var server = new AnthropicStubServer(
            AnthropicStubReply.ThinkingThenText("", "sig-abc", "answer"),
            AnthropicStubReply.Text("done"));
        var chat = await CreateAsync(clientType, server);
        List<ChatMessage> history = [new(ChatRole.User, "question")];

        history.AddRange((await SendAsync(chat, streaming, history)).Messages);
        history.Add(new ChatMessage(ChatRole.User, "follow up"));
        await SendAsync(chat, streaming, history);

        server.Requests.Should().HaveCount(2);
        var replayed = Blocks(server.Requests[1]);
        replayed.Select(TypeOf).Should().NotContain("redacted_thinking");
        var thinking = replayed.Single(b => TypeOf(b) == "thinking");
        thinking["thinking"]!.GetValue<string>().Should().BeEmpty();
        thinking["signature"]!.GetValue<string>().Should().Be("sig-abc");
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task ThinkingWithHiddenText_AfterHistoryIsSavedAndReloaded_IsStillReplayedAsThinking(
        AIAgentFrameworkClientType clientType, bool streaming)
    {
        // Saving history drops the SDK's own objects, so only what is in the message itself survives.
        using var server = new AnthropicStubServer(
            AnthropicStubReply.ThinkingThenText("", "sig-abc", "answer"),
            AnthropicStubReply.Text("done"));
        var chat = await CreateAsync(clientType, server);
        List<ChatMessage> history = [new(ChatRole.User, "question")];

        history.AddRange((await SendAsync(chat, streaming, history)).Messages);
        history.Add(new ChatMessage(ChatRole.User, "follow up"));
        var saved = JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions);
        var reloaded = JsonSerializer.Deserialize<List<ChatMessage>>(saved, AIJsonUtilities.DefaultOptions)!;
        await SendAsync(chat, streaming, reloaded);

        var thinking = Blocks(server.Requests[1]).Single(b => TypeOf(b) == "thinking");
        thinking["signature"]!.GetValue<string>().Should().Be("sig-abc");
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task MaxTokens_WhenUnset_IsLargeEnoughForAnAgentTurn(
        AIAgentFrameworkClientType clientType, bool streaming)
    {
        // Claude requires max_tokens, so the client supplies the configured default when the agent does not.
        // Thinking counts toward it, so a small default cuts answers short with no error.
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));
        var chat = await CreateAsync(clientType, server);

        await SendAsync(chat, streaming, [new ChatMessage(ChatRole.User, "hi")]);

        var body = server.Requests.Should().ContainSingle().Subject.Body;
        ((int?)body["max_tokens"]).Should().Be(new AgentFrameworkConfig().ClaudeMaxOutputTokens)
            .And.BeGreaterThanOrEqualTo(16_000);
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task FinishReason_ReplyStoppedAtMaxTokens_IsLength(
        AIAgentFrameworkClientType clientType, bool streaming)
    {
        // ObservabilityMiddleware warns about a cut-off reply only when it sees ChatFinishReason.Length, so Claude's
        // max_tokens stop must arrive as that on every path, or a cut-off Claude reply would pass unnoticed.
        using var server = new AnthropicStubServer(AnthropicStubReply.TextCutOff("half an ans"));
        var chat = await CreateAsync(clientType, server);

        var response = await SendAsync(chat, streaming, [new ChatMessage(ChatRole.User, "hi")]);

        response.FinishReason.Should().Be(ChatFinishReason.Length);
    }

    /// <summary>
    /// Each client type without streaming, and streaming with each documented <c>message_delta</c> usage.
    /// </summary>
    public static TheoryData<AIAgentFrameworkClientType, bool, bool> UsageCases => new()
    {
        { AIAgentFrameworkClientType.Anthropic, false, false },
        { AIAgentFrameworkClientType.Anthropic, true, false },
        { AIAgentFrameworkClientType.Anthropic, true, true },
        { AIAgentFrameworkClientType.AnthropicDirect, false, false },
        { AIAgentFrameworkClientType.AnthropicDirect, true, false },
        { AIAgentFrameworkClientType.AnthropicDirect, true, true },
    };

    [Theory]
    [MemberData(nameof(UsageCases))]
    public async Task Usage_InputExcludesCachedTokens_AndNothingIsCountedTwice(
        AIAgentFrameworkClientType clientType, bool streaming, bool outputOnlyDeltaUsage)
    {
        // LlmCostCalculator bills input, cache reads and cache writes as three separate amounts, so an
        // input count that also included the cached tokens would charge for them twice.
        var reply = AnthropicStubReply.Text("hello back");
        using var server = new AnthropicStubServer(
            outputOnlyDeltaUsage ? reply.WithOutputOnlyDeltaUsage() : reply);
        var chat = await CreateAsync(clientType, server);

        var response = await SendAsync(chat, streaming, [new ChatMessage(ChatRole.User, "hi")]);

        var usage = response.Usage.Should().NotBeNull().And.Subject.As<UsageDetails>();
        (usage.InputTokenCount, usage.OutputTokenCount, usage.GetCacheReadTokens(), usage.GetCacheCreationTokens())
            .Should().Be((
                (long?)AnthropicStubReply.InputTokens,
                (long?)AnthropicStubReply.OutputTokens,
                (long)AnthropicStubReply.CacheReadTokens,
                (long)AnthropicStubReply.CacheCreationTokens));
        // TotalTokens() falls back to input + output when the total is absent, and a cached count beside an
        // input count that excludes it would read as more cached tokens than input tokens.
        (usage.TotalTokenCount, usage.CachedInputTokenCount).Should().Be(((long?)null, (long?)null));
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task SystemText_ThatIsBlank_IsNotSent(AIAgentFrameworkClientType clientType, bool streaming)
    {
        // Otherwise it would be a block of its own, and as the last one it could carry the cache mark.
        using var server = new AnthropicStubServer(
            AnthropicStubReply.Text("one"), AnthropicStubReply.Text("two"));
        var chat = await CreateAsync(clientType, server, c => c.EnablePromptCaching = true);
        ChatMessage blank = new(ChatRole.System, [new TextContent(""), new TextContent(" \n")]);
        ChatMessage user = new(ChatRole.User, "hi");

        await SendAsync(chat, streaming, [new(ChatRole.System, "Be kind."), blank, user]);
        await SendAsync(chat, streaming, [blank, user], new ChatOptions { Instructions = " " });

        server.Requests.Select(r => r.Body["system"]?.ToJsonString() ?? "none").Should().SatisfyRespectively(
            first => JsonNode.Parse(first)!.AsArray().Should().ContainSingle()
                .Which!["text"]!.GetValue<string>().Should().Be("Be kind."),
            second => second.Should().Be("none"));
        server.Requests.SelectMany(r => r.Body["messages"]!.AsArray())
            .Select(m => m!["role"]!.GetValue<string>()).Should().Equal("user", "user");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task PromptCaching_Direct_TagsSystemAndToolsOnlyWhenEnabled(bool enabled, bool streaming)
    {
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));
        var chat = await CreateAsync(
            AIAgentFrameworkClientType.AnthropicDirect, server, c => c.EnablePromptCaching = enabled);

        await SendAsync(chat, streaming, [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Instructions = "Be brief.", Tools = [WeatherTool] });

        var body = server.Requests.Should().ContainSingle().Subject.Body;
        var tagged = (
            System: body["system"] is JsonArray system && system[^1]!["cache_control"] is not null,
            Tools: body["tools"]!.AsArray()[^1]!["cache_control"] is not null);
        tagged.Should().Be((enabled, enabled));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PromptCaching_Direct_LeavesTheCallersMessagesAndToolsUntouched(bool streaming)
    {
        // Agents reuse the same tools and messages for every turn and, with other agents, across providers.
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));
        var chat = await CreateAsync(
            AIAgentFrameworkClientType.AnthropicDirect, server, c => c.EnablePromptCaching = true);
        var systemText = new TextContent("Be kind.");
        List<ChatMessage> messages = [new(ChatRole.System, [systemText]), new(ChatRole.User, "hi")];
        var options = new ChatOptions { Tools = [WeatherTool] };

        await SendAsync(chat, streaming, messages, options);

        server.Requests.Should().ContainSingle()
            .Which.Body["system"]!.AsArray()[^1]!["cache_control"].Should().NotBeNull();
        systemText.AdditionalProperties.Should().BeNullOrEmpty();
        messages[0].Contents.Should().ContainSingle().Which.Should().BeSameAs(systemText);
        options.Tools.Should().ContainSingle().Which.Should().BeSameAs(WeatherTool);
        WeatherTool.AdditionalProperties.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PromptCaching_Direct_FollowsAConfigChange_OnAnExistingClient(bool streaming)
    {
        // Direct clients are cached, so a setting read only when the client is built would take up to an
        // hour or more to change.
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));
        AgentFrameworkConfig config = null!;
        var chat = await CreateAsync(AIAgentFrameworkClientType.AnthropicDirect, server, c => config = c);
        var options = new ChatOptions { Instructions = "Be brief." };

        foreach (var enabled in new[] { true, false })
        {
            config.EnablePromptCaching = enabled;
            await SendAsync(chat, streaming, [new ChatMessage(ChatRole.User, "hi")], options);
        }

        server.Requests.Select(r => r.Body["system"]!.AsArray()[^1]!["cache_control"] is not null)
            .Should().Equal(true, false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PromptCaching_Direct_LeavesARequestTheCallerBuiltItselfAlone(bool streaming)
    {
        // Claude allows four marks per request. A caller building its own may already have used them all.
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));
        var chat = await CreateAsync(
            AIAgentFrameworkClientType.AnthropicDirect, server, c => c.EnablePromptCaching = true);

        await SendAsync(chat, streaming, [new ChatMessage(ChatRole.User, "hi")], new ChatOptions
        {
            Instructions = "Be brief.",
            Tools = [WeatherTool],
            RawRepresentationFactory = _ => new MessageCreateParams
            {
                Model = AnthropicLoopback.Model, MaxTokens = 100, Messages = []
            }
        });

        var body = server.Requests.Should().ContainSingle().Subject.Body;
        ((int?)body["max_tokens"]).Should().Be(100);
        body.ToJsonString().Should().NotContain("cache_control");
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task SystemMessages_WhereverTheyAre_GoInTheSystemPrompt_AfterTheInstructions(
        AIAgentFrameworkClientType clientType, bool streaming)
    {
        // A structured-output retry adds a system message at the end. Left in place, the API rejects the
        // request unless the model accepts a system message there.
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));
        var chat = await CreateAsync(clientType, server);
        List<ChatMessage> messages =
        [
            new(ChatRole.System, "first"),
            new(ChatRole.User, "hi"),
            new(ChatRole.System, "second")
        ];
        var options = new ChatOptions { Instructions = "instructions" };

        await SendAsync(chat, streaming, messages, options);

        var body = server.Requests.Should().ContainSingle().Subject.Body;
        body["system"]!.AsArray().Select(b => b!["text"]!.GetValue<string>())
            .Should().Equal("instructions", "first", "second");
        body["messages"]!.AsArray().Select(m => m!["role"]!.GetValue<string>()).Should().Equal("user");
        messages.Select(m => m.Text).Should().Equal("first", "hi", "second");
        options.Instructions.Should().Be("instructions");
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task SamplingSettings_AreLeftOut_AndEachIsWarnedAboutOnce(
        AIAgentFrameworkClientType clientType, bool streaming)
    {
        // The API rejects any request that sets one. The SDK also drops them, but without saying so, and an
        // evaluation that asked for temperature 0 must not look repeatable when it is not.
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));
        var logger = new CapturingLogger<ChatClientFactory>();
        var factory = CreateFactory(clientType, server, logger: logger);
        var options = new ChatOptions { Temperature = 0f, TopP = 0.5f, TopK = 5 };

        foreach (var model in new[] { "model-a", "model-b" })
        {
            var chat = await factory.GetChatClientAsync(clientType, model, _timeout.Token);
            await SendAsync(chat, streaming, [new ChatMessage(ChatRole.User, "hi")], options);
        }

        server.Requests.Should().HaveCount(2);
        server.Requests.SelectMany(r => r.Body.Select(p => p.Key))
            .Should().NotContain(["temperature", "top_p", "top_k"]);
        (options.Temperature, options.TopP, options.TopK).Should().Be((0f, 0.5f, 5));
        var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToList();
        warnings.Should().HaveCount(3);
        foreach (var setting in new[] { "Temperature", "TopP", "TopK" })
            warnings.Should().ContainSingle(m => m.Contains(setting));
    }

    [Theory]
    [MemberData(nameof(EveryPath))]
    public async Task Model_ChosenByTheCaller_IsSent_WithoutChangingTheCallersOptions(
        AIAgentFrameworkClientType clientType, bool streaming)
    {
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));
        var chat = await CreateAsync(clientType, server);
        var unset = new ChatOptions();

        await SendAsync(chat, streaming, [new ChatMessage(ChatRole.User, "hi")], unset);
        await SendAsync(chat, streaming, [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { ModelId = "caller-model" });

        server.Requests.Select(r => r.Body["model"]!.GetValue<string>())
            .Should().Equal(AnthropicLoopback.Model, "caller-model");
        unset.ModelId.Should().BeNull();
    }

    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect)]
    public async Task Timeout_IsFixed_NotWorkedOutFromTheOutputLimit(AIAgentFrameworkClientType clientType)
    {
        // Left to itself, the SDK gives a small non-streaming request as little as 30 seconds, however long
        // the model thinks, and refuses a large one for this model unless it is streamed.
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));
        var chat = await CreateAsync(clientType, server);

        var response = await SendAsync(chat, streaming: false, [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { ModelId = "claude-opus-4-0", MaxOutputTokens = 32_000 });

        response.Text.Should().Be("hello back");
        ((int?)server.Requests.Single().Body["max_tokens"]).Should().Be(32_000);
        chat.GetService<IAnthropicClient>()!.Timeout.Should().Be(TimeSpan.FromMinutes(10));
    }

    [Fact]
    public async Task Foundry_EndpointWithATrailingSlash_ReachesTheSamePath()
    {
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));
        var factory = CreateFactory(AIAgentFrameworkClientType.Anthropic, server, c => c.Endpoint += "/");
        var chat = await factory.GetChatClientAsync(
            AIAgentFrameworkClientType.Anthropic, AnthropicLoopback.Model, _timeout.Token);

        await SendAsync(chat, streaming: false, [new ChatMessage(ChatRole.User, "hi")]);

        server.Requests.Should().ContainSingle().Which.Path.Should().Be("/anthropic/v1/messages");
    }

    /// <summary>Each Claude client type, asking first for the retrying client and first for the other.</summary>
    public static TheoryData<AIAgentFrameworkClientType, bool> RetryOrders => EveryPath;

    [Theory]
    [MemberData(nameof(RetryOrders))]
    public async Task ProviderRetry_FollowsWhatEachCallerAskedFor_WhicheverIsBuiltFirst(
        AIAgentFrameworkClientType clientType, bool withoutRetryFirst)
    {
        // Direct clients are cached. Sharing one entry would let whichever was built first decide for both,
        // and inside the fallback chain two layers would retry.
        using var server = new AnthropicStubServer(
            AnthropicStubReply.Error(529, "overloaded_error", "stub failure"));
        var factory = CreateFactory(clientType, server);

        async Task<int> CountRequestsAsync(bool withoutRetry)
        {
            var before = server.Requests.Count;
            var chat = withoutRetry
                ? await factory.GetChatClientWithoutProviderRetryAsync(
                    clientType, AnthropicLoopback.Model, _timeout.Token)
                : await factory.GetChatClientAsync(clientType, AnthropicLoopback.Model, _timeout.Token);
            await Record.ExceptionAsync(
                () => SendAsync(chat, streaming: false, [new ChatMessage(ChatRole.User, "hi")]));
            return server.Requests.Count - before;
        }

        var first = await CountRequestsAsync(withoutRetryFirst);
        var second = await CountRequestsAsync(!withoutRetryFirst);

        (first, second).Should().Be(withoutRetryFirst ? (1, 3) : (3, 1));
    }

    public static TheoryData<AIAgentFrameworkClientType, bool, int, string, ProviderFailureKind> FailureCases
    {
        get
        {
            var cases = new TheoryData<AIAgentFrameworkClientType, bool, int, string, ProviderFailureKind>();
            AIAgentFrameworkClientType[] clientTypes =
                [AIAgentFrameworkClientType.Anthropic, AIAgentFrameworkClientType.AnthropicDirect];
            foreach (var clientType in clientTypes)
            {
                foreach (var streaming in new[] { false, true })
                {
                    cases.Add(clientType, streaming, 429, "rate_limit_error", ProviderFailureKind.Transient);
                    cases.Add(clientType, streaming, 529, "overloaded_error", ProviderFailureKind.Transient);
                    cases.Add(clientType, streaming, 401, "authentication_error", ProviderFailureKind.FatalForChain);
                }
            }

            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(FailureCases))]
    public async Task ProviderFailure_WithoutProviderRetry_IsSentOnceAndClassified(
        AIAgentFrameworkClientType clientType,
        bool streaming,
        int status,
        string errorType,
        ProviderFailureKind expected)
    {
        // Inside the fallback chain the resilience pipeline is the only layer that may retry, and it
        // decides from this classification.
        using var server = new AnthropicStubServer(AnthropicStubReply.Error(status, errorType, "stub failure"));
        var chat = await CreateAsync(clientType, server, disableProviderRetry: true);

        var failure = await Record.ExceptionAsync(
            () => SendAsync(chat, streaming, [new ChatMessage(ChatRole.User, "hi")]));

        failure.Should().NotBeNull();
        server.Requests.Should().ContainSingle();
        Classify(failure!).Kind.Should().Be(expected);
    }

    [Theory]
    [InlineData("overloaded_error", ProviderFailureKind.Transient)]
    [InlineData("rate_limit_error", ProviderFailureKind.Transient)]
    [InlineData("api_error", ProviderFailureKind.Transient)]
    [InlineData("timeout_error", ProviderFailureKind.Transient)]
    [InlineData("authentication_error", ProviderFailureKind.FatalForChain)]
    [InlineData("billing_error", ProviderFailureKind.FatalForChain)]
    [InlineData("invalid_request_error", ProviderFailureKind.FatalForProvider)]
    [InlineData("an_error_type_added_later", ProviderFailureKind.Unknown)]
    public async Task StreamThatFailsPartWay_IsClassifiedByItsErrorType(
        string errorType, ProviderFailureKind expected)
    {
        // The stream began with a 200, so the error event's type is the only evidence of what went wrong.
        using var server = new AnthropicStubServer(AnthropicStubReply.TextThenStreamError("partial", errorType));
        var chat = await CreateAsync(
            AIAgentFrameworkClientType.AnthropicDirect, server, disableProviderRetry: true);
        var received = "";

        var failure = await Record.ExceptionAsync(async () =>
        {
            await foreach (var update in chat.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "hi")], null, _timeout.Token))
            {
                received += update.Text;
            }
        });

        received.Should().Be("partial");
        Classify(failure!).Kind.Should().Be(expected);
    }

    [Fact]
    public async Task ExhaustedCredit_ReportedAsABadRequest_StopsTheChain()
    {
        using var server = new AnthropicStubServer(AnthropicStubReply.Error(
            400, "invalid_request_error", "Your credit balance is too low to access the API."));
        var chat = await CreateAsync(
            AIAgentFrameworkClientType.AnthropicDirect, server, disableProviderRetry: true);

        var failure = await Record.ExceptionAsync(
            () => SendAsync(chat, streaming: false, [new ChatMessage(ChatRole.User, "hi")]));

        Classify(failure!).Should().Be(
            ProviderFailureClassification.FatalForChain(ProviderFatalReason.BillingExhausted));
    }

    public void Dispose()
    {
        _factories.ForEach(f => f.Dispose());
        _timeout.Dispose();
    }

    private ChatClientFactory CreateFactory(
        AIAgentFrameworkClientType clientType,
        AnthropicStubServer server,
        Action<AgentFrameworkConfig>? configure = null,
        ILogger<ChatClientFactory>? logger = null)
    {
        var factory = AnthropicLoopback.CreateFactory(clientType, server, configure, logger);
        _factories.Add(factory);
        return factory;
    }

    private async Task<IChatClient> CreateAsync(
        AIAgentFrameworkClientType clientType,
        AnthropicStubServer server,
        Action<AgentFrameworkConfig>? configure = null,
        bool disableProviderRetry = false)
    {
        var factory = CreateFactory(clientType, server, configure);
        return disableProviderRetry
            ? await factory.GetChatClientWithoutProviderRetryAsync(
                clientType, AnthropicLoopback.Model, _timeout.Token)
            : await factory.GetChatClientAsync(clientType, AnthropicLoopback.Model, _timeout.Token);
    }

    private static ProviderFailureClassification Classify(Exception failure) =>
        new DefaultProviderErrorClassifier(
            Mock.Of<IOptionsMonitor<ResilienceConfig>>(o => o.CurrentValue == new ResilienceConfig()))
            .Classify(failure, CancellationToken.None);

    private async Task<ChatResponse> SendAsync(
        IChatClient chat, bool streaming, IEnumerable<ChatMessage> messages, ChatOptions? options = null) =>
        streaming
            ? await chat.GetStreamingResponseAsync(messages, options, _timeout.Token)
                .ToChatResponseAsync(_timeout.Token)
            : await chat.GetResponseAsync(messages, options, _timeout.Token);

    private static StubRequest AssertSentOnce(
        AnthropicStubServer server, AIAgentFrameworkClientType clientType, bool streaming)
    {
        var request = server.Requests.Should().ContainSingle().Subject;
        request.Path.Should().Be(
            clientType == AIAgentFrameworkClientType.Anthropic ? "/anthropic/v1/messages" : "/v1/messages");
        AnthropicLoopback.AssertOnlyConfiguredKeySent(request, clientType);
        request.Version.Should().Be("2026-10-21");
        request.Body["model"]!.GetValue<string>().Should().Be(AnthropicLoopback.Model);
        (request.Body["stream"]?.GetValue<bool>() ?? false).Should().Be(streaming);
        return request;
    }

    /// <summary>Every content block in the request's messages, skipping plain-string content.</summary>
    private static IReadOnlyList<JsonNode> Blocks(StubRequest request) =>
    [
        .. request.Body["messages"]!.AsArray()
            .Where(m => m!["content"]?.GetValueKind() == JsonValueKind.Array)
            .SelectMany(m => m!["content"]!.AsArray())
            .Select(b => b!)
    ];

    private static string TypeOf(JsonNode block) => block["type"]!.GetValue<string>();
}
