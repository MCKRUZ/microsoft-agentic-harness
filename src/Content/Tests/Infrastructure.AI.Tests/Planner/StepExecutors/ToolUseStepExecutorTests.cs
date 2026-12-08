using Application.AI.Common.Interfaces.Attestation;
using Application.AI.Common.Interfaces.Escalation;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Interfaces.Planner;
using Application.AI.Common.Interfaces.Sandbox;
using Application.AI.Common.Services.Governance;
using Application.AI.Common.Services.Tools;
using Domain.AI.Attestation;
using Domain.AI.Escalation;
using Domain.AI.Governance;
using Domain.AI.Planner;
using Domain.Common.Config.AI;
using Domain.AI.Sandbox;
using Infrastructure.AI.Planner.StepExecutors;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests.Planner.StepExecutors;

public sealed class ToolUseStepExecutorTests
{
    private readonly Mock<ICapabilityEnforcer> _capabilityEnforcer = new();
    private readonly Mock<IToolInvocationGovernor> _toolGovernor = new();
    private readonly Mock<IToolClassificationGate> _classificationGate = new();
    private readonly Mock<IAttestationService> _attestationService = new();
    private readonly Mock<ICompositeResponseSanitizer> _responseSanitizer = new();
    private readonly Mock<IPlanProgressNotifier> _notifier = new();
    private readonly Mock<ISandboxExecutor> _sandboxExecutor = new();
    private readonly Mock<IApprovalExecutionReporter> _executionReporter = new();
    private readonly PlanExecutionContext _context = new() { CurrentPlanId = new PlanId(Guid.NewGuid()) };
    private readonly ToolUseStepExecutor _sut;

    public ToolUseStepExecutorTests()
    {
        // Ungoverned default: no envelope armed and enforcement off means the governor allows.
        _toolGovernor.Setup(g => g.AuthorizeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyDictionary<string, object?>?>(), null, null, It.IsAny<Domain.AI.Permissions.ToolCallOperation?>()))
            .Returns(ValueTask.FromResult(ToolInvocationDecision.Allow()));

        // Classification off is the default composition: nothing to resolve, so nothing to block.
        _classificationGate.Setup(g => g.EvaluateAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, object?>>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult(ClassificationVerdict.Allow()));

        _notifier.Setup(n => n.NotifyStepStartedAsync(
            It.IsAny<PlanId>(), It.IsAny<PlanStepId>(), It.IsAny<string>(), It.IsAny<StepType>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _notifier.Setup(n => n.NotifySandboxStatusAsync(
            It.IsAny<PlanId>(), It.IsAny<PlanStepId>(), It.IsAny<string>(), It.IsAny<SandboxIsolationLevel>(),
            It.IsAny<ResourceUsage>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _capabilityEnforcer.Setup(c => c.ResolveProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolPermissionProfile { RequiredCapabilities = ToolCapability.FileRead });

        _responseSanitizer.Setup(s => s.Sanitize(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<SanitizationBudget?>()))
            .Returns<string, string?, SanitizationBudget?>((content, _, _) => SanitizationResult.Clean(content));

        var services = new ServiceCollection();
        services.AddKeyedSingleton<ISandboxExecutor>(SandboxIsolationLevel.Process, _sandboxExecutor.Object);
        services.AddKeyedSingleton<ISandboxExecutor>(SandboxIsolationLevel.Container, _sandboxExecutor.Object);
        var sp = services.BuildServiceProvider();

        _sut = new ToolUseStepExecutor(
            _capabilityEnforcer.Object,
            BuildAdmissionPipeline(Mock.Of<IToolCallObserverChain>()),
            sp,
            _attestationService.Object,
            _notifier.Object,
            _context,
            NullLogger<ToolUseStepExecutor>.Instance,
            new FirstPartyToolLookup(sp, new HashSet<string>()));
    }

    private static PlanStep CreateStep(ToolUseConfig config) => new()
    {
        Id = new PlanStepId(Guid.NewGuid()),
        Name = "tool-step",
        Type = StepType.ToolUse,
        Configuration = config,
        RetryPolicy = new RetryPolicy()
    };

    [Fact]
    public async Task ExecuteAsync_InvalidConfig_ReturnsFailed()
    {
        var step = new PlanStep
        {
            Id = new PlanStepId(Guid.NewGuid()),
            Name = "bad",
            Type = StepType.ToolUse,
            Configuration = new LlmCallConfig { SystemPrompt = "x", ModelDeploymentKey = "y" },
            RetryPolicy = new RetryPolicy()
        };

        var result = await _sut.ExecuteAsync(step, new Dictionary<PlanStepId, string>(), CancellationToken.None);

        Assert.Equal(StepExecutionStatus.Failed, result.Status);
        Assert.Contains("invalid configuration type", result.ErrorMessage);
    }

    [Fact]
    public async Task ExecuteAsync_SuccessfulExecution_ReturnsCompleted()
    {
        var config = new ToolUseConfig { ToolName = "file_system" };
        var step = CreateStep(config);

        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SandboxExecutionResult
            {
                Success = true,
                Output = """{"files": ["a.txt"]}""",
                ResourceUsage = new ResourceUsage()
            });

        var result = await _sut.ExecuteAsync(step, new Dictionary<PlanStepId, string>(), CancellationToken.None);

        Assert.Equal(StepExecutionStatus.Completed, result.Status);
        Assert.Contains("a.txt", result.Output);
    }

    [Fact]
    public async Task ExecuteAsync_ResourceParameterToolConstructorThrows_StillCompletesInsteadOfPropagating()
    {
        // #627: ExtractResourceRequest used FirstPartyToolLookup.Resolve, which propagates a keyed
        // tool's constructor exception instead of catching it. A construction failure now takes the
        // same "no resource-parameter declaration" path a name outside the bounded first-party set
        // already takes — this step must still complete, not fail with an unhandled exception.
        var services = new ServiceCollection();
        services.AddKeyedSingleton<ISandboxExecutor>(SandboxIsolationLevel.Process, _sandboxExecutor.Object);
        services.AddKeyedSingleton<ISandboxExecutor>(SandboxIsolationLevel.Container, _sandboxExecutor.Object);
        services.AddKeyedSingleton<Application.AI.Common.Interfaces.Tools.ITool>("file_system", (_, _) =>
            throw new InvalidOperationException("dependency not registered in this host"));
        var sp = services.BuildServiceProvider();
        var logger = new Mock<ILogger<ToolUseStepExecutor>>();

        var sut = new ToolUseStepExecutor(
            _capabilityEnforcer.Object,
            BuildAdmissionPipeline(Mock.Of<IToolCallObserverChain>()),
            sp,
            _attestationService.Object,
            _notifier.Object,
            _context,
            logger.Object,
            new FirstPartyToolLookup(sp, new HashSet<string> { "file_system" }));

        var config = new ToolUseConfig { ToolName = "file_system" };
        var step = CreateStep(config);

        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SandboxExecutionResult
            {
                Success = true,
                Output = "{}",
                ResourceUsage = new ResourceUsage()
            });

        var result = await sut.ExecuteAsync(step, new Dictionary<PlanStepId, string>(), CancellationToken.None);

        Assert.Equal(StepExecutionStatus.Completed, result.Status);
        // The log is the point of the fix (#627 code-review) — a silent fallback with no error
        // signal is indistinguishable from an ordinary unrecognized tool, which defeats the whole
        // purpose of catching the construction failure instead of propagating it.
        Assert.Contains(logger.Invocations, i =>
            i.Method.Name == nameof(ILogger.Log) &&
            i.Arguments.Count > 2 &&
            (LogLevel)i.Arguments[0]! == LogLevel.Error &&
            i.Arguments[2] is not null &&
            i.Arguments[2]!.ToString()!.Contains("file_system", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_ToolWhoseNameDiffersFromItsKey_IsRefusedBeforeAdmissionOrSandbox()
    {
        // #888: a plan step dispatches by name and never builds the tool, so without this refusal a
        // misregistered tool would run with its own declaration silently dropped.
        var tool = new Mock<Application.AI.Common.Interfaces.Tools.ITool>();
        tool.Setup(t => t.Name).Returns("published_name");
        var services = new ServiceCollection();
        services.AddKeyedSingleton<ISandboxExecutor>(SandboxIsolationLevel.Process, _sandboxExecutor.Object);
        services.AddKeyedSingleton<Application.AI.Common.Interfaces.Tools.ITool>("file_system", (_, _) => tool.Object);
        var sp = services.BuildServiceProvider();

        var sut = new ToolUseStepExecutor(
            _capabilityEnforcer.Object,
            BuildAdmissionPipeline(Mock.Of<IToolCallObserverChain>()),
            sp,
            _attestationService.Object,
            _notifier.Object,
            _context,
            NullLogger<ToolUseStepExecutor>.Instance,
            new FirstPartyToolLookup(sp, new HashSet<string> { "file_system" }));

        var result = await sut.ExecuteAsync(
            CreateStep(new ToolUseConfig { ToolName = "file_system" }),
            new Dictionary<PlanStepId, string>(), CancellationToken.None);

        Assert.Equal(StepExecutionStatus.Failed, result.Status);
        Assert.Equal(PlanStepErrors.ToolMisregistered, result.ErrorMessage);
        _toolGovernor.Verify(g => g.AuthorizeAsync(
            It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyDictionary<string, object?>?>(), null, null, It.IsAny<Domain.AI.Permissions.ToolCallOperation?>()), Times.Never);
        _sandboxExecutor.Verify(s => s.ExecuteAsync(
            It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_FailedExecution_ReturnsFailed()
    {
        var config = new ToolUseConfig { ToolName = "file_system" };
        var step = CreateStep(config);

        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SandboxExecutionResult
            {
                Success = false,
                ErrorMessage = "Permission denied",
                ResourceUsage = new ResourceUsage()
            });

        var result = await _sut.ExecuteAsync(step, new Dictionary<PlanStepId, string>(), CancellationToken.None);

        Assert.Equal(StepExecutionStatus.Failed, result.Status);
        // The sandbox's own text is never relayed — only the stable, scrubbed code. See
        // ExecuteAsync_FailedExecution_DoesNotLeakSandboxErrorText for why.
        Assert.Equal(PlanStepErrors.ToolFailed, result.ErrorMessage);
    }

    /// <summary>
    /// Regression test, found by /code-review on the #425/#434 PR: a custom
    /// <see cref="ISandboxExecutor"/> (a template extensibility seam) violating its own
    /// non-nullable <c>ExecuteAsync</c> contract used to force-unwrap the null result into
    /// <c>VerifyAttestationAsync</c> — an unhandled <see cref="NullReferenceException"/> on the main
    /// plan-execution path, unlike the graceful, stable-error-code failure every other sandbox fault
    /// here already produces.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_ExecutorReturnsNull_ReturnsFailedInsteadOfThrowing()
    {
        var config = new ToolUseConfig { ToolName = "file_system" };
        var step = CreateStep(config);

        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SandboxExecutionResult)null!);

        var result = await _sut.ExecuteAsync(step, new Dictionary<PlanStepId, string>(), CancellationToken.None);

        Assert.Equal(StepExecutionStatus.Failed, result.Status);
        Assert.Equal(PlanStepErrors.SandboxFailed, result.ErrorMessage);
    }

    [Fact]
    public async Task ExecuteAsync_FailedExecution_DoesNotLeakSandboxErrorText()
    {
        // A sandbox failure message is raw process stderr, a raw exception message, or raw container
        // logs. StepExecutionState.ErrorMessage is persisted and handed back to callers through
        // PlanExecutionSummary.StepStates, which a host surface relays over HTTP — so anything a tool
        // printed on the way down (paths, environment variables, credentials) would leave the host.
        var config = new ToolUseConfig { ToolName = "file_system" };
        var step = CreateStep(config);
        const string PlantedSecret = "AZURE_CLIENT_SECRET=hunter2-do-not-leak";

        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SandboxExecutionResult
            {
                Success = false,
                ErrorMessage = $"sh: line 1: /home/runner/.config/app: {PlantedSecret}",
                ResourceUsage = new ResourceUsage()
            });

        var result = await _sut.ExecuteAsync(step, new Dictionary<PlanStepId, string>(), CancellationToken.None);

        Assert.Equal(StepExecutionStatus.Failed, result.Status);
        Assert.Equal(PlanStepErrors.ToolFailed, result.ErrorMessage);
        Assert.DoesNotContain("hunter2", result.ErrorMessage);
        Assert.DoesNotContain("/home/runner", result.ErrorMessage);
    }

    [Fact]
    public async Task ExecuteAsync_AttestationVerificationFails_ReturnsFailed()
    {
        var config = new ToolUseConfig { ToolName = "file_system" };
        var step = CreateStep(config);
        var attestation = new ToolExecutionAttestation
        {
            ToolName = "file_system",
            InputHash = "abc",
            OutputHash = "def",
            Timestamp = DateTimeOffset.UtcNow,
            Signature = "sig",
            KeyVersion = "v1"
        };

        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SandboxExecutionResult
            {
                Success = true,
                Output = "result",
                Attestation = attestation,
                ResourceUsage = new ResourceUsage()
            });

        _attestationService.Setup(a => a.VerifyAsync(attestation, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var result = await _sut.ExecuteAsync(step, new Dictionary<PlanStepId, string>(), CancellationToken.None);

        Assert.Equal(StepExecutionStatus.Failed, result.Status);
        Assert.Contains("Attestation verification failed", result.ErrorMessage);
    }

    [Fact]
    public async Task ExecuteAsync_NeverDowngradesIsolation_WhenSupervisedAutonomy()
    {
        var config = new ToolUseConfig { ToolName = "dangerous_tool" };
        var step = new PlanStep
        {
            Id = new PlanStepId(Guid.NewGuid()),
            Name = "supervised-tool",
            Type = StepType.ToolUse,
            Configuration = config,
            RetryPolicy = new RetryPolicy(),
            RequiredAutonomyLevel = AutonomyLevel.Supervised
        };

        _capabilityEnforcer.Setup(c => c.ResolveProfileAsync("dangerous_tool", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolPermissionProfile
            {
                RequiredCapabilities = ToolCapability.FileRead,
                MinimumIsolation = SandboxIsolationLevel.Process
            });

        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SandboxExecutionResult { Success = true, Output = "ok", ResourceUsage = new ResourceUsage() });

        await _sut.ExecuteAsync(step, new Dictionary<PlanStepId, string>(), CancellationToken.None);

        _sandboxExecutor.Verify(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_GovernorDenies_FailsStepWithoutTouchingSandbox()
    {
        // The governance gate must precede every execution resource: no permission profile is
        // resolved and no sandbox executor is invoked for a denied tool.
        const string deniedMessage = "Error: tool 'file_system' is not permitted in the current context.";
        _toolGovernor.Setup(g => g.AuthorizeAsync("file_system", It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyDictionary<string, object?>?>(), null, null, It.IsAny<Domain.AI.Permissions.ToolCallOperation?>()))
            .Returns(ValueTask.FromResult(ToolInvocationDecision.Deny(deniedMessage)));

        var step = CreateStep(new ToolUseConfig { ToolName = "file_system" });

        var result = await _sut.ExecuteAsync(step, new Dictionary<PlanStepId, string>(), CancellationToken.None);

        Assert.Equal(StepExecutionStatus.Failed, result.Status);
        Assert.Equal(deniedMessage, result.ErrorMessage);
        _sandboxExecutor.Verify(
            s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        _capabilityEnforcer.Verify(
            c => c.ResolveProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_ObserverBlocks_FailsStepWithoutTouchingSandbox()
    {
        // A plan step is a tool call like any other. If the governor were the only gate consulted
        // here, an agent could reach a tool the host's own rules refuse simply by emitting a ToolUse
        // plan step instead of calling the tool directly on the conversational path — the consumer's
        // rule would be registered, reported as active, and completely bypassable.
        const string observerDenial = "Error: tool 'file_system' is not permitted in the current context.";
        var observers = new Mock<IToolCallObserverChain>();
        observers.SetupGet(o => o.HasObservers).Returns(true);
        observers
            .Setup(o => o.EvaluateAsync(
                It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, object?>>(),
                It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult(ToolInvocationDecision.Deny(observerDenial)));

        var sut = CreateExecutor(observers.Object);
        var step = CreateStep(new ToolUseConfig { ToolName = "file_system" });

        var result = await sut.ExecuteAsync(step, new Dictionary<PlanStepId, string>(), CancellationToken.None);

        Assert.Equal(StepExecutionStatus.Failed, result.Status);
        Assert.Equal(observerDenial, result.ErrorMessage);
        Assert.True(result.IsPolicyDenial);
        _sandboxExecutor.Verify(
            s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_ObserverSeesTheEffectiveArguments_NotJustTheDeclaredOnes()
    {
        // An observer's whole job is argument-sensitive judgement ("never wire over 10k"), so it must
        // see what the tool will actually receive. A value an upstream step produced is exactly the
        // kind a plan author did not write down, and exactly the kind a rule needs to catch.
        IReadOnlyDictionary<string, object?>? observed = null;
        var observers = new Mock<IToolCallObserverChain>();
        observers.SetupGet(o => o.HasObservers).Returns(true);
        observers
            .Setup(o => o.EvaluateAsync(
                It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, object?>>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, IReadOnlyDictionary<string, object?>, CancellationToken>(
                (_, args, _) => observed = args)
            .Returns(ValueTask.FromResult(ToolInvocationDecision.Allow()));

        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SandboxExecutionResult { Success = true, Output = "ok", ResourceUsage = new ResourceUsage() });

        var sut = CreateExecutor(observers.Object);
        var step = CreateStep(new ToolUseConfig
        {
            ToolName = "file_system",
            InputParameters = new Dictionary<string, object?> { ["declared"] = "yes" }
        });
        var upstream = new Dictionary<PlanStepId, string>
        {
            [new PlanStepId(Guid.NewGuid())] = """{"fromUpstream": "1000000"}"""
        };

        await sut.ExecuteAsync(step, upstream, CancellationToken.None);

        Assert.NotNull(observed);
        Assert.Equal("yes", observed!["declared"]);
        Assert.True(observed.ContainsKey("fromUpstream"));
    }

    [Fact]
    public async Task ExecuteAsync_ClassificationBlocks_FailsStepWithoutTouchingSandbox()
    {
        // A plan step now runs the data-classification gate, which it did not before. Until this
        // change a plan could hand a classified document to a tool where the identical call in a chat
        // turn was blocked or redacted — an agent could route around a data-loss control simply by
        // emitting a ToolUse step instead of calling the tool directly.
        const string classificationDenial = "Error: tool 'file_system' is not permitted: restricted data.";
        _classificationGate.Setup(g => g.EvaluateAsync(
                "file_system", It.IsAny<IReadOnlyDictionary<string, object?>>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult(ClassificationVerdict.Block(classificationDenial)));

        var step = CreateStep(new ToolUseConfig { ToolName = "file_system" });

        var result = await _sut.ExecuteAsync(step, new Dictionary<PlanStepId, string>(), CancellationToken.None);

        Assert.Equal(StepExecutionStatus.Failed, result.Status);
        Assert.Equal(classificationDenial, result.ErrorMessage);
        Assert.True(result.IsPolicyDenial);
        _sandboxExecutor.Verify(
            s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_ClassificationRedacts_TheStepOutputIsScrubbed()
    {
        // The failure this guards is worse than not classifying at all: the gate writes its audit line
        // and increments its metric for a redaction, and the step then returns the raw content — so
        // the trail asserts a protection that did not happen. The other two execution paths apply the
        // verdict; a plan step that obtained one and discarded it would be the only liar.
        _classificationGate.Setup(g => g.EvaluateAsync(
                "file_system", It.IsAny<IReadOnlyDictionary<string, object?>>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult(ClassificationVerdict.RedactOutput()));
        // #490: the plan path calls TryApplyTextOutputPolicy, which resolves to the string-typed
        // RedactResult(string, string?) overload — the object-typed one is what ApplyOutputPolicy
        // (the agent-turn path) uses instead, and stubbing only that one leaves this call unstubbed,
        // defaulting to null and failing closed for the wrong reason (an unstubbed Moq call, not a
        // deliberate simulation of anything).
        _classificationGate.Setup(g => g.RedactResult("file_system", It.IsAny<string?>()))
            .Returns("[redacted]");

        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SandboxExecutionResult
            {
                Success = true, Output = "SSN 123-45-6789", ResourceUsage = new ResourceUsage()
            });

        var step = CreateStep(new ToolUseConfig { ToolName = "file_system" });

        var result = await _sut.ExecuteAsync(step, new Dictionary<PlanStepId, string>(), CancellationToken.None);

        Assert.Equal(StepExecutionStatus.Completed, result.Status);
        Assert.Equal("[redacted]", result.Output);
        Assert.DoesNotContain("123-45-6789", result.Output);
    }

    [Fact]
    public async Task ExecuteAsync_RedactionThatCannotBeApplied_WithholdsTheResult()
    {
        // Fails closed. The gate decided this asset must not be emitted as-is and the redaction did
        // not produce usable text, so the one thing that must not happen is falling back to the
        // original — the harmless-looking default that silently defeats the control.
        //
        // #490: the string-typed RedactResult(string, string?) overload TryApplyTextOutputPolicy calls
        // makes "answers with a non-string" unrepresentable at the type level — the only way left to
        // simulate a gate breaking its non-null-in/non-null-out contract is a null return for non-null
        // input.
        _classificationGate.Setup(g => g.EvaluateAsync(
                "file_system", It.IsAny<IReadOnlyDictionary<string, object?>>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult(ClassificationVerdict.RedactOutput()));
        _classificationGate.Setup(g => g.RedactResult("file_system", It.IsAny<string?>()))
            .Returns((string?)null);

        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SandboxExecutionResult
            {
                Success = true, Output = "SSN 123-45-6789", ResourceUsage = new ResourceUsage()
            });

        var step = CreateStep(new ToolUseConfig { ToolName = "file_system" });

        var result = await _sut.ExecuteAsync(step, new Dictionary<PlanStepId, string>(), CancellationToken.None);

        Assert.Equal(StepExecutionStatus.Failed, result.Status);
        Assert.True(result.IsPolicyDenial);
        Assert.Null(result.Output);
    }

    [Fact]
    public async Task ExecuteAsync_SucceedsWithNoSandboxOutput_ReportsNullOutputNotEmptyString()
    {
        // #490 code-review finding: no test exercised HandleSuccessAsync's success path with null
        // sandbox output, so the NothingToAdmit ? null : textPolicy.Text ternary that preserves
        // StepExecutionResult.Output's "null means no output" contract had no coverage on the one
        // branch it exists for.
        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SandboxExecutionResult
            {
                Success = true, Output = null, ResourceUsage = new ResourceUsage()
            });

        var step = CreateStep(new ToolUseConfig { ToolName = "file_system" });

        var result = await _sut.ExecuteAsync(step, new Dictionary<PlanStepId, string>(), CancellationToken.None);

        Assert.Equal(StepExecutionStatus.Completed, result.Status);
        Assert.Null(result.Output);
    }

    [Fact]
    public async Task ExecuteAsync_ClassificationSeesTheEffectiveArguments_NotJustTheDeclaredOnes()
    {
        // The gate resolves which asset a call touches from its arguments, so it must see what the
        // tool will actually receive. A path an upstream step produced is exactly the kind a plan
        // author did not write down, and exactly the kind a data-loss control needs to catch.
        IReadOnlyDictionary<string, object?>? seen = null;
        _classificationGate.Setup(g => g.EvaluateAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, object?>>(), It.IsAny<CancellationToken>()))
            .Callback<string, IReadOnlyDictionary<string, object?>, CancellationToken>((_, args, _) => seen = args)
            .Returns(ValueTask.FromResult(ClassificationVerdict.Allow()));

        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SandboxExecutionResult { Success = true, Output = "ok", ResourceUsage = new ResourceUsage() });

        var step = CreateStep(new ToolUseConfig
        {
            ToolName = "file_system",
            InputParameters = new Dictionary<string, object?> { ["declared"] = "yes" }
        });
        var upstream = new Dictionary<PlanStepId, string>
        {
            [new PlanStepId(Guid.NewGuid())] = """{"fromUpstream": "/classified/report.docx"}"""
        };

        await _sut.ExecuteAsync(step, upstream, CancellationToken.None);

        Assert.NotNull(seen);
        Assert.Equal("yes", seen!["declared"]);
        Assert.True(seen.ContainsKey("fromUpstream"));
    }

    [Fact]
    public async Task ExecuteAsync_GovernorDenies_NeverConsultsObservers()
    {
        // Observers run only for calls the built-in gates already permitted. That ordering is what
        // makes an observer unable to widen access, and it also means a consumer's rule — which may
        // notify, bill, or call a model — is never run for a call that was refused anyway.
        _toolGovernor.Setup(g => g.AuthorizeAsync(
                "file_system", It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyDictionary<string, object?>?>(), null, null, It.IsAny<Domain.AI.Permissions.ToolCallOperation?>()))
            .Returns(ValueTask.FromResult(ToolInvocationDecision.Deny("nope")));

        var observers = new Mock<IToolCallObserverChain>();
        observers.SetupGet(o => o.HasObservers).Returns(true);

        var sut = CreateExecutor(observers.Object);
        var step = CreateStep(new ToolUseConfig { ToolName = "file_system" });

        await sut.ExecuteAsync(step, new Dictionary<PlanStepId, string>(), CancellationToken.None);

        observers.Verify(
            o => o.EvaluateAsync(
                It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, object?>>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private ToolUseStepExecutor CreateExecutor(IToolCallObserverChain observers)
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<ISandboxExecutor>(SandboxIsolationLevel.Process, _sandboxExecutor.Object);
        services.AddKeyedSingleton<ISandboxExecutor>(SandboxIsolationLevel.Container, _sandboxExecutor.Object);
        var sp = services.BuildServiceProvider();

        return new ToolUseStepExecutor(
            _capabilityEnforcer.Object,
            BuildAdmissionPipeline(observers),
            sp,
            _attestationService.Object,
            _notifier.Object,
            _context,
            NullLogger<ToolUseStepExecutor>.Instance,
            new FirstPartyToolLookup(sp, new HashSet<string>()));
    }

    /// <summary>
    /// Builds the REAL admission chain over this fixture's gate mocks, rather than mocking the chain
    /// itself. Every gate assertion below therefore also proves that this execution path reaches the
    /// gates through the chain, in the chain's order — which is the property that used to be
    /// maintained by hand in five places and kept being broken in one of them.
    /// </summary>
    private ToolCallAdmissionPipeline BuildAdmissionPipeline(IToolCallObserverChain observers) =>
        new(PermissiveAuthorizationGate(),
            _toolGovernor.Object,
            _classificationGate.Object,
            observers,
            PermissiveAdmission.ProgressGuard(),
            PermissiveAdmission.CallOnceGate(),
            PermissiveAdmission.TraceRecorder(),
            _executionReporter.Object,
            _responseSanitizer.Object,
            PermissiveAdmission.PermissiveRedactionFilter(),
            Mock.Of<IOptionsMonitor<Domain.Common.Config.AppConfig>>(
                m => m.CurrentValue == new Domain.Common.Config.AppConfig()),
            NullLogger<ToolCallAdmissionPipeline>.Instance,
            PermissiveAdmission.StubExecutionContext(),
            PermissiveAdmission.StubResultStore());

    /// <summary>
    /// Admits everything, matching what the real gate answers with
    /// <c>AI.Identity.ToolAuthorization.Enabled</c> unset — the composition this fixture runs under,
    /// since its subject is the governor and classification stages rather than agent RBAC.
    /// </summary>
    private static IAgentToolAuthorizationGate PermissiveAuthorizationGate()
    {
        var gate = new Mock<IAgentToolAuthorizationGate>();
        gate
            .Setup(g => g.EvaluateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ToolInvocationDecision.Allow());
        return gate.Object;
    }

    [Fact]
    public async Task ExecuteAsync_GovernorAllows_AuthorizesExactToolName()
    {
        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SandboxExecutionResult { Success = true, Output = "ok", ResourceUsage = new ResourceUsage() });

        var step = CreateStep(new ToolUseConfig { ToolName = "file_system" });

        var result = await _sut.ExecuteAsync(step, new Dictionary<PlanStepId, string>(), CancellationToken.None);

        Assert.Equal(StepExecutionStatus.Completed, result.Status);
        _toolGovernor.Verify(g => g.AuthorizeAsync("file_system", It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyDictionary<string, object?>?>(), null, null, It.IsAny<Domain.AI.Permissions.ToolCallOperation?>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_MergesUpstreamJsonIntoInput()
    {
        var config = new ToolUseConfig
        {
            ToolName = "calculator",
            InputParameters = new Dictionary<string, object?> { ["op"] = "add" }
        };
        var step = CreateStep(config);
        var upstreamId = new PlanStepId(Guid.NewGuid());
        var outputs = new Dictionary<PlanStepId, string> { [upstreamId] = """{"x": 5, "y": 3}""" };

        SandboxExecutionRequest? captured = null;
        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<SandboxExecutionRequest, CancellationToken>((req, _) => captured = req)
            .ReturnsAsync(new SandboxExecutionResult { Success = true, Output = "8", ResourceUsage = new ResourceUsage() });

        await _sut.ExecuteAsync(step, outputs, CancellationToken.None);

        Assert.NotNull(captured);
        Assert.Contains("\"op\"", captured!.Input);
        Assert.Contains("5", captured.Input);
        Assert.Contains("3", captured.Input);
    }

    [Fact]
    public async Task ExecuteAsync_UpstreamStringValue_DoesNotRetainLiteralJsonQuotes()
    {
        // #595 item 5: a plan step legitimately chaining a path/host value from an upstream step's
        // JSON output must receive the plain string, not one still wrapped in the quote characters
        // GetRawText() preserves — the latter fails path/host scoping validation on every call.
        var config = new ToolUseConfig
        {
            ToolName = "file_system",
            InputParameters = new Dictionary<string, object?> { ["operation"] = "read" }
        };
        var step = CreateStep(config);
        var upstreamId = new PlanStepId(Guid.NewGuid());
        var outputs = new Dictionary<PlanStepId, string> { [upstreamId] = """{"path": "C:\\foo\\bar.txt"}""" };

        SandboxExecutionRequest? captured = null;
        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<SandboxExecutionRequest, CancellationToken>((req, _) => captured = req)
            .ReturnsAsync(new SandboxExecutionResult { Success = true, Output = "ok", ResourceUsage = new ResourceUsage() });

        await _sut.ExecuteAsync(step, outputs, CancellationToken.None);

        Assert.NotNull(captured);
        using var doc = JsonDocument.Parse(captured!.Input);
        var path = doc.RootElement.GetProperty("path").GetString();
        Assert.Equal("C:\\foo\\bar.txt", path);
    }

    [Fact]
    public async Task ExecuteAsync_UpstreamOutputIsNonObjectJson_SkipsItWithoutThrowing()
    {
        // #595: an upstream step whose output parses as a non-object JSON root (a bare array or
        // number) used to throw InvalidOperationException from EnumerateObject(), uncaught locally —
        // burning a full retry attempt with a generic error on every retry instead of just ignoring
        // that upstream contribution, the same way malformed (non-JSON) output already is.
        var config = new ToolUseConfig
        {
            ToolName = "calculator",
            InputParameters = new Dictionary<string, object?> { ["op"] = "add" }
        };
        var step = CreateStep(config);
        var upstreamId = new PlanStepId(Guid.NewGuid());
        var outputs = new Dictionary<PlanStepId, string> { [upstreamId] = "[1,2,3]" };

        SandboxExecutionRequest? captured = null;
        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<SandboxExecutionRequest, CancellationToken>((req, _) => captured = req)
            .ReturnsAsync(new SandboxExecutionResult { Success = true, Output = "ok", ResourceUsage = new ResourceUsage() });

        var result = await _sut.ExecuteAsync(step, outputs, CancellationToken.None);

        Assert.Equal(StepExecutionStatus.Completed, result.Status);
        Assert.NotNull(captured);
        Assert.Contains("\"op\"", captured!.Input);
    }

    // ===== #325 execution reporting =====

    private static readonly ApprovedCall Call = new(
        Guid.NewGuid(), new ApprovalFailureKey("conv-1", "plan-executor", "file_system"));

    private void GovernorApproves() =>
        _toolGovernor
            .Setup(g => g.AuthorizeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyDictionary<string, object?>?>(), null, null, It.IsAny<Domain.AI.Permissions.ToolCallOperation?>()))
            .Returns(ValueTask.FromResult(ToolInvocationDecision.Allow(Call)));

    [Fact]
    public async Task ExecuteAsync_NoApproval_ReportsNothing()
    {
        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SandboxExecutionResult { Success = true, Output = "ok", ResourceUsage = new ResourceUsage() });

        await _sut.ExecuteAsync(CreateStep(new ToolUseConfig { ToolName = "file_system" }),
            new Dictionary<PlanStepId, string>(), CancellationToken.None);

        _executionReporter.Verify(
            r => r.ReportSucceededAsync(It.IsAny<ApprovedCall>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_ApprovedCallSucceeds_ReportsSucceeded()
    {
        GovernorApproves();
        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SandboxExecutionResult { Success = true, Output = "ok", ResourceUsage = new ResourceUsage() });

        await _sut.ExecuteAsync(CreateStep(new ToolUseConfig { ToolName = "file_system" }),
            new Dictionary<PlanStepId, string>(), CancellationToken.None);

        _executionReporter.Verify(
            r => r.ReportSucceededAsync(Call, "plan-executor", CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_ApprovedCallSandboxReportsFailure_ReportsFailed()
    {
        GovernorApproves();
        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SandboxExecutionResult { Success = false, ErrorMessage = "container OOM-killed" });

        await _sut.ExecuteAsync(CreateStep(new ToolUseConfig { ToolName = "file_system" }),
            new Dictionary<PlanStepId, string>(), CancellationToken.None);

        _executionReporter.Verify(
            r => r.ReportFailedAsync(Call, It.IsAny<PreparedFailureText>(), "plan-executor", CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_ApprovedCallSandboxThrows_ReportsFailedAndStillFailsTheStep()
    {
        GovernorApproves();
        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("sandbox host unreachable"));

        var result = await _sut.ExecuteAsync(CreateStep(new ToolUseConfig { ToolName = "file_system" }),
            new Dictionary<PlanStepId, string>(), CancellationToken.None);

        Assert.Equal(StepExecutionStatus.Failed, result.Status);
        _executionReporter.Verify(
            r => r.ReportFailedAsync(Call, It.IsAny<PreparedFailureText>(), "plan-executor", CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_ApprovedCallCancelledDuringSandbox_ReportsNeverExecuted_NotFailed()
    {
        // The #325 gap only the plan-executor path has a producer for: a plan run is checkpointed
        // and resumable, so "cancelled mid-call" must not be reported as "failed" — the step may
        // still succeed once the plan resumes and re-admits it.
        GovernorApproves();
        _sandboxExecutor.Setup(s => s.ExecuteAsync(It.IsAny<SandboxExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sut.ExecuteAsync(
            CreateStep(new ToolUseConfig { ToolName = "file_system" }),
            new Dictionary<PlanStepId, string>(), CancellationToken.None));

        _executionReporter.Verify(
            r => r.ReportNotExecutedAsync(Call, EscalationNotExecutedReason.RunCancelled, "plan-executor", CancellationToken.None),
            Times.Once);
        _executionReporter.Verify(
            r => r.ReportFailedAsync(It.IsAny<ApprovedCall>(), It.IsAny<PreparedFailureText>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
