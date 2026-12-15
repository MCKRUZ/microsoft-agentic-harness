using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Application.AI.Common.Middleware;
using Application.AI.Common.OpenTelemetry.Metrics;
using Domain.AI.Telemetry.Conventions;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Tests.AI.Fakes;
using Tests.Common;
using Xunit;

namespace Application.AI.Common.Tests.Middleware;

/// <summary>
/// One message's tool loop may spend at most the turn's token ceiling. Once the tokens the turn has spent reach it,
/// the next model call is sent without its function tools, so the model has to answer and the loop ends the way it
/// ends at the round limit: with a final answer, not an error. Without this, a turn could run all of its tool rounds
/// at full cost.
/// </summary>
/// <remarks>
/// Each test composes the pipeline the way the agent factory does: the scope outermost, the library's tool loop
/// next, the ceiling directly below it, and the guard that stops a call to a withheld tool at the bottom.
/// </remarks>
public sealed class TurnTokenCeilingMiddlewareTests
{
    private const string ToolName = "my_tool";
    private const string FinalAnswer = "final answer";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetResponseAsync_BelowTheCeiling_EveryCallKeepsItsTools(bool streaming)
    {
        // Arrange
        var inner = new ScriptedToolClient(toolCallsBeforeAnswer: 2, inputTokens: 10, outputTokens: 5);
        var client = Pipeline(inner, ceiling: 1_000, NewAgentName());

        // Act
        var text = await RunTurnAsync(client, streaming);

        // Assert
        text.Should().Be(FinalAnswer);
        inner.Calls.Should().HaveCount(3).And.OnlyContain(call => call.HadFunctionTools);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetResponseAsync_ReachesTheCeiling_NextCallHasNoFunctionToolsAndTheTurnEndsWithAnAnswer(bool streaming)
    {
        // Arrange: the model would call the tool forever; each call costs 600 tokens against a 1,000 ceiling.
        var inner = new ScriptedToolClient(toolCallsBeforeAnswer: int.MaxValue, inputTokens: 500, outputTokens: 100);
        var client = Pipeline(inner, ceiling: 1_000, NewAgentName());

        // Act
        var text = await RunTurnAsync(client, streaming);

        // Assert: 600 spent, then 1,200 spent, then the third call goes out without tools and the model answers.
        text.Should().Be(FinalAnswer);
        inner.Calls.Select(call => call.HadFunctionTools).Should().Equal(true, true, false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetResponseAsync_ModelAsksForAToolAfterItsToolsWereRemoved_TheCallIsNotRun(bool streaming)
    {
        // Arrange: a model that ignores what it was sent and asks for the tool every time. The tool loop checks calls
        // against its own tool list, so without the ceiling marking the call it would run until the round limit.
        var runs = 0;
        var inner = new ScriptedToolClient(int.MaxValue, inputTokens: 600, outputTokens: 0, ignoresMissingTools: true);
        var client = Pipeline(inner, ceiling: 1_000, NewAgentName());
        var options = new ChatOptions
        {
            Tools = [AIFunctionFactory.Create(() => { runs++; return "ok"; }, ToolName, "does a thing")]
        };

        // Act
        await RunTurnAsync(client, streaming, options);

        // Assert
        runs.Should().Be(2);
        inner.Calls.Should().HaveCount(3);
    }

    [Theory]
    [InlineData(600, 0)]
    [InlineData(0, 600)]
    public async Task GetResponseAsync_CountsBothInputAndOutputTokens(int inputTokens, int outputTokens)
    {
        // Arrange
        var inner = new ScriptedToolClient(int.MaxValue, inputTokens, outputTokens);
        var client = Pipeline(inner, ceiling: 1_000, NewAgentName());

        // Act
        await RunTurnAsync(client, streaming: false);

        // Assert
        inner.Calls.Select(call => call.HadFunctionTools).Should().Equal(true, true, false);
    }

    [Fact]
    public async Task GetResponseAsync_ReachesTheCeiling_LeavesTheCallersOptionsUntouched()
    {
        // Arrange
        var inner = new ScriptedToolClient(int.MaxValue, inputTokens: 2_000, outputTokens: 0);
        var client = Pipeline(inner, ceiling: 1_000, NewAgentName());
        var options = OptionsWithTheTool();

        // Act
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "go")], options);

        // Assert
        options.Tools.Should().ContainSingle();
        options.ToolMode.Should().Be(ChatToolMode.Auto);
    }

    [Fact]
    public async Task GetResponseAsync_ReachesTheCeiling_KeepsToolsThatAreNotFunctions()
    {
        // Arrange: a hosted tool runs on the provider's side and never adds a round to this loop.
        var inner = new ScriptedToolClient(int.MaxValue, inputTokens: 2_000, outputTokens: 0);
        var client = Pipeline(inner, ceiling: 1_000, NewAgentName());
        var options = OptionsWithTheTool();
        options.Tools!.Add(new HostedWebSearchTool());

        // Act
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "go")], options);

        // Assert
        var last = inner.Calls[^1];
        last.HadFunctionTools.Should().BeFalse();
        last.Tools.Should().ContainSingle().Which.Should().BeOfType<HostedWebSearchTool>();
        last.ToolMode.Should().Be(ChatToolMode.Auto);
    }

    [Fact]
    public async Task GetResponseAsync_ReachesTheCeilingWithOnlyFunctionTools_ClearsTheToolMode()
    {
        // Arrange
        var inner = new ScriptedToolClient(int.MaxValue, inputTokens: 2_000, outputTokens: 0);
        var client = Pipeline(inner, ceiling: 1_000, NewAgentName());

        // Act
        await RunTurnAsync(client, streaming: false);

        // Assert
        inner.Calls[^1].Tools.Should().BeNullOrEmpty();
        inner.Calls[^1].ToolMode.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetResponseAsync_ReachesTheCeiling_WarnsOnceNamingTheAgent(bool streaming)
    {
        // Arrange: one warning per message, however many calls the message makes after the ceiling binds.
        var agentName = NewAgentName();
        var logger = new CapturingLogger<TurnTokenCeilingMiddleware>();
        var inner = new ScriptedToolClient(int.MaxValue, inputTokens: 2_000, outputTokens: 0);
        var client = Pipeline(inner, ceiling: 1_000, agentName, logger);

        // Act
        await RunTurnAsync(client, streaming);

        // Assert
        logger.Entries.Should().ContainSingle(e =>
            e.Level == LogLevel.Warning && e.Message.Contains("token ceiling") && e.Message.Contains(agentName));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task GetResponseAsync_CountsAMessageOnlyWhenItReachesTheCeiling(bool reachesCeiling, long expected)
    {
        // Arrange: the counter is process-wide, so measurements are matched on an agent name no other test uses.
        var agentName = NewAgentName();
        long counted = 0;
        using var listener = ListenForCeilingReached(agentName, value => Interlocked.Add(ref counted, value));
        var inner = new ScriptedToolClient(toolCallsBeforeAnswer: 3, inputTokens: reachesCeiling ? 2_000 : 1, outputTokens: 0);
        var client = Pipeline(inner, ceiling: 1_000, agentName);

        // Act
        await RunTurnAsync(client, streaming: false);

        // Assert
        Interlocked.Read(ref counted).Should().Be(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetResponseAsync_HelperRunInsideATool_SpendsFromTheParentsTurn(bool streaming)
    {
        // Arrange: the parent's tool runs a helper agent whose one call costs 2,000 tokens. The helper's spend is
        // part of what the user's message costs, so the parent's next call must go out without tools.
        var helperInner = new ScriptedToolClient(toolCallsBeforeAnswer: 0, inputTokens: 2_000, outputTokens: 0);
        var helper = Pipeline(helperInner, ceiling: 1_000_000, NewAgentName());
        var helperTool = AIFunctionFactory.Create(
            async () => (await helper.GetResponseAsync([new ChatMessage(ChatRole.User, "help")])).Text,
            ToolName,
            "asks a helper");
        var parentInner = new ScriptedToolClient(int.MaxValue, inputTokens: 10, outputTokens: 0);
        var parent = Pipeline(parentInner, ceiling: 1_000, NewAgentName());

        // Act
        await RunTurnAsync(parent, streaming, new ChatOptions { Tools = [helperTool], ToolMode = ChatToolMode.Auto });

        // Assert
        parentInner.Calls.Select(call => call.HadFunctionTools).Should().Equal(true, false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetResponseAsync_TwoMessagesInARow_DoNotShareASpend(bool streaming)
    {
        // Arrange: the first message spends 900 of 1,000. If the second message inherited that, its first tool call
        // (200 more) would push it over and its second call would lose its tools. Both calls are made from this one
        // method, as a host's message loop makes them: a total that leaked out of the first call would still be here.
        var agentName = NewAgentName();
        var first = new ScriptedToolClient(toolCallsBeforeAnswer: 0, inputTokens: 900, outputTokens: 0);
        var second = new ScriptedToolClient(toolCallsBeforeAnswer: 1, inputTokens: 200, outputTokens: 0);
        await RunTurnAsync(Pipeline(first, ceiling: 1_000, agentName), streaming);

        // Act
        await RunTurnAsync(Pipeline(second, ceiling: 1_000, agentName), streaming);

        // Assert
        second.Calls.Should().HaveCount(2).And.OnlyContain(call => call.HadFunctionTools);
    }

    [Fact]
    public async Task GetResponseAsync_HelperAndParentBothReachTheCeiling_WarnsOncePerMessage()
    {
        // Arrange: the helper's first call spends 2,000 of the shared 1,000, so its second call binds the ceiling;
        // the parent's next call binds it again. Both share the message's total, and the message warns once.
        var logger = new CapturingLogger<TurnTokenCeilingMiddleware>();
        var helperInner = new ScriptedToolClient(toolCallsBeforeAnswer: 1, inputTokens: 2_000, outputTokens: 0);
        var helper = Pipeline(helperInner, ceiling: 1_000, NewAgentName(), logger);
        var helperTool = AIFunctionFactory.Create(
            async () => (await helper.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "help")], OptionsWithTheTool())).Text,
            ToolName,
            "asks a helper");
        var parentInner = new ScriptedToolClient(int.MaxValue, inputTokens: 10, outputTokens: 0);
        var parent = Pipeline(parentInner, ceiling: 1_000, NewAgentName(), logger);

        // Act
        await RunTurnAsync(parent, streaming: false, new ChatOptions { Tools = [helperTool], ToolMode = ChatToolMode.Auto });

        // Assert
        logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("token ceiling")).Should().Be(1);
    }

    [Fact]
    public void Ctor_CeilingNotPositive_Throws()
    {
        // Arrange
        var inner = new ScriptedToolClient(0, 0, 0);

        // Act
        var act = () => new TurnTokenCeilingMiddleware(
            inner, 0, new CapturingLogger<TurnTokenCeilingMiddleware>(), NewAgentName());

        // Assert
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static string NewAgentName() => $"ceiling-agent-{Guid.NewGuid():N}";

    private static ChatOptions OptionsWithTheTool() => new()
    {
        Tools = [AIFunctionFactory.Create(() => "ok", ToolName, "does a thing")],
        ToolMode = ChatToolMode.Auto
    };

    private static IChatClient Pipeline(
        IChatClient inner, int ceiling, string agentName, ILogger<TurnTokenCeilingMiddleware>? logger = null) =>
        inner.AsBuilder()
            .Use(client => new TurnTokenScopeMiddleware(client))
            .UseFunctionInvocation(configure: c =>
            {
                c.MaximumIterationsPerRequest = 40;
                c.FunctionInvoker = OfferedToolsGuardMiddleware.InvokeFunctionAsync;
            })
            .Use(client => new TurnTokenCeilingMiddleware(
                client, ceiling, logger ?? new CapturingLogger<TurnTokenCeilingMiddleware>(), agentName))
            .Use(client => new OfferedToolsGuardMiddleware(client))
            .Build();

    private static async Task<string> RunTurnAsync(IChatClient client, bool streaming, ChatOptions? options = null)
    {
        var messages = new[] { new ChatMessage(ChatRole.User, "go") };
        options ??= OptionsWithTheTool();
        if (!streaming)
            return (await client.GetResponseAsync(messages, options)).Text;

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(messages, options))
            updates.Add(update);
        return updates.ToChatResponse().Text;
    }

    private static MeterListener ListenForCeilingReached(string agentName, Action<long> onMeasurement)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (ReferenceEquals(instrument, TokenUsageMetrics.TurnTokenCeilingReached))
                    l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == AgentConventions.Name && Equals(tag.Value, agentName))
                    onMeasurement(value);
            }
        });
        listener.Start();
        return listener;
    }

    /// <summary>What one model call was sent.</summary>
    private sealed record Call(bool HadFunctionTools, IList<AITool>? Tools, ChatToolMode? ToolMode);

    /// <summary>
    /// A model that asks for the tool while it has one (or always, when it ignores missing tools), up to a set number
    /// of times, then answers. Every call reports the same usage.
    /// </summary>
    private sealed class ScriptedToolClient(
        int toolCallsBeforeAnswer, int inputTokens, int outputTokens, bool ignoresMissingTools = false) : IChatClient
    {
        private int _toolCallsMade;

        public List<Call> Calls { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var hadFunctionTools = options?.Tools?.Any(t => t is AIFunctionDeclaration) == true;
            lock (Calls)
                Calls.Add(new Call(hadFunctionTools, options?.Tools?.ToList(), options?.ToolMode));

            ChatMessage message;
            if ((hadFunctionTools || ignoresMissingTools) && _toolCallsMade < toolCallsBeforeAnswer)
            {
                _toolCallsMade++;
                message = new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent($"call-{_toolCallsMade}", ToolName, new Dictionary<string, object?>())]);
            }
            else
            {
                message = new ChatMessage(ChatRole.Assistant, FinalAnswer);
            }

            return Task.FromResult(new ChatResponse(message)
            {
                Usage = new UsageDetails
                {
                    // No total, as the Claude client reports usage: the parts must be added up.
                    InputTokenCount = inputTokens,
                    OutputTokenCount = outputTokens
                }
            });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            await foreach (var update in ChatResponseStreaming.ToUpdatesAsync(response, cancellationToken))
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
