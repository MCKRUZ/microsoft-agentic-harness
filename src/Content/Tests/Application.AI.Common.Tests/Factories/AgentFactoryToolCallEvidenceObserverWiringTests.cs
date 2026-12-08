using System.Runtime.CompilerServices;
using Application.AI.Common.Evaluation.Models;
using Application.AI.Common.Factories;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Skills;
using Application.AI.Common.Middleware;
using Application.AI.Common.Services;
using Application.AI.Common.Services.Skills;
using Application.AI.Common.Tests.Fakes;
using Domain.AI.Agents;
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
using Tests.Common;
using Xunit;

namespace Application.AI.Common.Tests.Factories;

/// <summary>
/// The calls of a scored turn that fails partway can be reported only if every agent the factory builds carries a
/// <see cref="ToolCallEvidenceObserver"/> that the turn can find. Removing it from the factory's pipeline must fail
/// these tests: without it a failed turn gives no copy at all.
/// </summary>
public sealed class AgentFactoryToolCallEvidenceObserverWiringTests
{
    [Fact]
    public async Task CreateAgentAsync_AnyAgent_CarriesTheObserver()
    {
        var agent = await CreateFactory(new FakeChatClient().WithDefaultResponse("ok")).CreateAgentAsync(AgentContext());

        agent.GetService<ToolCallEvidenceObserver>().Should().NotBeNull();
    }

    [Fact]
    public async Task CreateAgentAsync_WatchedTurnThatDoesNotComplete_ReportsWhatTheAgentsModelCallsCarried()
    {
        var agent = await CreateFactory(new FakeChatClient().WithDefaultResponse("ok")).CreateAgentAsync(AgentContext());
        var failedTurn = new StrongBox<FailedTurnToolCallEvidence?>();

        // A turn that runs its agent but never records, as a turn does when a later step fails.
        var (_, completed) = await ToolCallEvidenceCapture.RunAsync(
            async () =>
            {
                var capture = ToolCallEvidenceCapture.ClaimCurrent();
                IReadOnlyList<ChatMessage> input = [new(ChatRole.User, "please answer this")];
                using (ToolCallEvidenceCapture.Watch(capture, agent, input))
                    await agent.RunAsync(input);
                return 0;
            },
            failedTurn);

        completed.Should().BeNull();
        failedTurn.Value.Should().NotBeNull("the factory's observer reported the model calls to the watching turn");
        failedTurn.Value!.GetCalls().Should().BeEmpty();
        failedTurn.Value.HasEveryCallBeforeTheFailure.Should().BeTrue();
    }

    private static AgentExecutionContext AgentContext() => new()
    {
        Name = "evidence-observer-agent",
        Instruction = "You are a test agent.",
        AIAgentFrameworkType = AIAgentFrameworkClientType.AzureOpenAI
    };

    private static AgentFactory CreateFactory(FakeChatClient innerClient)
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
                    ClientType = AIAgentFrameworkClientType.AzureOpenAI
                }
            }
        };
        var monitor = Mock.Of<IOptionsMonitor<AppConfig>>(m => m.CurrentValue == appConfig);

        var contextFactory = new Mock<AgentExecutionContextFactory>(
            NullLogger<AgentExecutionContextFactory>.Instance,
            monitor,
            new ServiceCollection().BuildServiceProvider(),
            NullLoggerFactory.Instance,
            null!, null!, new UnsandboxedSkillFileReader(), null!,
            Mock.Of<IAgentMetadataRegistry>(r => r.GetAll() == new List<AgentDefinition>()),
            null!, null!, null!, null!);

        return new AgentFactory(
            NullLogger<AgentFactory>.Instance,
            monitor,
            new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())),
            NullLoggerFactory.Instance,
            contextFactory.Object,
            Mock.Of<ISkillMetadataRegistry>(),
            chatClientFactory.Object,
            new ServiceCollection().BuildServiceProvider(),
            new InMemorySkillCompletionTracker());
    }
}
