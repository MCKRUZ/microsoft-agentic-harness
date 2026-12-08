using System.Text.Json;
using Application.AI.Common.Interfaces.Agent;
using Application.AI.Common.Interfaces.Attestation;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Interfaces.Planner;
using Application.AI.Common.Interfaces.Tools;
using Application.AI.Common.Services.Agent;
using Application.AI.Common.Services.Tools;
using Domain.AI.Bundles;
using Domain.AI.Governance;
using Domain.AI.Planner;
using Domain.Common.Config.AI.DirectToolInvocation;
using FluentAssertions;
using Infrastructure.AI.Planner.StepExecutors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using static Application.AI.Common.Tests.Governance.OperationRulesFixture;

namespace Application.AI.Common.Tests.Governance;

/// <summary>
/// The same per-operation rules on the two other paths that dispatch a tool: the Execution API's direct
/// invocation, which carries the operation outside the arguments, and a plan step, which carries it inside
/// a flat argument set. A rule that held on the agent turn but not here could be bypassed by calling the
/// tool another way.
/// </summary>
public sealed class OperationPermissionRulesOtherPathsTests
{
    private const string Caller = "caller-1";

    public static TheoryData<string> Tiers => new() { "Supervised", "Autonomous" };

    // --- Direct invocation (DirectToolInvoker) ---

    [Theory]
    [MemberData(nameof(Tiers))]
    public async Task DirectInvocation_Write_IsRefusedAndNothingIsWritten(string tier)
    {
        var fixture = Build(tier, ruleAgent: DirectInvocationAgentIds.For(Caller));

        var outcome = await InvokeDirectAsync(fixture, "write",
            new Dictionary<string, object?> { ["path"] = "src/app.cs", ["content"] = "x" });

        outcome.Status.Should().Be(DirectToolInvocationStatus.Denied);
        fixture.FileSystem.Verify(
            fs => fs.WriteFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        fixture.LastDecision.Outcome.Should().Be(ToolDecisionOutcome.Denied);
        fixture.LastDecision.Reason.Should().Contain("Authoritative baseline from ProjectSettings");
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public async Task DirectInvocation_Read_ReachesTheFileSystem(string tier)
    {
        var fixture = Build(tier, ruleAgent: DirectInvocationAgentIds.For(Caller));

        await InvokeDirectAsync(fixture, "read", new Dictionary<string, object?> { ["path"] = "src/app.cs" });

        fixture.FileSystem.Verify(fs => fs.ReadFileAsync("src/app.cs", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public async Task DirectInvocation_ReadOfAProtectedPath_IsStoppedByTheSafetyGate(string tier)
    {
        var fixture = Build(tier, ruleAgent: DirectInvocationAgentIds.For(Caller));

        await InvokeDirectAsync(fixture, "read", new Dictionary<string, object?> { ["path"] = ".ssh/id_rsa" });

        fixture.FileSystem.Invocations.Should().BeEmpty();
        fixture.LastDecision.Reason.Should().Contain("Safety gate");
    }

    private static async Task<DirectToolInvocationOutcome> InvokeDirectAsync(
        OperationRulesFixture fixture, string operation, Dictionary<string, object?> parameters)
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton(
            "file_system", fixture.ToolProvider.GetRequiredKeyedService<Application.AI.Common.Interfaces.Tools.ITool>("file_system"));
        services.AddScoped<IAgentExecutionContext, AgentExecutionContext>();
        services.AddScoped<IToolCallAdmissionPipeline>(sp =>
        {
            var context = sp.GetRequiredService<IAgentExecutionContext>();
            return AdmissionHarness.Pipeline(
                governor: fixture.GovernorFor(context), executionContext: context, trace: fixture.Trace);
        });
        var provider = services.BuildServiceProvider();

        var invoker = new DirectToolInvoker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new ToolCatalog(provider, ["file_system"], NullLogger<ToolCatalog>.Instance),
            Mock.Of<IOptionsMonitor<DirectToolInvocationConfig>>(
                m => m.CurrentValue == new DirectToolInvocationConfig { Enabled = true }),
            NullLogger<DirectToolInvoker>.Instance);

        return await invoker.InvokeAsync(new DirectToolInvocationRequest
        {
            ToolName = "file_system",
            Operation = operation,
            Parameters = parameters,
            OwnerId = Caller,
            // An Autonomous ceiling, so the envelope grants the tool without capping it at Ask: what is left to
            // decide each operation is the consumer's rules.
            Envelope = new CapabilityEnvelope { AllowedTools = ["file_system"], AutonomyCeiling = AutonomyLevel.Autonomous }
        }, CancellationToken.None);
    }

    // --- Plan step (ToolUseStepExecutor) ---

    [Theory]
    [MemberData(nameof(Tiers))]
    public async Task PlanStep_Write_IsRefusedBeforeDispatch(string tier)
    {
        var fixture = Build(tier);

        var result = await RunPlanStepAsync(fixture, new Dictionary<string, object?>
        {
            ["operation"] = "write", ["path"] = "src/app.cs", ["content"] = "x"
        });

        result.IsPolicyDenial.Should().BeTrue();
        fixture.SandboxExecutor.Invocations.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public async Task PlanStep_WriteFromTheWorkflowApiShape_IsRefusedBeforeDispatch(string tier)
    {
        // A step submitted over HTTP binds its values as JsonElements, not strings.
        var fixture = Build(tier);

        var result = await RunPlanStepAsync(fixture, new Dictionary<string, object?>
        {
            ["operation"] = JsonSerializer.SerializeToElement("write"),
            ["path"] = JsonSerializer.SerializeToElement("src/app.cs")
        });

        result.IsPolicyDenial.Should().BeTrue();
        fixture.SandboxExecutor.Invocations.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public async Task PlanStep_Read_IsAdmitted(string tier)
    {
        var fixture = Build(tier);

        await RunPlanStepAsync(fixture, new Dictionary<string, object?> { ["operation"] = "read", ["path"] = "src/app.cs" });

        fixture.LastDecision.Outcome.Should().Be(ToolDecisionOutcome.Allowed);
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public async Task PlanStep_ReadOfAProtectedPath_IsStoppedByTheSafetyGate(string tier)
    {
        var fixture = Build(tier);

        var result = await RunPlanStepAsync(fixture, new Dictionary<string, object?>
        {
            ["operation"] = "read", ["Path"] = "deploy/.env"
        });

        result.IsPolicyDenial.Should().BeTrue();
        fixture.LastDecision.Reason.Should().Contain("Safety gate");
    }

    private static Task<StepExecutionResult> RunPlanStepAsync(
        OperationRulesFixture fixture, Dictionary<string, object?> inputParameters)
    {
        var context = Mock.Of<IAgentExecutionContext>(c => c.AgentId == ReviewBot);
        var executor = new ToolUseStepExecutor(
            fixture.CapabilityEnforcer(),
            AdmissionHarness.Pipeline(governor: fixture.GovernorFor(context), executionContext: context, trace: fixture.Trace),
            fixture.ToolProvider,
            Mock.Of<IAttestationService>(),
            Mock.Of<IPlanProgressNotifier>(),
            new PlanExecutionContext { CurrentPlanId = new PlanId(Guid.NewGuid()) },
            NullLogger<ToolUseStepExecutor>.Instance,
            new FirstPartyToolLookup(fixture.ToolProvider, new HashSet<string> { "file_system" }));

        var step = new PlanStep
        {
            Id = new PlanStepId(Guid.NewGuid()),
            Name = "tool-step",
            Type = StepType.ToolUse,
            Configuration = new ToolUseConfig { ToolName = "file_system", InputParameters = inputParameters },
            RetryPolicy = new RetryPolicy()
        };

        return executor.ExecuteAsync(step, new Dictionary<PlanStepId, string>(), CancellationToken.None);
    }
}
