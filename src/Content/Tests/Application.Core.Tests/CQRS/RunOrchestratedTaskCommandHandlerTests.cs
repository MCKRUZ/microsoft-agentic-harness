using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Services.Agent;
using Application.AI.Common.Services.Governance;
using Application.Core.CQRS.Agents.RunOrchestratedTask;
using Application.Core.Tests.Helpers;
using Domain.AI.Governance;
using Domain.AI.Skills;
using FluentAssertions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Application.Core.Tests.CQRS;

/// <summary>
/// Tests for <see cref="RunOrchestratedTaskCommandHandler"/>: one governed orchestrator run, restricted to
/// the command's agents, whose delegations come back as sub-agent results.
/// </summary>
public class RunOrchestratedTaskCommandHandlerTests
{
    private readonly Mock<IAgentFactory> _agentFactory = new();
    private readonly Mock<IToolCallAdmissionPipeline> _admissionPipeline = new();
    private readonly AgentExecutionContext _executionContext = new();
    private readonly RunOrchestratedTaskCommandHandler _handler;

    private SkillAgentOptions? _builtWith;

    public RunOrchestratedTaskCommandHandlerTests()
    {
        _admissionPipeline.Setup(p => p.GetTrace()).Returns(GovernanceTrace.Empty);
        _handler = new RunOrchestratedTaskCommandHandler(
            _agentFactory.Object,
            _executionContext,
            _admissionPipeline.Object,
            NullLogger<RunOrchestratedTaskCommandHandler>.Instance);
    }

    private static RunOrchestratedTaskCommand CreateCommand(
        IReadOnlyList<string>? availableAgents = null,
        Func<OrchestrationProgress, Task>? onProgress = null) => new()
    {
        OrchestratorName = "Orchestrator",
        TaskDescription = "Summarize the release notes",
        AvailableAgents = availableAgents ?? ["AgentA", "AgentB"],
        OnProgress = onProgress
    };

    /// <summary>Makes the factory return an orchestrator that runs <paramref name="run"/> each time it is called.</summary>
    private void SetupOrchestrator(Func<IReadOnlyList<ChatMessage>, AgentResponse> run)
    {
        _agentFactory
            .Setup(f => f.CreateAgentFromSkillAsync(
                It.IsAny<string>(), It.IsAny<SkillAgentOptions>(), It.IsAny<CancellationToken>()))
            .Callback<string, SkillAgentOptions, CancellationToken>((_, options, _) => _builtWith = options)
            .ReturnsAsync(new TestableAIAgent((msgs, _) => Task.FromResult(run(msgs.ToList()))));
    }

    private static AgentResponse Reply(string text) => new(new ChatMessage(ChatRole.Assistant, text));

    [Fact]
    public async Task Handle_OrchestratorAnswersDirectly_ReturnsItsReplyWithNoDelegations()
    {
        SetupOrchestrator(_ => Reply("The release adds two features."));

        var result = await _handler.Handle(CreateCommand(), CancellationToken.None);

        result.Success.Should().BeTrue();
        result.FinalSynthesis.Should().Be("The release adds two features.");
        result.SubAgentResults.Should().BeEmpty();
    }

    [Fact]
    public async Task Handle_RunsTheOrchestratorOnce_WithTheTaskAsTheUserMessage()
    {
        var calls = new List<IReadOnlyList<ChatMessage>>();
        SetupOrchestrator(msgs => { calls.Add(msgs); return Reply("done"); });

        await _handler.Handle(CreateCommand(), CancellationToken.None);

        calls.Should().ContainSingle()
            .Which.Should().ContainSingle(m => m.Role == ChatRole.User && m.Text == "Summarize the release notes");
    }

    [Fact]
    public async Task Handle_TheCallersTaskText_StaysOutOfTheSystemPrompt()
    {
        // AdditionalContext becomes part of the orchestrator's instructions; the task is the caller's text.
        SetupOrchestrator(_ => Reply("done"));

        await _handler.Handle(CreateCommand(), CancellationToken.None);

        _builtWith!.AdditionalContext.Should().NotContain("Summarize the release notes")
            .And.Contain("- AgentA").And.Contain("- AgentB");
    }

    [Fact]
    public async Task Handle_RestrictsDelegationToTheCommandsAgents_BeforeTheOrchestratorRuns()
    {
        IReadOnlyList<string>? allowedDuringRun = null;
        SetupOrchestrator(_ =>
        {
            allowedDuringRun = DelegationRoster.Current?.AllowedAgents;
            return Reply("done");
        });

        await _handler.Handle(CreateCommand(), CancellationToken.None);

        allowedDuringRun.Should().Equal("AgentA", "AgentB");
    }

    [Fact]
    public async Task Handle_AfterTheRun_LeavesTheCallerUnrestricted()
    {
        // A request can run several orchestrated tasks (the harness optimizer proposes once per iteration);
        // a restriction that reached back into the caller would block the next run and hold later work to
        // its list. Opening it inside the handler's own async flow is what keeps it from doing so.
        SetupOrchestrator(_ => Reply("done"));

        await _handler.Handle(CreateCommand(), CancellationToken.None);

        DelegationRoster.Current.Should().BeNull();
    }

    [Fact]
    public async Task Handle_RunThrows_LeavesTheCallerUnrestricted()
    {
        SetupOrchestrator(_ => throw new InvalidOperationException("provider down"));

        await _handler.Handle(CreateCommand(), CancellationToken.None);

        DelegationRoster.Current.Should().BeNull();
    }

    [Fact]
    public async Task Handle_ProgressCallbacks_RunOutsideTheRestriction()
    {
        // The restriction is for the orchestrator's delegations only. A caller's progress callback is the
        // caller's own code, and must not find itself held to the run's list.
        var restrictedDuringCallbacks = new List<bool>();
        SetupOrchestrator(_ =>
        {
            DelegationRoster.Current!.Record(new DelegationOutcome("AgentA", "t", "out", Success: true));
            return Reply("done");
        });

        await _handler.Handle(
            CreateCommand(onProgress: _ =>
            {
                restrictedDuringCallbacks.Add(DelegationRoster.Current is not null);
                return Task.CompletedTask;
            }),
            CancellationToken.None);

        restrictedDuringCallbacks.Should().HaveCount(3).And.AllSatisfy(r => r.Should().BeFalse());
    }

    [Fact]
    public async Task Handle_NoAvailableAgents_RestrictsToNoneAndTellsTheOrchestratorToWorkAlone()
    {
        IReadOnlyList<string>? allowedDuringRun = null;
        SetupOrchestrator(_ => { allowedDuringRun = DelegationRoster.Current?.AllowedAgents; return Reply("done"); });

        var result = await _handler.Handle(CreateCommand(availableAgents: []), CancellationToken.None);

        result.Success.Should().BeTrue();
        allowedDuringRun.Should().NotBeNull().And.BeEmpty();
        _builtWith!.AdditionalContext.Should().Contain("No agents are available");
    }

    [Fact]
    public async Task Handle_DelegationsRecordedDuringTheRun_BecomeSubAgentResults()
    {
        // delegate_task records each delegation on the open run; the handler reports them.
        SetupOrchestrator(_ =>
        {
            DelegationRoster.Current!.Record(new DelegationOutcome("AgentA", "Read the notes", "Two features", Success: true));
            DelegationRoster.Current!.Record(new DelegationOutcome("AgentB", "Check the dates", "Refused by policy", Success: false));
            return new AgentResponse(
            [
                new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "delegate_task")]),
                new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c2", "delegate_task")]),
                new ChatMessage(ChatRole.Assistant, "Combined answer")
            ]);
        });

        var result = await _handler.Handle(CreateCommand(), CancellationToken.None);

        result.SubAgentResults.Should().BeEquivalentTo(
        [
            new SubAgentResult { AgentName = "AgentA", Subtask = "Read the notes", Result = "Two features", Success = true },
            new SubAgentResult { AgentName = "AgentB", Subtask = "Check the dates", Result = "Refused by policy", Success = false }
        ], o => o.WithStrictOrdering());
        result.TotalToolInvocations.Should().Be(2);
    }

    [Fact]
    public async Task Handle_TheRun_IsGovernedByTheHandlersAdmissionPipeline()
    {
        IToolCallAdmissionPipeline? ambientDuringRun = null;
        SetupOrchestrator(_ => { ambientDuringRun = ToolAdmissionAccessor.Current; return Reply("done"); });

        await _handler.Handle(CreateCommand(), CancellationToken.None);

        ambientDuringRun.Should().BeSameAs(_admissionPipeline.Object);
        ToolAdmissionAccessor.Current.Should().BeNull();
    }

    [Fact]
    public async Task Handle_ResetsTheAdmissionPipeline_AndInitializesTheContext_BeforeBuildingTheOrchestrator()
    {
        string? agentIdAtBuild = null;
        _agentFactory
            .Setup(f => f.CreateAgentFromSkillAsync(
                It.IsAny<string>(), It.IsAny<SkillAgentOptions>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                _admissionPipeline.Verify(p => p.Reset(), Times.Once);
                agentIdAtBuild = _executionContext.AgentId;
            })
            .ReturnsAsync(new TestableAIAgent("done"));

        await _handler.Handle(CreateCommand(), CancellationToken.None);

        agentIdAtBuild.Should().Be("Orchestrator");
    }

    [Fact]
    public async Task Handle_AgentFactoryThrows_ReturnsAStableCode_NotTheExceptionText()
    {
        _agentFactory
            .Setup(f => f.CreateAgentFromSkillAsync(
                It.IsAny<string>(), It.IsAny<SkillAgentOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("provider key sk-secret rejected"));

        var result = await _handler.Handle(CreateCommand(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(OrchestrationErrors.RunFailed);
    }

    [Fact]
    public async Task Handle_OrchestratorRunThrows_ReturnsAStableCode()
    {
        SetupOrchestrator(_ => throw new HttpRequestException("upstream 503 from internal-host"));

        var result = await _handler.Handle(CreateCommand(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(OrchestrationErrors.RunFailed);
        result.SubAgentResults.Should().BeEmpty();
    }

    [Fact]
    public async Task Handle_WithProgressCallback_ReportsTheRunEachDelegationAndCompletion()
    {
        var reported = new List<(string Phase, string Agent, string Status)>();
        SetupOrchestrator(_ =>
        {
            DelegationRoster.Current!.Record(new DelegationOutcome("AgentA", "t", "out", Success: true));
            return Reply("done");
        });

        await _handler.Handle(
            CreateCommand(onProgress: p => { reported.Add((p.Phase, p.AgentName, p.Status)); return Task.CompletedTask; }),
            CancellationToken.None);

        reported.Should().Equal(
            ("running", "Orchestrator", "Working on the task..."),
            ("delegation", "AgentA", "Completed"),
            ("complete", "Orchestrator", "Completed"));
    }
}
