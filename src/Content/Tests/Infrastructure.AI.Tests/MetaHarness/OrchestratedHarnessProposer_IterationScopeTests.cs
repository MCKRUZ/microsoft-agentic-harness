using System.Collections.Concurrent;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Agent;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Interfaces.MetaHarness;
using Application.AI.Common.Services.Agent;
using Application.Core.CQRS.Agents.RunOrchestratedTask;
using Domain.AI.Governance;
using Domain.AI.Skills;
using Domain.Common.MetaHarness;
using Infrastructure.AI.MetaHarness;
using Infrastructure.AI.Tests.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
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
    public async Task ProposeAsync_SecondIterationInOneRunScope_LogsNoOrchestrationFailure()
    {
        await using var provider = BuildProvider();
        await using var runScope = provider.CreateAsyncScope();
        var proposer = runScope.ServiceProvider.GetRequiredService<IHarnessProposer>();
        await proposer.ProposeAsync(Context(iteration: 1), CancellationToken.None);

        try { await proposer.ProposeAsync(Context(iteration: 2), CancellationToken.None); }
        catch (Exception) { /* the assertion below names the cause */ }

        Assert.Empty(_logs.Exceptions);
    }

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
            Snapshot = new HarnessSnapshot
            {
                SkillFileSnapshots = new Dictionary<string, string>(),
                SystemPromptSnapshot = "",
                ConfigSnapshot = new Dictionary<string, string>(),
                SnapshotManifest = []
            },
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
