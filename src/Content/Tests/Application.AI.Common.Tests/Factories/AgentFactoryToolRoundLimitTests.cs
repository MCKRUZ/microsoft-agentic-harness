using Application.AI.Common.Factories;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Skills;
using Application.AI.Common.Services.Skills;
using Application.AI.Common.Tests.Fakes;
using Domain.AI.Agents;
using Domain.AI.Caching;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Application.AI.Common.Tests.Factories;

/// <summary>
/// The number of tool-call rounds an agent may make per message comes from
/// <see cref="AgentFrameworkConfig.MaxToolRoundsPerRequest"/>. It used to be a hidden, fixed 5, so an agent
/// working through a longer task was cut off with no warning.
/// </summary>
public sealed class AgentFactoryToolRoundLimitTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(7)]
    public async Task CreateAgentAsync_AgentAlwaysCallsATool_StopsAtTheConfiguredLimit(int limit)
    {
        var invocations = 0;
        var tool = AIFunctionFactory.Create(() => { invocations++; return "ok"; }, "my_tool", "does a thing");
        var inner = new FakeChatClient().WithDefaultResponse("final answer");
        for (var i = 0; i < 50; i++)
            inner.EnqueueResponseWithToolCall("my_tool", $"call-{i}");

        var agent = await CreateFactory(inner, limit).CreateAgentAsync(new AgentExecutionContext
        {
            Name = "round-limit-agent",
            Instruction = "You are a test agent.",
            AIAgentFrameworkType = AIAgentFrameworkClientType.AzureOpenAI,
            Tools = new List<AITool> { tool }
        });

        await agent.RunAsync("keep using the tool");

        invocations.Should().Be(limit);
    }

    [Fact]
    public async Task CreateAgentAsync_HandBuiltContextWithTools_TellsTheAgentTheEnforcedLimit()
    {
        // A context built by hand, as the evaluation service builds one, still reaches this factory: the agent
        // must be told the same limit the tool loop enforces.
        var inner = new FakeChatClient().WithDefaultResponse("done");
        var agent = await CreateFactory(inner, maxToolRounds: 6).CreateAgentAsync(
            ContextWithATool("hand-built-agent", "You are a test agent.", statedLimits: null));

        await agent.RunAsync("hello");

        inner.OptionsHistory.Should().ContainSingle().Which!.Instructions
            .Should().Be("You are a test agent.\n\n" + TurnLimitInstruction.For(new TurnLimits(6, new AgentFrameworkConfig().DefaultTokenBudget)));
    }

    [Fact]
    public async Task CreateAgentAsync_ContextStatesItsLimit_SendsItsInstructionUnchanged()
    {
        // AgentExecutionContextFactory states the limit and budgets exactly that text; PerTurnBudgetContextProvider
        // treats any difference from it as a provider rewriting the instructions. So what the factory sends must be
        // the context's instruction, byte for byte, marker included.
        var stated = TurnLimitInstruction.AddTo("You are a test agent.", new TurnLimits(6, 9_000))
            + PromptCacheConventions.CacheBoundaryMarker;
        var inner = new FakeChatClient().WithDefaultResponse("done");
        var agent = await CreateFactory(inner, maxToolRounds: 9).CreateAgentAsync(
            ContextWithATool("context-factory-agent", stated, new TurnLimits(6, 9_000)));

        await agent.RunAsync("hello");

        inner.OptionsHistory.Should().ContainSingle().Which!.Instructions.Should().Be(stated);
    }

    [Fact]
    public async Task CreateAgentAsync_ContextStatesADifferentLimitThanConfigured_EnforcesTheStatedOne()
    {
        // A configuration reload between building the context and building the agent must not leave the agent held
        // to a limit other than the one its instruction states.
        var invocations = 0;
        var tool = AIFunctionFactory.Create(() => { invocations++; return "ok"; }, "my_tool", "does a thing");
        var inner = new FakeChatClient().WithDefaultResponse("final answer");
        for (var i = 0; i < 50; i++)
            inner.EnqueueResponseWithToolCall("my_tool", $"call-{i}");
        var context = ContextWithATool("reloaded-agent", TurnLimitInstruction.AddTo("Agent.", new TurnLimits(3, 9_000)), new TurnLimits(3, 9_000));
        context.Tools = new List<AITool> { tool };

        var agent = await CreateFactory(inner, maxToolRounds: 7).CreateAgentAsync(context);
        await agent.RunAsync("keep using the tool");

        invocations.Should().Be(3);
    }

    private static AgentExecutionContext ContextWithATool(string name, string instruction, TurnLimits? statedLimits) =>
        new()
        {
            Name = name,
            Instruction = instruction,
            TurnLimits = statedLimits,
            AIAgentFrameworkType = AIAgentFrameworkClientType.AzureOpenAI,
            Tools = new List<AITool> { AIFunctionFactory.Create(() => "ok", "my_tool", "does a thing") }
        };

    [Fact]
    public async Task CreateAgentAsync_ContextWithoutTools_LeavesTheInstructionUnchanged()
    {
        var inner = new FakeChatClient().WithDefaultResponse("done");
        var agent = await CreateFactory(inner, maxToolRounds: 6).CreateAgentAsync(new AgentExecutionContext
        {
            Name = "no-tool-agent",
            Instruction = "You are a test agent.",
            AIAgentFrameworkType = AIAgentFrameworkClientType.AzureOpenAI
        });

        await agent.RunAsync("hello");

        inner.OptionsHistory.Should().ContainSingle().Which!.Instructions.Should().Be("You are a test agent.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAgentAsync_TurnSpendsItsTokenBudget_NextCallGoesOutWithoutTools(bool streaming)
    {
        // The turn's token budget (DefaultTokenBudget) is enforced while the turn runs: once the calls so far have
        // spent it, the next call has no tools to ask for, so the agent answers instead of running every round.
        var invocations = 0;
        var tool = AIFunctionFactory.Create(() => { invocations++; return "ok"; }, "my_tool", "does a thing");
        var inner = new FakeChatClient().WithDefaultResponse("final answer");
        for (var i = 0; i < 50; i++)
            inner.EnqueueResponseWithToolCall("my_tool", $"call-{i}", usage: new UsageDetails { InputTokenCount = 400 });

        var agent = await CreateFactory(inner, maxToolRounds: 40, turnTokenBudget: 1_000).CreateAgentAsync(
            new AgentExecutionContext
            {
                Name = "token-budget-agent",
                Instruction = "You are a test agent.",
                AIAgentFrameworkType = AIAgentFrameworkClientType.AzureOpenAI,
                Tools = new List<AITool> { tool }
            });

        await RunAsync(agent, "keep using the tool", streaming);

        inner.OptionsHistory.Select(o => o!.Tools?.Count > 0).Take(4).Should().Equal(true, true, true, false);
        invocations.Should().Be(3, "400, 800 and 1,200 tokens: the call after the third tool round has no tools");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAgentAsync_ContextStatesADifferentTokenBudgetThanConfigured_EnforcesTheStatedOne(
        bool streaming)
    {
        var invocations = 0;
        var tool = AIFunctionFactory.Create(() => { invocations++; return "ok"; }, "my_tool", "does a thing");
        var inner = new FakeChatClient().WithDefaultResponse("final answer");
        for (var i = 0; i < 50; i++)
            inner.EnqueueResponseWithToolCall("my_tool", $"call-{i}", usage: new UsageDetails { InputTokenCount = 400 });
        var context = ContextWithATool("reloaded-budget-agent", TurnLimitInstruction.AddTo("Agent.", new TurnLimits(40, 500)), new TurnLimits(40, 500));
        context.Tools = new List<AITool> { tool };

        var agent = await CreateFactory(inner, maxToolRounds: 40, turnTokenBudget: 1_000_000).CreateAgentAsync(context);
        await RunAsync(agent, "keep using the tool", streaming);

        invocations.Should().Be(2, "400 then 800 tokens against the stated 500: the third call has no tools");
    }

    [Fact]
    public void MaxToolRoundsPerRequest_Default_IsTheLibraryDefault()
    {
        new AgentFrameworkConfig().MaxToolRoundsPerRequest
            .Should().Be(new FunctionInvokingChatClient(new FakeChatClient()).MaximumIterationsPerRequest);
    }

    /// <summary>Runs one message through the agent, streamed or not, as a host would.</summary>
    private static async Task RunAsync(Microsoft.Agents.AI.AIAgent agent, string message, bool streaming)
    {
        if (!streaming)
        {
            await agent.RunAsync(message);
            return;
        }

        await foreach (var _ in agent.RunStreamingAsync(message)) { }
    }

    private static AgentFactory CreateFactory(FakeChatClient innerClient, int maxToolRounds, int? turnTokenBudget = null)
    {
        var chatClientFactory = new Mock<IChatClientFactory>();
        chatClientFactory
            .Setup(f => f.IsAvailable(It.IsAny<AIAgentFrameworkClientType>()))
            .Returns(true);
        chatClientFactory
            .Setup(f => f.GetChatClientAsync(
                It.IsAny<AIAgentFrameworkClientType>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(innerClient);

        var appConfig = new AppConfig
        {
            AI = new AIConfig
            {
                AgentFramework = new AgentFrameworkConfig
                {
                    DefaultDeployment = "gpt-4o",
                    ClientType = AIAgentFrameworkClientType.AzureOpenAI,
                    MaxToolRoundsPerRequest = maxToolRounds,
                    DefaultTokenBudget = turnTokenBudget ?? new AgentFrameworkConfig().DefaultTokenBudget
                }
            }
        };

        return new AgentFactory(
            NullLogger<AgentFactory>.Instance,
            Mock.Of<IOptionsMonitor<AppConfig>>(m => m.CurrentValue == appConfig),
            new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())),
            NullLoggerFactory.Instance,
            // The AgentExecutionContext overload of CreateAgentAsync never touches the context factory.
            agentContextFactory: null!,
            Mock.Of<ISkillMetadataRegistry>(),
            chatClientFactory.Object,
            new ServiceCollection().BuildServiceProvider(),
            new InMemorySkillCompletionTracker());
    }
}
