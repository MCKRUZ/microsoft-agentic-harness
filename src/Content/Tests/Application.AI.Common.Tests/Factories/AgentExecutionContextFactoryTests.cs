using Application.AI.Common.Factories;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Context;
using Application.AI.Common.Interfaces.Telemetry;
using Application.AI.Common.Interfaces.Tools;
using Application.AI.Common.Interfaces.Traces;
using Application.AI.Common.Models;
using Application.AI.Common.Services.Skills;
using Application.AI.Common.Services.Tools;
using Domain.AI.Agents;
using Domain.AI.Skills;
using Domain.AI.Tools;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using Domain.Common.MetaHarness;
using FluentAssertions;
using Infrastructure.AI.Telemetry.Redaction;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Tests.Common;
using Xunit;

namespace Application.AI.Common.Tests.Factories;

/// <summary>
/// Tests for <see cref="AgentExecutionContextFactory"/> covering framework type resolution,
/// deployment name resolution, instruction building, tool provisioning, agent naming,
/// additional properties, middleware types, trace scope wiring, and budget tracking.
/// </summary>
public class AgentExecutionContextFactoryTests
{
    private static readonly IContentRedactionFilter RedactionFilter = TestRedactionFilter.Instance;

    private static AgentExecutionContextFactory CreateFactory(
        AIAgentFrameworkClientType configuredClientType = AIAgentFrameworkClientType.AzureOpenAI,
        string deployment = "default-model",
        IExecutionTraceStore? traceStore = null,
        IContextBudgetTracker? budgetTracker = null,
        IMcpToolProvider? mcpToolProvider = null,
        IToolConverter? toolConverter = null,
        IServiceProvider? serviceProvider = null,
        bool executionTracingEnabled = true,
        int maxToolRounds = 40)
    {
        var appConfig = new AppConfig
        {
            // Defaults to true here, unlike production, so the trace-scope tests below keep
            // exercising scope wiring rather than silently becoming assertions about the gate.
            // The gate itself has its own test, which passes false explicitly.
            MetaHarness = new Domain.Common.Config.MetaHarness.MetaHarnessConfig
            {
                ExecutionTracingEnabled = executionTracingEnabled
            },
            AI = new AIConfig
            {
                AgentFramework = new AgentFrameworkConfig
                {
                    ClientType = configuredClientType,
                    DefaultDeployment = deployment,
                    ApiKey = "test-key",
                    Endpoint = "https://test.example.com",
                    MaxToolRoundsPerRequest = maxToolRounds
                }
            }
        };
        var monitor = Mock.Of<IOptionsMonitor<AppConfig>>(m => m.CurrentValue == appConfig);
        var services = serviceProvider
            ?? new ServiceCollection().AddSingleton(RedactionFilter).BuildServiceProvider();

        var toolChainBuilder = new ToolChainBuilder(
            NullLogger<ToolChainBuilder>.Instance,
            services,
            toolConverter,
            mcpToolProvider);

        return new AgentExecutionContextFactory(
            NullLogger<AgentExecutionContextFactory>.Instance,
            monitor,
            services,
            NullLoggerFactory.Instance,
            toolChainBuilder,
            new SkillPrerequisiteResolver(),
            new UnsandboxedSkillFileReader(),
            Application.AI.Common.Tests.Governance.AdmissionHarness.PermissiveSanitizer(),
            Mock.Of<IAgentMetadataRegistry>(r => r.GetAll() == new List<AgentDefinition>()),
            budgetTracker: budgetTracker,
            traceStore: traceStore);
    }

    private static SkillDefinition SimpleSkill(string id = "test-skill", string? name = null) => new()
    {
        Id = id,
        Name = name ?? id,
        Instructions = "You are a test agent."
    };

    // --- Delegation tool provisioning ---

    [Fact]
    public void CreateFromDelegation_ProvisionsProfileToolAllowlistFromKeyedDi()
    {
        // A delegated subagent must actually receive its declared tools so it can do tool-using work,
        // not just generate text. The profile's ToolAllowlist names resolve from keyed DI.
        var toolMock = new Mock<ITool>();
        toolMock.Setup(t => t.Name).Returns("file_system");
        var converted = AIFunctionFactory.Create(() => "ok", "file_system");
        var converter = new Mock<IToolConverter>();
        converter.Setup(c => c.Convert(toolMock.Object, null)).Returns(converted);

        var services = new ServiceCollection();
        services.AddKeyedSingleton<ITool>("file_system", toolMock.Object);
        var factory = CreateFactory(toolConverter: converter.Object, serviceProvider: services.BuildServiceProvider());

        var definition = new SubagentDefinition
        {
            AgentType = SubagentType.Explore,
            ToolAllowlist = ["file_system"]
        };

        var context = factory.CreateFromDelegation(
            definition, toolOverrides: null, delegationDepth: 1, delegationId: Guid.NewGuid());

        context.Tools.Should().NotBeNull();
        context.Tools!.Select(t => t.Name).Should().ContainSingle().Which.Should().Be("file_system");
    }

    [Fact]
    public void CreateFromDelegation_AgentWithTools_IsToldTheConfiguredToolRoundLimit()
    {
        var toolMock = new Mock<ITool>();
        toolMock.Setup(t => t.Name).Returns("file_system");
        var converter = new Mock<IToolConverter>();
        converter.Setup(c => c.Convert(toolMock.Object, null)).Returns(AIFunctionFactory.Create(() => "ok", "file_system"));
        var services = new ServiceCollection();
        services.AddKeyedSingleton<ITool>("file_system", toolMock.Object);
        var factory = CreateFactory(
            toolConverter: converter.Object, serviceProvider: services.BuildServiceProvider(), maxToolRounds: 9);
        var definition = new SubagentDefinition
        {
            AgentType = SubagentType.Explore,
            SystemPromptOverride = "Explore the code.",
            ToolAllowlist = ["file_system"]
        };

        var context = factory.CreateFromDelegation(
            definition, toolOverrides: null, delegationDepth: 1, delegationId: Guid.NewGuid());

        context.Instruction.Should().Be("Explore the code.\n\n" + ToolRoundLimitInstruction.For(9));
    }

    [Fact]
    public void CreateFromDelegation_AgentWithoutTools_IsNotToldAToolRoundLimit()
    {
        var factory = CreateFactory(serviceProvider: new ServiceCollection().BuildServiceProvider());
        var definition = new SubagentDefinition
        {
            AgentType = SubagentType.Explore,
            SystemPromptOverride = "Explore the code."
        };

        var context = factory.CreateFromDelegation(
            definition, toolOverrides: null, delegationDepth: 1, delegationId: Guid.NewGuid());

        context.Instruction.Should().Be("Explore the code.");
    }

    [Fact]
    public void CreateFromDelegation_DenylistExcludesTool_AndNullAllowlistProvisionsNothing()
    {
        var factory = CreateFactory(serviceProvider: new ServiceCollection().BuildServiceProvider());

        // Null allowlist (an "inherit everything" profile) provisions nothing on the delegation path —
        // there is no parent tool pool to inherit from.
        var noneCtx = factory.CreateFromDelegation(
            new SubagentDefinition { AgentType = SubagentType.General },
            toolOverrides: null, delegationDepth: 1, delegationId: Guid.NewGuid());
        (noneCtx.Tools is null || noneCtx.Tools.Count == 0).Should().BeTrue();

        // A denylisted name is dropped before resolution (so it never even reaches keyed DI).
        var deniedCtx = factory.CreateFromDelegation(
            new SubagentDefinition
            {
                AgentType = SubagentType.Explore,
                ToolAllowlist = ["file_system"],
                ToolDenylist = ["file_system"]
            },
            toolOverrides: null, delegationDepth: 1, delegationId: Guid.NewGuid());
        (deniedCtx.Tools is null || deniedCtx.Tools.Count == 0).Should().BeTrue();
    }

    // --- Framework type resolution ---

    [Fact]
    public async Task MapToAgentContext_NoFrameworkTypeInOptions_UsesConfiguredClientType()
    {
        var factory = CreateFactory(AIAgentFrameworkClientType.AzureAIInference);
        var options = new SkillAgentOptions();

        var context = await factory.MapToAgentContextAsync(SimpleSkill(), options);

        context.AIAgentFrameworkType.Should().Be(AIAgentFrameworkClientType.AzureAIInference);
    }

    [Fact]
    public async Task MapToAgentContext_FrameworkTypeInOptions_OverridesConfig()
    {
        var factory = CreateFactory(AIAgentFrameworkClientType.AzureAIInference);
        var options = new SkillAgentOptions
        {
            FrameworkType = AIAgentFrameworkClientType.OpenAI
        };

        var context = await factory.MapToAgentContextAsync(SimpleSkill(), options);

        context.AIAgentFrameworkType.Should().Be(AIAgentFrameworkClientType.OpenAI);
    }

    [Fact]
    public async Task MapToAgentContext_SkillMetadataFrameworkType_UsedWhenNoOverride()
    {
        // Middle precedence tier, between an explicit per-call override and the configured default.
        // Regression coverage for issue #355: echo-test/SKILL.md shipped this key at the top level of
        // its frontmatter, where SkillMetadataParser never reads it into SkillDefinition.Metadata —
        // ResolveFrameworkTypeFromMetadata only ever sees the nested `metadata:` block, so the field
        // silently never routed the agent to EchoChatClient. Pins the nested shape this method
        // actually requires.
        var factory = CreateFactory(AIAgentFrameworkClientType.AzureAIInference);
        var skill = SimpleSkill();
        skill.Metadata = new Dictionary<string, object> { ["framework_type"] = "Echo" };

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.AIAgentFrameworkType.Should().Be(AIAgentFrameworkClientType.Echo);
    }

    [Fact]
    public async Task MapToAgentContext_NoFrameworkTypeAnywhere_DefaultsToAzureOpenAI()
    {
        var appConfig = new AppConfig { AI = new AIConfig { AgentFramework = new AgentFrameworkConfig() } };
        var monitor = Mock.Of<IOptionsMonitor<AppConfig>>(m => m.CurrentValue == appConfig);
        var sp = new ServiceCollection().AddSingleton(RedactionFilter).BuildServiceProvider();
        var factory = new AgentExecutionContextFactory(
            NullLogger<AgentExecutionContextFactory>.Instance,
            monitor,
            sp,
            NullLoggerFactory.Instance,
            new ToolChainBuilder(NullLogger<ToolChainBuilder>.Instance, sp),
            new SkillPrerequisiteResolver(),
            new UnsandboxedSkillFileReader(),
            Application.AI.Common.Tests.Governance.AdmissionHarness.PermissiveSanitizer(),
            Mock.Of<IAgentMetadataRegistry>(r => r.GetAll() == new List<AgentDefinition>()));

        var context = await factory.MapToAgentContextAsync(SimpleSkill(), new SkillAgentOptions());

        context.AIAgentFrameworkType.Should().Be(AIAgentFrameworkClientType.AzureOpenAI);
    }

    // --- Deployment name resolution ---

    [Fact]
    public async Task MapToAgentContext_OptionsDeploymentName_TakesPriority()
    {
        var factory = CreateFactory(deployment: "config-model");
        var options = new SkillAgentOptions { DeploymentName = "options-model" };

        var context = await factory.MapToAgentContextAsync(SimpleSkill(), options);

        context.DeploymentName.Should().Be("options-model");
    }

    [Fact]
    public async Task MapToAgentContext_SkillModelOverride_TakesPriorityOverConfig()
    {
        var factory = CreateFactory(deployment: "config-model");
        var skill = SimpleSkill();
        skill.ModelOverride = "skill-model";

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.DeploymentName.Should().Be("skill-model");
    }

    [Fact]
    public async Task MapToAgentContext_SkillMetadataDeployment_UsedWhenNoOverride()
    {
        var factory = CreateFactory(deployment: "config-model");
        var skill = SimpleSkill();
        skill.Metadata = new Dictionary<string, object> { ["deployment"] = "metadata-model" };

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.DeploymentName.Should().Be("metadata-model");
    }

    [Fact]
    public async Task MapToAgentContext_NoDeploymentAnywhere_UsesConfigDefault()
    {
        var factory = CreateFactory(deployment: "config-model");

        var context = await factory.MapToAgentContextAsync(SimpleSkill(), new SkillAgentOptions());

        context.DeploymentName.Should().Be("config-model");
    }

    // --- Instruction building ---

    [Fact]
    public async Task MapToAgentContext_InstructionsOnly_SetsInstruction()
    {
        var factory = CreateFactory();
        var skill = SimpleSkill();
        skill.Instructions = "Do the thing.";

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.Instruction.Should().Be("Do the thing.");
    }

    [Fact]
    public async Task MapToAgentContext_InstructionsAndAdditionalContext_JoinsWithDoubleNewline()
    {
        var factory = CreateFactory();
        var skill = SimpleSkill();
        skill.Instructions = "Base instructions.";
        var options = new SkillAgentOptions { AdditionalContext = "Extra context." };

        var context = await factory.MapToAgentContextAsync(skill, options);

        context.Instruction.Should().Be("Base instructions.\n\nExtra context.");
    }

    // ISkillAmendmentProvider is scoped (it resolves ambient tenant/owner identity), while
    // AgentExecutionContextFactory is a singleton — the same captive-dependency shape
    // ComposeStaticSystemPromptAsync already works around, and why these three tests build a real
    // container + ambient scope (mirroring AgentExecutionContextFactoryPromptComposerTests) rather
    // than passing the provider as a constructor argument.
    private static ServiceProvider BuildAmendmentAwareProvider(
        Application.AI.Common.Interfaces.Skills.ISkillAmendmentProvider? amendmentProvider)
    {
        var services = new ServiceCollection();
        services.AddSingleton(RedactionFilter);
        services.AddSingleton<IAmbientRequestScope, Application.AI.Common.Services.AmbientRequestScope>();
        if (amendmentProvider is not null)
            services.AddScoped(_ => amendmentProvider);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task MapToAgentContext_SkillHasLearnedAmendments_AppendsThemToInstruction()
    {
        // Proves #695's wiring is real: deleting the factory's amendment-fetch call would make this
        // test fail even though the provider itself was already fully tested before it existed.
        var skill = SimpleSkill(id: "researcher");
        skill.Instructions = "Do the research.";
        var amendmentProvider = new Mock<Application.AI.Common.Interfaces.Skills.ISkillAmendmentProvider>();
        amendmentProvider
            .Setup(p => p.GetAmendmentsAsync("researcher", It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new Domain.AI.Skills.SkillAmendment
                {
                    Id = "a1",
                    SkillId = "researcher",
                    Content = "Always cite sources.",
                    LearnedFrom = "turn-outcome",
                    CreatedAt = DateTimeOffset.UtcNow,
                }
            ]);
        await using var root = BuildAmendmentAwareProvider(amendmentProvider.Object);
        var factory = CreateFactory(serviceProvider: root);
        var ambient = root.GetRequiredService<IAmbientRequestScope>();

        using var scope = root.CreateScope();
        using (ambient.BeginScope(scope.ServiceProvider))
        {
            var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

            context.Instruction.Should().Contain("Do the research.");
            context.Instruction.Should().Contain("Always cite sources.");
        }
    }

    [Fact]
    public async Task MapToAgentContext_NoAmendmentProviderConfigured_InstructionUnaffected()
    {
        // No ISkillAmendmentProvider registered in the container at all — the template-consumer
        // case where the knowledge-graph infrastructure was never wired in.
        var skill = SimpleSkill();
        skill.Instructions = "Do the thing.";
        var factory = CreateFactory();

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.Instruction.Should().Be("Do the thing.");
    }

    [Fact]
    public async Task MapToAgentContext_NoAmbientScopeEstablished_InstructionUnaffected()
    {
        // A provider IS registered, but nothing ever called ambient.BeginScope — mirrors any
        // background/non-turn code path that builds a context outside a request.
        var skill = SimpleSkill();
        skill.Instructions = "Do the thing.";
        var amendmentProvider = new Mock<Application.AI.Common.Interfaces.Skills.ISkillAmendmentProvider>();
        await using var root = BuildAmendmentAwareProvider(amendmentProvider.Object);
        var factory = CreateFactory(serviceProvider: root);

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.Instruction.Should().Be("Do the thing.");
        amendmentProvider.Verify(p => p.GetAmendmentsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MapToAgentContext_AmendmentProviderThrows_FailsOpenToUnmodifiedInstruction()
    {
        var skill = SimpleSkill();
        skill.Instructions = "Do the thing.";
        var amendmentProvider = new Mock<Application.AI.Common.Interfaces.Skills.ISkillAmendmentProvider>();
        amendmentProvider
            .Setup(p => p.GetAmendmentsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("graph store unavailable"));
        await using var root = BuildAmendmentAwareProvider(amendmentProvider.Object);
        var factory = CreateFactory(serviceProvider: root);
        var ambient = root.GetRequiredService<IAmbientRequestScope>();

        using var scope = root.CreateScope();
        using (ambient.BeginScope(scope.ServiceProvider))
        {
            var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

            context.Instruction.Should().Be("Do the thing.", "amendments are an enhancement, never a hard dependency of building a turn's instructions");
        }
    }

    // --- Agent naming ---

    [Fact]
    public async Task MapToAgentContext_AgentNameOverride_UsesOverride()
    {
        var factory = CreateFactory();
        var options = new SkillAgentOptions { AgentNameOverride = "CustomAgent" };

        var context = await factory.MapToAgentContextAsync(SimpleSkill(), options);

        context.Name.Should().Be("CustomAgent");
    }

    [Fact]
    public async Task MapToAgentContext_HyphenatedSkillName_ConvertsToPascalCaseWithAgentSuffix()
    {
        var factory = CreateFactory();
        var skill = SimpleSkill(name: "research-assistant");

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.Name.Should().Be("ResearchAssistantAgent");
    }

    [Fact]
    public async Task MapToAgentContext_SkillNameAlreadyEndsWithAgent_DoesNotDuplicate()
    {
        var factory = CreateFactory();
        var skill = SimpleSkill(name: "research-agent");

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.Name.Should().Be("ResearchAgent");
        context.Name.Should().NotEndWith("AgentAgent");
    }

    [Fact]
    public async Task MapToAgentContext_UnderscoreSeparatedName_ConvertsToPascalCase()
    {
        var factory = CreateFactory();
        var skill = SimpleSkill(name: "code_reviewer");

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.Name.Should().Be("CodeReviewerAgent");
    }

    // --- Additional properties ---

    [Fact]
    public async Task MapToAgentContext_SetsSkillIdAndNameInAdditionalProperties()
    {
        var factory = CreateFactory();
        var skill = SimpleSkill(id: "agents/research");
        skill.Name = "research-skill";

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.AdditionalProperties.Should().ContainKey("skillId")
            .WhoseValue.Should().Be("agents/research");
        context.AdditionalProperties.Should().ContainKey("skillName")
            .WhoseValue.Should().Be("research-skill");
        context.AdditionalProperties.Should().ContainKey("loadedAt");
    }

    [Fact]
    public async Task MapToAgentContext_SkillWithCategory_IncludesCategoryInAdditionalProperties()
    {
        var factory = CreateFactory();
        var skill = SimpleSkill();
        skill.Category = "analysis";

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.AdditionalProperties.Should().ContainKey("category")
            .WhoseValue.Should().Be("analysis");
    }

    [Fact]
    public async Task MapToAgentContext_SkillWithTags_IncludesTagsInAdditionalProperties()
    {
        var factory = CreateFactory();
        var skill = SimpleSkill();
        skill.Tags = new List<string> { "research", "ai" };

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.AdditionalProperties.Should().ContainKey("tags");
    }

    [Fact]
    public async Task MapToAgentContext_SkillWithVersion_IncludesVersionInAdditionalProperties()
    {
        var factory = CreateFactory();
        var skill = SimpleSkill();
        skill.Version = "2.0";

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.AdditionalProperties.Should().ContainKey("version")
            .WhoseValue.Should().Be("2.0");
    }

    [Fact]
    public async Task MapToAgentContext_SkillWithMetadata_PrefixedWithSkill()
    {
        var factory = CreateFactory();
        var skill = SimpleSkill();
        skill.Metadata = new Dictionary<string, object> { ["priority"] = "high" };

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.AdditionalProperties.Should().ContainKey("skill_priority")
            .WhoseValue.Should().Be("high");
    }

    [Fact]
    public async Task MapToAgentContext_OptionsAdditionalProperties_MergedIntoContext()
    {
        var factory = CreateFactory();
        var options = new SkillAgentOptions
        {
            AdditionalProperties = new Dictionary<string, object> { ["custom"] = "value" }
        };

        var context = await factory.MapToAgentContextAsync(SimpleSkill(), options);

        context.AdditionalProperties.Should().ContainKey("custom")
            .WhoseValue.Should().Be("value");
    }

    // --- Middleware types ---

    [Fact]
    public async Task MapToAgentContext_AlwaysIncludesDefaultMiddleware()
    {
        var factory = CreateFactory();

        var context = await factory.MapToAgentContextAsync(SimpleSkill(), new SkillAgentOptions());

        context.MiddlewareTypes.Should().NotBeNull();
        context.MiddlewareTypes.Should().Contain(typeof(Application.AI.Common.Middleware.ObservabilityMiddleware));
        context.MiddlewareTypes.Should().Contain(typeof(Application.AI.Common.Middleware.ToolDiagnosticsMiddleware));
    }

    [Fact]
    public async Task MapToAgentContext_OptionsMiddleware_AppendedToDefaults()
    {
        var factory = CreateFactory();
        var options = new SkillAgentOptions
        {
            MiddlewareTypes = [typeof(string)] // Just a type placeholder for testing
        };

        var context = await factory.MapToAgentContextAsync(SimpleSkill(), options);

        context.MiddlewareTypes.Should().HaveCountGreaterThan(2);
        context.MiddlewareTypes.Should().Contain(typeof(string));
    }

    // --- Budget tracking ---

    [Fact]
    public async Task MapToAgentContext_WithBudgetTracker_RecordsSystemPromptAllocation()
    {
        var budgetTracker = new Mock<IContextBudgetTracker>();
        var factory = CreateFactory(budgetTracker: budgetTracker.Object);

        await factory.MapToAgentContextAsync(SimpleSkill(), new SkillAgentOptions());

        budgetTracker.Verify(
            b => b.RecordAllocation(It.IsAny<string>(), "system_prompt", It.Is<int>(i => i > 0)),
            Times.Once);
    }

    // --- Tool provisioning ---

    [Fact]
    public async Task MapToAgentContext_SkillWithPreCreatedTools_IncludesInTools()
    {
        var factory = CreateFactory();
        var mockTool = AIFunctionFactory.Create(() => "ok", "my_tool");
        var skill = SimpleSkill();
        skill.Tools = new List<AITool> { mockTool };

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.Tools.Should().Contain(t => t.Name == "my_tool");
    }

    [Fact]
    public async Task MapToAgentContext_OptionsAdditionalTools_IncludesInTools()
    {
        var factory = CreateFactory();
        var extraTool = AIFunctionFactory.Create(() => "extra", "extra_tool");
        var options = new SkillAgentOptions
        {
            AdditionalTools = new List<AITool> { extraTool }
        };

        var context = await factory.MapToAgentContextAsync(SimpleSkill(), options);

        context.Tools.Should().Contain(t => t.Name == "extra_tool");
    }

    [Fact]
    public async Task MapToAgentContext_DuplicateToolNames_DeduplicatedByName()
    {
        var factory = CreateFactory();
        var tool1 = AIFunctionFactory.Create(() => "a", "shared_tool");
        var tool2 = AIFunctionFactory.Create(() => "b", "shared_tool");
        var skill = SimpleSkill();
        skill.Tools = new List<AITool> { tool1 };
        var options = new SkillAgentOptions
        {
            AdditionalTools = new List<AITool> { tool2 }
        };

        var context = await factory.MapToAgentContextAsync(skill, options);

        context.Tools.Should().ContainSingle(t => t.Name == "shared_tool");
    }

    [Fact]
    public async Task MapToAgentContext_ToolDeclaration_TriesMcpFirst()
    {
        var mcpTools = new List<AITool> { AIFunctionFactory.Create(() => "mcp", "search") };
        var mcpProvider = new Mock<IMcpToolProvider>();
        mcpProvider
            .Setup(p => p.GetToolsAsync("search", It.IsAny<CancellationToken>()))
            .ReturnsAsync(mcpTools);

        var factory = CreateFactory(mcpToolProvider: mcpProvider.Object);
        var skill = SimpleSkill();
        skill.ToolDeclarations = new List<ToolDeclaration>
        {
            new() { Name = "search" }
        };

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.Tools.Should().Contain(t => t.Name == "search");
    }

    [Fact]
    public async Task MapToAgentContext_ToolDeclaration_FallsBackToKeyedDI()
    {
        // MCP returns empty, keyed DI has the tool
        var mcpProvider = new Mock<IMcpToolProvider>();
        mcpProvider
            .Setup(p => p.GetToolsAsync("calc", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<AITool>());

        var toolMock = new Mock<ITool>();
        toolMock.Setup(t => t.Name).Returns("calc");
        toolMock.Setup(t => t.Description).Returns("Calculator");
        toolMock.Setup(t => t.SupportedOperations).Returns(["add"]);

        var convertedTool = AIFunctionFactory.Create(() => "converted", "calc");
        var converter = new Mock<IToolConverter>();
        converter.Setup(c => c.Convert(toolMock.Object, null)).Returns(convertedTool);

        var services = new ServiceCollection();
        services.AddKeyedSingleton<ITool>("calc", toolMock.Object);
        services.AddSingleton(RedactionFilter);
        var sp = services.BuildServiceProvider();

        var factory = CreateFactory(
            mcpToolProvider: mcpProvider.Object,
            toolConverter: converter.Object,
            serviceProvider: sp);

        var skill = SimpleSkill();
        skill.ToolDeclarations = new List<ToolDeclaration>
        {
            new() { Name = "calc" }
        };

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.Tools.Should().Contain(t => t.Name == "calc");
    }

    // --- Trace scope wiring ---

    [Fact]
    public async Task CreateContext_WithoutTraceScope_SetsForExecutionScopeOnContext()
    {
        var factory = CreateFactory();

        var context = await factory.MapToAgentContextAsync(SimpleSkill(), new SkillAgentOptions());

        context.TraceScope.Should().NotBeNull();
        context.TraceScope!.ExecutionRunId.Should().NotBe(Guid.Empty);
        context.TraceScope.OptimizationRunId.Should().BeNull();
        context.TraceScope.CandidateId.Should().BeNull();
    }

    [Fact]
    public async Task CreateContext_ExecutionTracingDisabled_DoesNotStartARun()
    {
        // The shipped default. Every skill-built agent turn used to start a trace run purely
        // because the store was registered, which is always. That left an empty directory and a
        // manifest — harmless only while nothing read the writer. Once #505 wired the writer into
        // ToolDiagnosticsMiddleware, the same code path began appending real tool-result text to
        // traces.jsonl on every turn, with no retention and no way to turn it off. A template's
        // consumers must opt into that, so the producer is gated and the gate defaults off.
        var traceStore = new Mock<IExecutionTraceStore>();
        traceStore
            .Setup(s => s.StartRunAsync(
                It.IsAny<TraceScope>(), It.IsAny<RunMetadata>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<ITraceWriter>());

        var factory = CreateFactory(traceStore: traceStore.Object, executionTracingEnabled: false);

        var context = await factory.MapToAgentContextAsync(SimpleSkill(), new SkillAgentOptions());

        traceStore.Verify(s => s.StartRunAsync(
            It.IsAny<TraceScope>(), It.IsAny<RunMetadata>(), It.IsAny<CancellationToken>()),
            Times.Never);
        context.AdditionalProperties.Should().NotContainKey(ITraceWriter.AdditionalPropertiesKey,
            "a disabled gate must leave nothing for the middleware to pick up");
    }

    [Fact]
    public async Task CreateContext_WithTraceStoreAndNoScope_CallsStartRunAsync()
    {
        var mockWriter = Mock.Of<ITraceWriter>();
        var traceStore = new Mock<IExecutionTraceStore>();
        traceStore
            .Setup(s => s.StartRunAsync(
                It.IsAny<TraceScope>(),
                It.IsAny<RunMetadata>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockWriter);

        var factory = CreateFactory(traceStore: traceStore.Object);

        await factory.MapToAgentContextAsync(SimpleSkill(), new SkillAgentOptions());

        traceStore.Verify(s => s.StartRunAsync(
            It.Is<TraceScope>(ts => ts.OptimizationRunId == null && ts.CandidateId == null),
            It.IsAny<RunMetadata>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateContext_WithExplicitTraceScope_UsesProvidedScope()
    {
        var mockWriter = Mock.Of<ITraceWriter>();
        var traceStore = new Mock<IExecutionTraceStore>();
        traceStore
            .Setup(s => s.StartRunAsync(
                It.IsAny<TraceScope>(),
                It.IsAny<RunMetadata>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(mockWriter);

        var factory = CreateFactory(traceStore: traceStore.Object);
        var expectedScope = new TraceScope
        {
            ExecutionRunId = Guid.NewGuid(),
            OptimizationRunId = Guid.NewGuid(),
            CandidateId = Guid.NewGuid()
        };
        var options = new SkillAgentOptions { TraceScope = expectedScope };

        await factory.MapToAgentContextAsync(SimpleSkill(), options);

        traceStore.Verify(s => s.StartRunAsync(
            It.Is<TraceScope>(ts =>
                ts.ExecutionRunId == expectedScope.ExecutionRunId &&
                ts.CandidateId == expectedScope.CandidateId),
            It.IsAny<RunMetadata>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // --- Temperature ---

    [Fact]
    public async Task MapToAgentContext_TemperatureFromOptions_SetOnContext()
    {
        var factory = CreateFactory();
        var options = new SkillAgentOptions { Temperature = 0.7f };

        var context = await factory.MapToAgentContextAsync(SimpleSkill(), options);

        context.Temperature.Should().Be(0.7f);
    }

    // --- AgentId ---

    [Fact]
    public async Task MapToAgentContext_AgentIdFromOptions_OverridesSkill()
    {
        var factory = CreateFactory();
        var skill = SimpleSkill();
        skill.AgentId = "skill-agent-id";
        var options = new SkillAgentOptions { AgentId = "options-agent-id" };

        var context = await factory.MapToAgentContextAsync(skill, options);

        context.AgentId.Should().Be("options-agent-id");
    }

    [Fact]
    public async Task MapToAgentContext_AgentIdFromSkill_UsedWhenOptionsNull()
    {
        var factory = CreateFactory();
        var skill = SimpleSkill();
        skill.AgentId = "skill-agent-id";

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.AgentId.Should().Be("skill-agent-id");
    }

    // --- Description ---

    [Fact]
    public async Task MapToAgentContext_SetsDescriptionFromSkill()
    {
        var factory = CreateFactory();
        var skill = SimpleSkill();
        skill.Description = "A research agent.";

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.Description.Should().Be("A research agent.");
    }

    // --- Multi-skill merge: instruction merging ---

    [Fact]
    public async Task MapToAgentContextAsync_MultipleSkills_MergesInstructionsWithSectionHeaders()
    {
        var factory = CreateFactory();
        var skills = new List<SkillDefinition>
        {
            new() { Id = "research", Name = "Research", Instructions = "Search and synthesize sources." },
            new() { Id = "make-ppt", Name = "Make PPT", Instructions = "Create PowerPoint presentations." }
        };

        var context = await factory.MapToAgentContextAsync(skills, new SkillAgentOptions());

        context.Instruction.Should().Contain("## Skill: Research");
        context.Instruction.Should().Contain("Search and synthesize sources.");
        context.Instruction.Should().Contain("## Skill: Make PPT");
        context.Instruction.Should().Contain("Create PowerPoint presentations.");
    }

    [Fact]
    public async Task MapToAgentContextAsync_MultipleSkills_PreservesSkillOrder()
    {
        var factory = CreateFactory();
        var skills = new List<SkillDefinition>
        {
            new() { Id = "first", Name = "First", Instructions = "First instructions." },
            new() { Id = "second", Name = "Second", Instructions = "Second instructions." }
        };

        var context = await factory.MapToAgentContextAsync(skills, new SkillAgentOptions());

        var firstIdx = context.Instruction!.IndexOf("## Skill: First");
        var secondIdx = context.Instruction!.IndexOf("## Skill: Second");
        firstIdx.Should().BeLessThan(secondIdx);
    }

    [Fact]
    public async Task MapToAgentContextAsync_SingleSkill_NoSectionHeader()
    {
        var factory = CreateFactory();
        var skills = new List<SkillDefinition>
        {
            new() { Id = "solo", Name = "Solo", Instructions = "Solo instructions." }
        };

        var context = await factory.MapToAgentContextAsync(skills, new SkillAgentOptions());

        context.Instruction.Should().NotContain("## Skill:");
        context.Instruction.Should().Contain("Solo instructions.");
    }

    // --- Multi-skill merge: tool merging ---

    [Fact]
    public async Task MapToAgentContextAsync_MultipleSkills_MergesToolsFromAllSkills()
    {
        var factory = CreateFactory();
        var tool1 = AIFunctionFactory.Create(() => "a", "tool_a", "Tool A");
        var tool2 = AIFunctionFactory.Create(() => "b", "tool_b", "Tool B");
        var skills = new List<SkillDefinition>
        {
            new() { Id = "s1", Name = "S1", Tools = [tool1] },
            new() { Id = "s2", Name = "S2", Tools = [tool2] }
        };

        var context = await factory.MapToAgentContextAsync(skills, new SkillAgentOptions());

        context.Tools.Should().HaveCount(2);
        context.Tools.Select(t => t.Name).Should().Contain("tool_a").And.Contain("tool_b");
    }

    [Fact]
    public async Task MapToAgentContextAsync_DuplicateToolAcrossSkills_Deduplicated()
    {
        var factory = CreateFactory();
        var tool = AIFunctionFactory.Create(() => "shared", "shared_tool", "Shared");
        var skills = new List<SkillDefinition>
        {
            new() { Id = "s1", Name = "S1", Tools = [tool] },
            new() { Id = "s2", Name = "S2", Tools = [tool] }
        };

        var context = await factory.MapToAgentContextAsync(skills, new SkillAgentOptions());

        context.Tools.Should().HaveCount(1);
        context.Tools[0].Name.Should().Be("shared_tool");
    }

    // --- AllowedTools whitelist ---

    [Fact]
    public async Task MapToAgentContextAsync_WithAllowedToolsWhitelist_FiltersToOnlyAllowed()
    {
        var factory = CreateFactory();
        var toolA = AIFunctionFactory.Create(() => "a", "tool_a", "Tool A");
        var toolB = AIFunctionFactory.Create(() => "b", "tool_b", "Tool B");
        var skills = new List<SkillDefinition>
        {
            new() { Id = "s1", Name = "S1", Tools = [toolA, toolB] }
        };

        var context = await factory.MapToAgentContextAsync(skills, new SkillAgentOptions(), allowedTools: ["tool_a"]);

        context.Tools.Should().HaveCount(1);
        context.Tools[0].Name.Should().Be("tool_a");
    }

    [Fact]
    public async Task MapToAgentContextAsync_NoAllowedToolsWhitelist_AllToolsAvailable()
    {
        var factory = CreateFactory();
        var toolA = AIFunctionFactory.Create(() => "a", "tool_a", "Tool A");
        var toolB = AIFunctionFactory.Create(() => "b", "tool_b", "Tool B");
        var skills = new List<SkillDefinition>
        {
            new() { Id = "s1", Name = "S1", Tools = [toolA, toolB] }
        };

        var context = await factory.MapToAgentContextAsync(skills, new SkillAgentOptions());

        context.Tools.Should().HaveCount(2);
    }

    // --- Prerequisite map ---

    [Fact]
    public async Task MapToAgentContextAsync_WithPrerequisites_StashesMapInAdditionalProperties()
    {
        var factory = CreateFactory();
        var validate = new SkillDefinition
        {
            Id = "validate", Name = "validate",
            Instructions = "Validate things",
            CompletionTool = "run_validation",
            AllowedTools = ["check_syntax", "run_validation"]
        };
        var deploy = new SkillDefinition
        {
            Id = "deploy", Name = "deploy",
            Instructions = "Deploy things",
            Prerequisites = ["validate"],
            AllowedTools = ["deploy_execute"]
        };

        var context = await factory.MapToAgentContextAsync([validate, deploy], new SkillAgentOptions());

        context.AdditionalProperties.Should().ContainKey(SkillPrerequisiteMap.AdditionalPropertiesKey);
        var map = (SkillPrerequisiteMap)context.AdditionalProperties[SkillPrerequisiteMap.AdditionalPropertiesKey];
        map.HasAnyPrerequisites.Should().BeTrue();
        map.Skills.Should().ContainKey("deploy");
        map.Skills["deploy"].Prerequisites.Should().BeEquivalentTo(new[] { "validate" });
        map.Skills["validate"].CompletionTool.Should().Be("run_validation");
    }

    [Fact]
    public async Task MapToAgentContextAsync_NoPrerequisites_NoMapInAdditionalProperties()
    {
        var factory = CreateFactory();
        var skill = SimpleSkill();

        var context = await factory.MapToAgentContextAsync(skill, new SkillAgentOptions());

        context.AdditionalProperties.Should().NotContainKey(SkillPrerequisiteMap.AdditionalPropertiesKey);
    }

    [Fact]
    public async Task MapToAgentContextAsync_PrerequisiteMap_MapsToolsToSkills()
    {
        var factory = CreateFactory();
        var skill1 = new SkillDefinition
        {
            Id = "research", Name = "research",
            Instructions = "Research",
            AllowedTools = ["search", "summarize"]
        };
        var skill2 = new SkillDefinition
        {
            Id = "present", Name = "present",
            Instructions = "Present",
            Prerequisites = ["research"],
            AllowedTools = ["create_slides"]
        };

        var context = await factory.MapToAgentContextAsync([skill1, skill2], new SkillAgentOptions());

        context.AdditionalProperties.Should().NotBeNull();
        var map = (SkillPrerequisiteMap)context.AdditionalProperties![SkillPrerequisiteMap.AdditionalPropertiesKey];
        // Tool names come from declared names matched against resolved tools.
        // Since no keyed DI tools are registered, the tool lists will be empty
        // (AllowedTools resolve via keyed DI which isn't wired in this test).
        // The important thing is the structure is correct.
        map.Skills.Should().HaveCount(2);
        map.Skills["research"].SkillId.Should().Be("research");
        map.Skills["present"].Prerequisites.Should().BeEquivalentTo(new[] { "research" });
    }
}
