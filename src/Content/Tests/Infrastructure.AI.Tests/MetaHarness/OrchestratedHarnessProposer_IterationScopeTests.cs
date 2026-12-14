using System.Collections.Concurrent;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Agent;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Interfaces.MetaHarness;
using Application.AI.Common.Services.Agent;
using Application.Core.CQRS.Agents.RunOrchestratedTask;
using Application.Core.CQRS.MetaHarness;
using Domain.AI.Governance;
using Domain.AI.Skills;
using Domain.Common.Config.MetaHarness;
using Domain.Common.MetaHarness;
using Infrastructure.AI.MetaHarness;
using Infrastructure.AI.Tests.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Tests.Common;
using Xunit;

namespace Infrastructure.AI.Tests.MetaHarness;

/// <summary>
/// The optimizer resolves one <see cref="IHarnessProposer"/> per optimization run and calls it once per
/// iteration (#1132). These tests run that shape against the real DI lifetimes: the scoped
/// <see cref="AgentExecutionContext"/>, the real <see cref="OrchestratedHarnessProposer"/>, MediatR and the real
/// <see cref="RunOrchestratedTaskCommandHandler"/>.
/// </summary>
/// <remarks>
/// Only the agent factory is faked. That cannot hide the defect under test: the handler binds the execution
/// context (<c>ArmRequestScope</c>) before it asks the factory for the orchestrator. No pipeline behavior is
/// registered; none binds the context for this command, which is not an <c>IAgentScopedRequest</c>.
/// </remarks>
public sealed class OrchestratedHarnessProposer_IterationScopeTests
{
    private const string ValidProposal = """
        {
          "reasoning": "Tighten the skill.",
          "proposed_skill_changes": { "skills/a/SKILL.md": "# Better" },
          "proposed_config_changes": {},
          "proposed_system_prompt_change": null
        }
        """;

    private readonly RecordingLoggerProvider _logs = new();

    [Fact]
    public async Task ProposeAsync_SecondIterationInOneRunScope_ReturnsAProposal()
    {
        await using var provider = BuildProvider();
        await using var runScope = provider.CreateAsyncScope();
        var proposer = runScope.ServiceProvider.GetRequiredService<IHarnessProposer>();
        await proposer.ProposeAsync(Context(iteration: 1), CancellationToken.None);

        var second = await proposer.ProposeAsync(Context(iteration: 2), CancellationToken.None);

        Assert.Equal("Tighten the skill.", second.Reasoning);
    }

    [Fact]
    public async Task ProposeAsync_SecondIterationInOneRunScope_LogsNoException()
    {
        await using var provider = BuildProvider();
        await using var runScope = provider.CreateAsyncScope();
        var proposer = runScope.ServiceProvider.GetRequiredService<IHarnessProposer>();
        await proposer.ProposeAsync(Context(iteration: 1), CancellationToken.None);

        try { await proposer.ProposeAsync(Context(iteration: 2), CancellationToken.None); }
        catch (Exception) { /* the assertion below names the cause */ }

        Assert.Empty(_logs.Exceptions);
    }

    /// <summary>
    /// The issue's acceptance: an optimization run of two iterations, with the real proposer resolved once
    /// from the run's scope as production does, produces a real candidate on both, not a failed one.
    /// Storage, scoring and the regression suite are fakes; the proposer path is the one above.
    /// </summary>
    [Fact]
    public async Task Handle_TwoIterationsInOneRunScope_SavesNoFailedCandidate()
    {
        var runDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var config = new MetaHarnessConfig
        {
            TraceDirectoryRoot = runDirectory,
            EvalTasksPath = Path.Combine(runDirectory, "eval-tasks"),
            ScoreImprovementThreshold = 0.01,
            MaxRunsToKeep = 0,
            ConsecutiveNoImprovementLimit = 0,
        };
        Directory.CreateDirectory(config.EvalTasksPath);
        File.WriteAllText(
            Path.Combine(config.EvalTasksPath, "task-1.json"),
            """{ "TaskId": "task-1", "Description": "d", "InputPrompt": "p", "Tags": [] }""");
        try
        {
            await using var provider = BuildProvider();
            await using var runScope = provider.CreateAsyncScope();
            var saved = new List<HarnessCandidate>();
            var handler = BuildOptimizationHandler(
                config, saved, runScope.ServiceProvider.GetRequiredService<IHarnessProposer>());

            var result = await handler.Handle(
                new RunHarnessOptimizationCommand { OptimizationRunId = Guid.NewGuid(), MaxIterations = 2 },
                CancellationToken.None);

            Assert.Equal(2, result.IterationCount);
            Assert.DoesNotContain(saved, c => c.Status == HarnessCandidateStatus.Failed);
        }
        finally
        {
            Directory.Delete(runDirectory, recursive: true);
        }
    }

    private static RunHarnessOptimizationCommandHandler BuildOptimizationHandler(
        MetaHarnessConfig config, List<HarnessCandidate> saved, IHarnessProposer proposer)
    {
        var repository = new Mock<IHarnessCandidateRepository>();
        repository
            .Setup(r => r.SaveAsync(It.IsAny<HarnessCandidate>(), It.IsAny<CancellationToken>()))
            .Callback<HarnessCandidate, CancellationToken>((c, _) => saved.Add(c))
            .Returns(Task.CompletedTask);
        repository
            .Setup(r => r.ListAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var evaluator = new Mock<IEvaluationService>();
        evaluator
            .Setup(e => e.EvaluateAsync(
                It.IsAny<HarnessCandidate>(), It.IsAny<IReadOnlyList<EvalTask>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((HarnessCandidate c, IReadOnlyList<EvalTask> _, CancellationToken _) =>
                new EvaluationResult(c.CandidateId, 0.5, 100, []));
        var snapshots = new Mock<ISnapshotBuilder>();
        snapshots
            .Setup(s => s.BuildAsync(
                It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(EmptySnapshot());
        var regression = new Mock<IRegressionSuiteService>();
        regression
            .Setup(r => r.LoadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegressionSuite { TaskIds = [], Threshold = 0.8, LastUpdatedAt = DateTimeOffset.UtcNow });
        regression
            .Setup(r => r.Check(It.IsAny<RegressionSuite>(), It.IsAny<EvaluationResult>()))
            .Returns(new RegressionCheckResult { Passed = true, PassRate = 1.0, FailedTaskIds = [] });
        regression
            .Setup(r => r.PromoteAsync(
                It.IsAny<RegressionSuite>(), It.IsAny<EvaluationResult>(),
                It.IsAny<EvaluationResult?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RegressionSuite s, EvaluationResult _, EvaluationResult? _, string _, CancellationToken _) => s);
        var options = new Mock<IOptionsMonitor<MetaHarnessConfig>>();
        options.Setup(o => o.CurrentValue).Returns(config);

        return new RunHarnessOptimizationCommandHandler(
            proposer, evaluator.Object, repository.Object, snapshots.Object, regression.Object, options.Object,
            NullLogger<RunHarnessOptimizationCommandHandler>.Instance, new PlainDirectoryCreator());
    }

    private static HarnessSnapshot EmptySnapshot() => new()
    {
        SkillFileSnapshots = new Dictionary<string, string>(),
        SystemPromptSnapshot = "",
        ConfigSnapshot = new Dictionary<string, string>(),
        SnapshotManifest = []
    };

    private ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(_logs));
        services.AddMediatR(cfg => cfg.RegisterServicesFromAssemblyContaining<RunOrchestratedTaskCommandHandler>());
        services.AddScoped<IAgentExecutionContext, AgentExecutionContext>();

        var admission = new Mock<IToolCallAdmissionPipeline>();
        admission.Setup(p => p.GetTrace()).Returns(GovernanceTrace.Empty);
        services.AddScoped(_ => admission.Object);

        var factory = new Mock<IAgentFactory>();
        factory
            .Setup(f => f.CreateAgentFromSkillAsync(
                It.IsAny<string>(), It.IsAny<SkillAgentOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new TestableAIAgent(ValidProposal));
        services.AddSingleton(factory.Object);

        services.AddScoped<IHarnessProposer, OrchestratedHarnessProposer>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static HarnessProposerContext Context(int iteration) => new()
    {
        CurrentCandidate = new HarnessCandidate
        {
            CandidateId = Guid.NewGuid(),
            OptimizationRunId = Guid.NewGuid(),
            Iteration = iteration - 1,
            CreatedAt = DateTimeOffset.UtcNow,
            Snapshot = EmptySnapshot(),
            Status = HarnessCandidateStatus.Evaluated
        },
        OptimizationRunDirectoryPath = Path.GetTempPath(),
        PriorCandidateIds = [],
        Iteration = iteration
    };

    /// <summary>Records every exception any logger in the provider is handed.</summary>
    private sealed class RecordingLoggerProvider : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<Exception> Exceptions { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is not null)
                Exceptions.Enqueue(exception);
        }

        public void Dispose()
        {
        }
    }
}
