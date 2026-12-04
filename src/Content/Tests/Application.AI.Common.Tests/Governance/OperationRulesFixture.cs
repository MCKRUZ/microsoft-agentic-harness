using System.Text;
using System.Text.Json;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Agent;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Interfaces.Permissions;
using Application.AI.Common.Interfaces.Plugins;
using Application.AI.Common.Interfaces.Sandbox;
using Application.AI.Common.Interfaces.Tools;
using Application.AI.Common.Services.Governance;
using Application.AI.Common.Services.Sandbox;
using Application.AI.Common.Services.Tools;
using Application.Core.Permissions;
using Domain.AI.Changes;
using Domain.AI.Governance;
using Domain.AI.Sandbox;
using Domain.AI.Skills;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using Domain.Common.Config.AI.Permissions;
using Domain.Common.Config.AI.Sandbox;
using Infrastructure.AI.Permissions;
using Infrastructure.AI.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Application.AI.Common.Tests.Governance;

/// <summary>
/// A real permission stack configured from the consumer's JSON — the real rule providers, resolver, safety
/// gates and denial tracker, and a real <see cref="ToolInvocationGovernor"/> — over a real
/// <see cref="FileSystemTool"/> whose file service is a mock, so a test can prove a call never reached it.
/// Every other governor stage is permissive, so a refusal here is the permission layer's.
/// </summary>
internal sealed class OperationRulesFixture
{
    /// <summary>The agent the read-only rules name.</summary>
    public const string ReviewBot = "code-review-bot";

    /// <summary>
    /// The exact rule configuration the onboarding guide and the PR body tell a consumer to write, with the
    /// agent name as a placeholder.
    /// </summary>
    private const string ReadOnlyRulesTemplate = """
        [
          { "Agents": [ "{agent}" ], "Tool": "file_system",
            "Operations": [ "read", "list", "search", "exists" ], "Behavior": "Allow" },
          { "Agents": [ "{agent}" ], "Tool": "file_system",
            "Operations": [ "write" ], "Behavior": "Deny" }
        ]
        """;

    private readonly AppConfig _appConfig;
    private readonly ThreePhasePermissionResolver _resolver;
    private readonly InMemoryDenialTracker _denialTracker;
    private readonly IToolRiskClassifier _riskClassifier;
    private readonly IOptionsMonitor<GovernanceConfig> _governance;

    private OperationRulesFixture(string tier, string ruleAgent)
    {
        _appConfig = BindAppConfig(tier, ruleAgent);
        FileSystem
            .Setup(fs => fs.SearchFilesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var appMonitor = Mock.Of<IOptionsMonitor<AppConfig>>(m => m.CurrentValue == _appConfig);

        var services = new ServiceCollection();
        services.AddKeyedSingleton<ITool>("file_system", new FileSystemTool(FileSystem.Object));
        services.AddKeyedSingleton<ISandboxExecutor>(SandboxIsolationLevel.Process, SandboxExecutor.Object);
        services.AddKeyedSingleton<ISandboxExecutor>(SandboxIsolationLevel.Container, SandboxExecutor.Object);
        ToolProvider = services.BuildServiceProvider();

        var governance = new GovernanceConfig { EnforceToolInvocation = true, Enabled = false, EnableAudit = true };
        _governance = Mock.Of<IOptionsMonitor<GovernanceConfig>>(m => m.CurrentValue == governance);
        _riskClassifier = Mock.Of<IToolRiskClassifier>(
            c => c.Classify(It.IsAny<string>()) == new ToolRiskProfile(BlastRadius.Low, true));
        Trace = new GovernanceTraceRecorder(_governance, _riskClassifier);
        _denialTracker = new InMemoryDenialTracker(appMonitor, NullLogger<InMemoryDenialTracker>.Instance);
        _resolver = BuildResolver(appMonitor, _denialTracker);
    }

    /// <summary>The file service behind the real tool. No invocation means no file was touched.</summary>
    public Mock<IFileSystemService> FileSystem { get; } = new();

    /// <summary>The sandbox a plan step dispatches to. No invocation means the step never ran.</summary>
    public Mock<ISandboxExecutor> SandboxExecutor { get; } = new();

    /// <summary>A provider holding the real tool and the sandbox executors.</summary>
    public IServiceProvider ToolProvider { get; }

    /// <summary>The governance trace every governor built here records to.</summary>
    public GovernanceTraceRecorder Trace { get; }

    /// <summary>The most recent governance decision.</summary>
    public ToolDecisionRecord LastDecision => Trace.Snapshot().ToolDecisions[^1];

    /// <summary>Builds the fixture under a tier default, with the read-only rules naming one agent.</summary>
    public static OperationRulesFixture Build(string tier, string ruleAgent = ReviewBot) => new(tier, ruleAgent);

    /// <summary>An admission chain whose governor runs as <paramref name="agentId"/>.</summary>
    public IToolCallAdmissionPipeline PipelineFor(string agentId)
    {
        var context = Mock.Of<IAgentExecutionContext>(c => c.AgentId == agentId);
        return AdmissionHarness.Pipeline(governor: GovernorFor(context), executionContext: context, trace: Trace);
    }

    /// <summary>
    /// Invokes the tool as an agent turn does: through <see cref="ToolChainBuilder"/>'s converted, governed
    /// function, with the operation and parameters as the <see cref="JsonElement"/>s the model's call
    /// arrives as.
    /// </summary>
    public Task InvokeAsAgentAsync(string agentId, string operation, object parameters) =>
        InvokeAsAgentAsync(agentId, new AIFunctionArguments
        {
            ["operation"] = JsonSerializer.SerializeToElement(operation),
            ["parametersJson"] = JsonSerializer.SerializeToElement(parameters)
        });

    /// <summary>Invokes the tool as an agent turn does, with arguments in whatever shape the test supplies.</summary>
    public async Task InvokeAsAgentAsync(string agentId, AIFunctionArguments arguments)
    {
        var builder = new ToolChainBuilder(
            NullLogger<ToolChainBuilder>.Instance, ToolProvider, new AIToolConverter(NullLogger<AIToolConverter>.Instance));
        var function = (AIFunction)builder.BuildToolsByName(["file_system"], agentId).Single();

        using var _ = ToolAdmissionAccessor.Begin(PipelineFor(agentId));
        await function.InvokeAsync(arguments);
    }

    /// <summary>A real governor over this fixture's permission stack, running as the given context.</summary>
    public ToolInvocationGovernor GovernorFor(IAgentExecutionContext context)
    {
        var sandboxMonitor = Mock.Of<IOptionsMonitor<SandboxConfig>>(m => m.CurrentValue == new SandboxConfig());
        var approvalRouter = new Mock<IToolApprovalRouter>();
        approvalRouter
            .Setup(x => x.RequestApprovalAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<BlastRadius>(), It.IsAny<IReadOnlyDictionary<string, object?>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ToolApprovalResult.NotRouted("tool approval routing is disabled"));

        return new ToolInvocationGovernor(
            context,
            _resolver,
            _riskClassifier,
            Mock.Of<IToolBehaviorRegistry>(b => b.Resolve(It.IsAny<string>()) == ToolBehavior.Unknown),
            Mock.Of<IAutonomyDecisionEvaluator>(),
            Mock.Of<IGovernancePolicyEngine>(p => p.HasPolicies == false),
            Mock.Of<IGovernanceAuditService>(),
            _denialTracker,
            CapabilityEnforcer(sandboxMonitor),
            approvalRouter.Object,
            Trace,
            _governance,
            Mock.Of<IOptionsMonitor<PermissionsConfig>>(m => m.CurrentValue == _appConfig.AI.Permissions),
            sandboxMonitor,
            NullLogger<ToolInvocationGovernor>.Instance);
    }

    /// <summary>A real capability enforcer over an unscoped sandbox profile.</summary>
    public CapabilityEnforcer CapabilityEnforcer() =>
        CapabilityEnforcer(Mock.Of<IOptionsMonitor<SandboxConfig>>(m => m.CurrentValue == new SandboxConfig()));

    private CapabilityEnforcer CapabilityEnforcer(IOptionsMonitor<SandboxConfig> sandboxMonitor)
    {
        var lookup = new FirstPartyToolLookup(ToolProvider, new HashSet<string> { "file_system" });
        var profiles = new ToolPermissionProfileResolver(lookup, sandboxMonitor, NullLogger<ToolPermissionProfileResolver>.Instance);
        return new CapabilityEnforcer(profiles, NullLogger<CapabilityEnforcer>.Instance);
    }

    private static AppConfig BindAppConfig(string tier, string ruleAgent)
    {
        var rules = ReadOnlyRulesTemplate.Replace("{agent}", ruleAgent, StringComparison.Ordinal);
        var json = $$"""
            { "AppConfig": { "AI": { "Permissions": {
                "DefaultAutonomyLevel": "{{tier}}",
                "DenialRateLimitThreshold": 3,
                "TierPolicies": {
                  "Supervised": { "DefaultBehavior": "Ask" },
                  "Autonomous": { "DefaultBehavior": "Allow" }
                },
                "Rules": {{rules}}
            } } } }
            """;
        var configuration = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)))
            .Build();
        return configuration.GetSection("AppConfig").Get<AppConfig>()!;
    }

    private static ThreePhasePermissionResolver BuildResolver(
        IOptionsMonitor<AppConfig> appMonitor, IDenialTracker denialTracker)
    {
        var pluginRegistry = new Mock<IPluginRegistry>();
        pluginRegistry.Setup(r => r.GetLoadedPlugins()).Returns([]);
        var skillRegistry = new Mock<ISkillMetadataRegistry>();
        skillRegistry.Setup(r => r.GetAll()).Returns(Array.Empty<SkillDefinition>());
        var lookup = new FirstPartyToolLookup(new ServiceCollection().BuildServiceProvider(), new HashSet<string>());

        IPermissionRuleProvider[] providers =
        [
            new AutonomyTierRuleProvider(
                Mock.Of<IAutonomyTierResolver>(), appMonitor, NullLogger<AutonomyTierRuleProvider>.Instance),
            new PluginPermissionRuleProvider(
                pluginRegistry.Object, skillRegistry.Object, lookup, NullLogger<PluginPermissionRuleProvider>.Instance),
            new EnvelopePermissionRuleProvider(NullLogger<EnvelopePermissionRuleProvider>.Instance),
            new ConfigBasedRuleProvider(appMonitor, NullLogger<ConfigBasedRuleProvider>.Instance)
        ];

        return new ThreePhasePermissionResolver(
            providers,
            new SafetyGateRegistry(appMonitor),
            new GlobPatternMatcher(),
            denialTracker,
            appMonitor,
            NullLogger<ThreePhasePermissionResolver>.Instance);
    }
}
