using Application.AI.Common.Helpers;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Interfaces.MetaHarness;
using Application.AI.Common.Interfaces.Traces;
using Application.AI.Common.Services.Governance;
using Application.AI.Common.Skills;
using Domain.AI.Agents;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using Domain.Common.Config.MetaHarness;
using Domain.Common.MetaHarness;
using Infrastructure.AI.MetaHarness;
using Infrastructure.AI.Security;
using Infrastructure.AI.Skills;
using Infrastructure.AI.Tests.Helpers;
using Infrastructure.AI.Tests.Planner.StepExecutors;
using Infrastructure.AI.Traces;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests.MetaHarness;

/// <summary>
/// Tests for AgentEvaluationService scoring, grading, tracing, and parallelism.
/// Uses TestableAIAgent to control agent output without external LLM dependencies.
/// </summary>
public partial class AgentEvaluationServiceTests : IAsyncDisposable
{
    private readonly Mock<IAgentFactory> _agentFactoryMock = new();
    private readonly string _traceRoot = Path.Combine(Path.GetTempPath(), $"eval-tests-{Guid.NewGuid():N}");

    // #618's constructor additions: scanning disabled means IMcpSecurityScanner is never invoked
    // (ManifestSecurityGate.ScanOrRefuse short-circuits on policy.EnableMcpSecurity == false), so a
    // strict never-setup mock proves that in every test using this fixture, not just the ones that
    // exercise #618 directly. A real CurrentSkillAccessor and EgressManifestValidator are used
    // rather than mocked — both are simple, dependency-free, and exercising the genuine ambient/
    // validation behavior costs nothing here.
    private static IOptionsMonitor<AIConfig> DisabledScanningConfig() =>
        Mock.Of<IOptionsMonitor<AIConfig>>(m =>
            m.CurrentValue == new AIConfig { Governance = new GovernanceConfig { EnableMcpSecurity = false } });

    private AgentEvaluationService BuildSut(
        MetaHarnessConfig? config = null, ILogger<AgentEvaluationService>? logger = null)
    {
        var cfg = config ?? new MetaHarnessConfig { TraceDirectoryRoot = _traceRoot };
        var opts = Mock.Of<IOptionsMonitor<MetaHarnessConfig>>(m => m.CurrentValue == cfg);
        var traceStore = BuildTraceStore(cfg.TraceDirectoryRoot);
        return new AgentEvaluationService(opts, traceStore, _agentFactoryMock.Object,
            ScopeFactory(), PermissiveAdmission.PermissiveSanitizer(),
            new CurrentSkillAccessor(), Mock.Of<IMcpSecurityScanner>(MockBehavior.Strict),
            DisabledScanningConfig(), new EgressManifestValidator(),
            NullLoggerFactory.Instance, logger ?? NullLogger<AgentEvaluationService>.Instance);
    }

    /// <summary>
    /// The scope factory each eval task opens its governed child scope from (#687): a real container whose
    /// scopes each hand out their own execution context and their own admission chain, as production's do.
    /// </summary>
    /// <param name="pipeline">Builds the chain a scope resolves; defaults to a permissive real one.</param>
    private static IServiceScopeFactory ScopeFactory(Func<IToolCallAdmissionPipeline>? pipeline = null) =>
        new ServiceCollection()
            .AddScoped<Application.AI.Common.Interfaces.Agent.IAgentExecutionContext, Application.AI.Common.Services.Agent.AgentExecutionContext>()
            .AddScoped(_ => (pipeline ?? PermissiveAdmission.Pipeline)())
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();

    private IExecutionTraceStore BuildTraceStore(string traceRoot)
    {
        var appCfg = new AppConfig
        {
            MetaHarness = new MetaHarnessConfig { TraceDirectoryRoot = traceRoot }
        };
        var appOpts = Mock.Of<IOptionsMonitor<AppConfig>>(m => m.CurrentValue == appCfg);
        var redactor = new PatternSecretRedactor(
            Mock.Of<IOptionsMonitor<MetaHarnessConfig>>(m => m.CurrentValue == new MetaHarnessConfig()));
        return new FileSystemExecutionTraceStore(appOpts, redactor,
            NullLogger<FileSystemExecutionTraceStore>.Instance);
    }

    private static HarnessCandidate BuildCandidate(
        Guid? optRunId = null,
        string systemPrompt = "You are a helpful assistant.",
        Dictionary<string, string>? skillFiles = null) =>
        new()
        {
            CandidateId = Guid.NewGuid(),
            OptimizationRunId = optRunId ?? Guid.NewGuid(),
            Iteration = 0,
            CreatedAt = DateTimeOffset.UtcNow,
            Status = HarnessCandidateStatus.Proposed,
            Snapshot = new HarnessSnapshot
            {
                SkillFileSnapshots = skillFiles ?? new Dictionary<string, string>(),
                SystemPromptSnapshot = systemPrompt,
                ConfigSnapshot = new Dictionary<string, string>(),
                SnapshotManifest = []
            }
        };

    private static EvalTask BuildTask(string taskId, string prompt, string? pattern = null) =>
        new()
        {
            TaskId = taskId,
            Description = taskId,
            InputPrompt = prompt,
            ExpectedOutputPattern = pattern
        };

    /// <summary>All tasks match their expected output patterns. PassRate should equal 1.0.</summary>
    [Fact]
    public async Task EvaluateAsync_AllTasksPass_ReturnsPassRateOne()
    {
        _agentFactoryMock
            .Setup(f => f.CreateAgentAsync(It.IsAny<AgentExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TestableAIAgent("The answer is 42"));

        var sut = BuildSut();
        var candidate = BuildCandidate();
        var tasks = new[]
        {
            BuildTask("t1", "question 1", pattern: "answer"),
            BuildTask("t2", "question 2", pattern: "42")
        };

        var result = await sut.EvaluateAsync(candidate, tasks);

        Assert.Equal(1.0, result.PassRate);
        Assert.All(result.PerExampleResults, r => Assert.True(r.Passed));
    }

    /// <summary>
    /// CI's correctness-review finding: <c>_admissionPipeline</c> is a single scoped instance shared
    /// across every eval task and candidate run in this scope, but it was armed via
    /// <c>ToolAdmissionAccessor.Begin</c> without ever being reset first — unlike
    /// <c>DirectToolInvoker.ArmGovernance</c>, which resets before every arm. Without a reset, loop-
    /// detection and call-once state from one task would leak into the next task run in the same scope.
    /// This proves <c>Reset()</c> is called once per task.
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_MultipleTasks_ArmsAFreshResetPipelinePerTask()
    {
        _agentFactoryMock
            .Setup(f => f.CreateAgentAsync(It.IsAny<AgentExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TestableAIAgent("The answer is 42"));

        var pipelines = new List<Mock<IToolCallAdmissionPipeline>>();
        var scopeFactory = ScopeFactory(() =>
        {
            var pipeline = new Mock<IToolCallAdmissionPipeline>();
            pipelines.Add(pipeline);
            return pipeline.Object;
        });
        var cfg = new MetaHarnessConfig { TraceDirectoryRoot = _traceRoot };
        var opts = Mock.Of<IOptionsMonitor<MetaHarnessConfig>>(m => m.CurrentValue == cfg);
        var sut = new AgentEvaluationService(
            opts, BuildTraceStore(cfg.TraceDirectoryRoot), _agentFactoryMock.Object,
            scopeFactory, PermissiveAdmission.PermissiveSanitizer(),
            new CurrentSkillAccessor(), Mock.Of<IMcpSecurityScanner>(MockBehavior.Strict),
            DisabledScanningConfig(), new EgressManifestValidator(),
            NullLoggerFactory.Instance, NullLogger<AgentEvaluationService>.Instance);

        var candidate = BuildCandidate();
        var tasks = new[]
        {
            BuildTask("t1", "question 1", pattern: "answer"),
            BuildTask("t2", "question 2", pattern: "42")
        };

        await sut.EvaluateAsync(candidate, tasks);

        // One chain per task, each reset exactly once before its run.
        Assert.Equal(tasks.Length, pipelines.Count);
        foreach (var pipeline in pipelines)
            pipeline.Verify(p => p.Reset(), Times.Once);
    }

    /// <summary>No tasks match their expected output patterns. PassRate should equal 0.0.</summary>
    [Fact]
    public async Task EvaluateAsync_AllTasksFail_ReturnsPassRateZero()
    {
        _agentFactoryMock
            .Setup(f => f.CreateAgentAsync(It.IsAny<AgentExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TestableAIAgent("completely unrelated output"));

        var sut = BuildSut();
        var candidate = BuildCandidate();
        var tasks = new[]
        {
            BuildTask("t1", "question 1", pattern: "^expected answer$"),
            BuildTask("t2", "question 2", pattern: "^also expected$")
        };

        var result = await sut.EvaluateAsync(candidate, tasks);

        Assert.Equal(0.0, result.PassRate);
        Assert.All(result.PerExampleResults, r => Assert.False(r.Passed));
    }

    /// <summary>
    /// Catastrophic backtracking regex triggers RegexMatchTimeoutException.
    /// Task must be recorded as Passed=false with FailureReason="regex_timeout".
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_RegexTimeout_CountsAsFailNotError()
    {
        // Catastrophic backtracking: ^(a+)+$ on a long "aaaa...b" string reliably triggers timeout
        const string catastrophicPattern = "^(a+)+$";
        var longInput = new string('a', 30) + "b";

        _agentFactoryMock
            .Setup(f => f.CreateAgentAsync(It.IsAny<AgentExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TestableAIAgent(longInput));

        var sut = BuildSut();
        var candidate = BuildCandidate();
        var tasks = new[] { BuildTask("timeout-task", "any prompt", pattern: catastrophicPattern) };

        var result = await sut.EvaluateAsync(candidate, tasks);

        Assert.Equal(0.0, result.PassRate);
        var taskResult = Assert.Single(result.PerExampleResults);
        Assert.False(taskResult.Passed);
        Assert.Equal("regex_timeout", taskResult.FailureReason);
    }

    /// <summary>
    /// After evaluation, trace directory must exist under:
    ///   optimizations/{optRunId}/candidates/{candidateId}/eval/{taskId}/{executionRunId}/
    /// Verify that manifest.json exists in that path.
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_WritesTraceUnderCandidateEvalDirectory()
    {
        var optRunId = Guid.NewGuid();
        _agentFactoryMock
            .Setup(f => f.CreateAgentAsync(It.IsAny<AgentExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TestableAIAgent("trace output"));

        var sut = BuildSut();
        var candidate = BuildCandidate(optRunId: optRunId);
        var tasks = new[] { BuildTask("trace-task", "prompt", pattern: null) };

        var result = await sut.EvaluateAsync(candidate, tasks);

        Assert.Equal(1.0, result.PassRate);

        // Verify trace directory structure
        var expectedCandidateDir = Path.Combine(
            _traceRoot, "optimizations",
            optRunId.ToString("D").ToLowerInvariant(),
            "candidates",
            candidate.CandidateId.ToString("D").ToLowerInvariant(),
            "eval", "trace-task");

        Assert.True(Directory.Exists(expectedCandidateDir),
            $"Eval directory not found: {expectedCandidateDir}");

        // At least one execution run directory with manifest.json
        var runDirs = Directory.GetDirectories(expectedCandidateDir);
        Assert.NotEmpty(runDirs);
        Assert.Contains(runDirs, d => File.Exists(Path.Combine(d, "manifest.json")));
    }

    /// <summary>
    /// With MaxEvalParallelism=2 and 4 tasks, exactly two tasks must be in flight at the peak. Each agent
    /// call holds its slot until the test releases it, and the test releases nothing until two calls are
    /// in flight, so how fast the machine is cannot change the answer. Holding each call for a fixed
    /// 50 ms instead (#970, #1055) failed on busy CI runners: the second task started after the first had
    /// finished. The second agent here is deliberately slow to create, as on a busy runner. Peak == 2
    /// proves the service is neither sequential (a sequential one never reaches two, and the wait for it
    /// gives up) nor uncapped (an uncapped one starts the third and fourth tasks while the others are held).
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_WithParallelism2_RunsTasksConcurrently()
    {
        var current = 0;
        var peak = 0;
        var peakLock = new object();
        var created = 0;
        var twoInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _agentFactoryMock
            .Setup(f => f.CreateAgentAsync(It.IsAny<AgentExecutionContext>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (Interlocked.Increment(ref created) == 2)
                    await Task.Delay(TimeSpan.FromMilliseconds(300));
                return (AIAgent)new TestableAIAgent(async (_, ct) =>
                {
                    var inFlight = Interlocked.Increment(ref current);
                    lock (peakLock) { peak = Math.Max(peak, inFlight); }
                    try
                    {
                        if (inFlight >= 2)
                            twoInFlight.TrySetResult();
                        await release.Task.WaitAsync(ct);
                        return new AgentResponse(new ChatMessage(ChatRole.Assistant, "ok"));
                    }
                    finally
                    {
                        Interlocked.Decrement(ref current);
                    }
                });
            });

        var sut = BuildSut(new MetaHarnessConfig { MaxEvalParallelism = 2, TraceDirectoryRoot = _traceRoot });
        var tasks = Enumerable.Range(1, 4)
            .Select(i => BuildTask($"t{i}", $"prompt {i}", pattern: null))
            .ToArray();

        var run = sut.EvaluateAsync(BuildCandidate(), tasks);
        var reachedTwo = await Task.WhenAny(twoInFlight.Task, Task.Delay(TimeSpan.FromSeconds(10))) == twoInFlight.Task;
        if (reachedTwo)
        {
            // Time for an uncapped service to start a third task while the first two are held. A correct
            // service never does, however long this is, so a slow machine cannot fail the test here.
            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }
        release.SetResult();
        var result = await run;

        Assert.True(reachedTwo, "Two tasks were never in flight together: the service ran them one at a time.");
        Assert.Equal(1.0, result.PassRate);
        Assert.Equal(2, peak);
    }

    /// <summary>
    /// #687: each concurrent eval task runs under its OWN admission chain. The chain holds loop-detection
    /// and call-once state that <c>Reset()</c> wipes, so one chain shared by every task meant a task
    /// starting while a sibling was mid-run wiped the sibling's state. Both agents wait at a barrier so the
    /// two runs are provably in flight together, then record the chain they were published.
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_ConcurrentTasks_EachRunUnderItsOwnAdmissionPipeline()
    {
        var observed = new System.Collections.Concurrent.ConcurrentBag<IToolCallAdmissionPipeline?>();
        using var barrier = new Barrier(2);

        _agentFactoryMock
            .Setup(f => f.CreateAgentAsync(It.IsAny<AgentExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new TestableAIAgent((_, _) =>
            {
                observed.Add(ToolAdmissionAccessor.Current);
                barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                return Task.FromResult(new AgentResponse(new ChatMessage(ChatRole.Assistant, "ok")));
            }));

        var sut = BuildSut(new MetaHarnessConfig { MaxEvalParallelism = 2, TraceDirectoryRoot = _traceRoot });
        var tasks = new[] { BuildTask("t1", "p1", pattern: null), BuildTask("t2", "p2", pattern: null) };

        var result = await sut.EvaluateAsync(BuildCandidate(), tasks);

        Assert.Equal(1.0, result.PassRate);
        Assert.Equal(2, observed.Count);
        Assert.All(observed, p => Assert.NotNull(p));
        Assert.Equal(2, observed.Distinct().Count());
    }

    // ── #618 candidate skill materialization tests: see the AgentEvaluationServiceTests
    // .SkillMaterialization.cs partial (split out to keep both files under the line-count
    // guideline — caught by CI's grader gate) ──────────

    // ── Token cost: the second thing evaluation reports (issue #267) ──────────

    /// <summary>
    /// The provider's own billed figure is what a cost comparison should use, so it must reach the result.
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_ProviderReportsUsage_ReportsThatCostRatherThanZero()
    {
        _agentFactoryMock
            .Setup(f => f.CreateAgentAsync(It.IsAny<AgentExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TestableAIAgent(_ => new AgentResponse(
                new ChatMessage(ChatRole.Assistant, "the answer is 42"))
            {
                Usage = new UsageDetails { InputTokenCount = 900, OutputTokenCount = 100, TotalTokenCount = 1000 }
            }));

        var sut = BuildSut();
        var tasks = new[] { BuildTask("t1", "question 1"), BuildTask("t2", "question 2") };

        var result = await sut.EvaluateAsync(BuildCandidate(), tasks);

        // Cost feeds candidate selection. Pinned to zero, an agent that burned three times the context
        // scored as identically cheap to one that did not, so the cheaper agent could never win.
        Assert.Equal(2000L, result.TotalTokenCost);
        Assert.All(result.PerExampleResults, r => Assert.Equal(1000L, r.TokenCost));
    }

    /// <summary>
    /// Providers that report no usage — the echo client used offline among them — must still yield a
    /// comparable figure rather than falling back to the zero this issue exists to remove.
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_ProviderReportsNoUsage_EstimatesRatherThanReportingZero()
    {
        const string prompt = "a question long enough to estimate above zero tokens";
        const string answer = "an answer long enough to estimate above zero tokens";

        _agentFactoryMock
            .Setup(f => f.CreateAgentAsync(It.IsAny<AgentExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TestableAIAgent(answer));

        var sut = BuildSut();
        var result = await sut.EvaluateAsync(BuildCandidate(), [BuildTask("t1", prompt)]);

        var expected = TokenEstimationHelper.EstimateTokens(prompt)
            + TokenEstimationHelper.EstimateTokens(answer);

        // Control on the control: an estimate that happened to be zero would make this assertion vacuous.
        Assert.True(expected > 0);
        Assert.Equal(expected, Assert.Single(result.PerExampleResults).TokenCost);
    }

    /// <summary>
    /// A task that threw has no response to read usage from, and the throw may have come before anything
    /// reached the provider or after a full turn was billed. Zero is recorded as a genuine unknown, and
    /// this pins that as a decision rather than leaving it to look like the defect that was just fixed.
    /// </summary>
    [Fact]
    public async Task EvaluateAsync_TaskThrew_ReportsZeroBecauseTheCostIsUnknowable()
    {
        _agentFactoryMock
            .Setup(f => f.CreateAgentAsync(It.IsAny<AgentExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestableAIAgent.Throwing(new InvalidOperationException("provider exploded")));

        var sut = BuildSut();
        var result = await sut.EvaluateAsync(BuildCandidate(), [BuildTask("t1", "question")]);

        var taskResult = Assert.Single(result.PerExampleResults);
        Assert.False(taskResult.Passed);
        Assert.Equal(0L, taskResult.TokenCost);
    }

    public async ValueTask DisposeAsync()
    {
        if (Directory.Exists(_traceRoot))
        {
            try { Directory.Delete(_traceRoot, recursive: true); }
            catch { /* best effort cleanup */ }
        }
        await ValueTask.CompletedTask;
    }
}
