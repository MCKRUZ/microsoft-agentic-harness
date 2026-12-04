using Application.AI.Common.Exceptions;
using Application.AI.Common.Factories;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Agents;
using Application.AI.Common.Interfaces.Skills;
using Application.AI.Common.Interfaces.Tools;
using Application.AI.Common.Services.Skills;
using Application.AI.Common.Services.Tools;
using Domain.AI.Agents;
using Domain.AI.Skills;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using Domain.Common.Config.AI.Resilience;
using FluentAssertions;
using Infrastructure.AI.Resilience;
using Infrastructure.AI.Tests.Factories.Support;
using Infrastructure.AI.Tests.Helpers;
using Infrastructure.AI.Tests.Planner.StepExecutors;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Tests.Common;
using Xunit;

namespace Infrastructure.AI.Tests.Resilience;

/// <summary>
/// Tests a real agent whose main model has bad settings. With a fallback chain, another model must answer.
/// Without one, the error must say which setting to fix. The agent factory checks whether the main model is
/// available before either can happen, so testing the chain alone would miss it.
/// </summary>
public sealed class FallbackChainAgentTests
{
    private const string Model = "main-model";
    private const string Address = "http://127.0.0.1:1";
    private const string Secret = "s3cret";

    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic, "", false)]
    [InlineData(AIAgentFrameworkClientType.Anthropic, "", true)]
    [InlineData(AIAgentFrameworkClientType.Anthropic, "not a key", false)]
    [InlineData(AIAgentFrameworkClientType.Anthropic, "not a key", true)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, "", false)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, "", true)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, "not a key", false)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, "not a key", true)]
    public async Task AgentTurn_MainModelHasAKeyThatCannotBeUsed_TheFallbackAnswers(
        AIAgentFrameworkClientType main, string key, bool streaming)
    {
        (await RunAsync(main, key, Address, useChain: true, streaming)).Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AgentTurn_MainModelHasABlockedAddress_TheFallbackAnswers(bool streaming)
    {
        (await RunAsync(AIAgentFrameworkClientType.Anthropic, "fake-key", $"http://{Secret}@127.0.0.1:1",
            useChain: true, streaming)).Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic, "", Address, "ApiKey")]
    [InlineData(AIAgentFrameworkClientType.Anthropic, Secret + " key", Address, "ApiKey")]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, "", Address, "ApiKey")]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, Secret + " key", Address, "ApiKey")]
    [InlineData(AIAgentFrameworkClientType.Anthropic, "fake-key", "http://" + Secret + "@127.0.0.1:1", "Endpoint")]
    public async Task AgentTurn_NoFallbackChain_SaysWhichSettingToFix_WithoutShowingItsValue(
        AIAgentFrameworkClientType main, string key, string address, string setting)
    {
        var failure = await Record.ExceptionAsync(
            () => RunAsync(main, key, address, useChain: false, streaming: false));

        (failure?.ToString() ?? "").Should().NotContain(Secret);
        while (failure is not null and not AiProviderNotConfiguredException)
            failure = failure.InnerException;
        (failure?.Message ?? "").Should().Contain($"AppConfig:AI:AgentFramework:{setting}");
    }

    /// <summary>Builds and runs a real agent. With a chain, its second model is Echo, which always answers.</summary>
    private static async Task<string> RunAsync(
        AIAgentFrameworkClientType main, string key, string address, bool useChain, bool streaming)
    {
        using var clients = AnthropicLoopback.CreateFactory(main, Address, c =>
        {
            c.ApiKey = key;
            c.Endpoint = address;
        });
        using var services = new ServiceCollection().BuildServiceProvider();
        var resilience = ResilienceTestSupport.CreateConfig();
        resilience.FallbackChain =
        [
            new FallbackProviderConfig { ClientType = main, DeploymentId = Model },
            new FallbackProviderConfig { ClientType = AIAgentFrameworkClientType.Echo, DeploymentId = "echo" }
        ];
        var appConfig = new AppConfig
        {
            AI = new AIConfig
            {
                AgentFramework = new AgentFrameworkConfig
                {
                    ClientType = main, DefaultDeployment = Model, ApiKey = key, Endpoint = address
                },
                Resilience = resilience
            }
        };
        var config = Mock.Of<IOptionsMonitor<AppConfig>>(o => o.CurrentValue == appConfig);
        var chain = new ResilientChatClientProvider(
            clients, Mock.Of<IOptionsMonitor<ResilienceConfig>>(o => o.CurrentValue == resilience), config,
            new PollyProviderHealthMonitor(null), ResilienceTestSupport.CreateClassifier(resilience),
            NullLoggerFactory.Instance, NullLogger<ResilientChatClientProvider>.Instance);
        var contexts = new AgentExecutionContextFactory(
            NullLogger<AgentExecutionContextFactory>.Instance, config, services, NullLoggerFactory.Instance,
            new ToolChainBuilder(NullLogger<ToolChainBuilder>.Instance, services, Mock.Of<IToolConverter>()),
            new SkillPrerequisiteResolver(), new UnsandboxedSkillFileReader(),
            PermissiveAdmission.PermissiveSanitizer(),
            Mock.Of<IAgentMetadataRegistry>(r => r.GetAll() == new List<AgentDefinition>()),
            resilientChatClientProvider: useChain ? chain : null);
        var agents = new AgentFactory(
            NullLogger<AgentFactory>.Instance, config,
            new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())),
            NullLoggerFactory.Instance, contexts, Mock.Of<ISkillMetadataRegistry>(), clients, services,
            new InMemorySkillCompletionTracker());

        var agent = await agents.CreateAgentAsync(await contexts.MapToAgentContextAsync(
            new SkillDefinition { Id = "probe", Name = "probe", Description = "probe", Instructions = "SKILL" },
            new SkillAgentOptions()));
        var reply = "";
        if (streaming)
            await foreach (var update in agent.RunStreamingAsync("hi"))
                reply += update.Text;
        else
            reply = (await agent.RunAsync("hi")).Text;

        return reply;
    }
}
