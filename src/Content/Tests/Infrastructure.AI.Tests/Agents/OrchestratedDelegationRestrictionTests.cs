using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Agents;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Services.Agent;
using Application.Core.CQRS.Agents.RunOrchestratedTask;
using Domain.AI.Governance;
using Domain.AI.Models;
using Domain.AI.Orchestration;
using Domain.AI.Skills;
using FluentAssertions;
using Infrastructure.AI.Tests.Helpers;
using Infrastructure.AI.Tools;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests.Agents;

/// <summary>
/// The orchestrated run's delegation list, end to end: the real <see cref="RunOrchestratedTaskCommandHandler"/>
/// runs an orchestrator whose tool calls go to the real <see cref="DelegateToSubagentTool"/>. Only the model
/// and the supervisor are faked.
/// </summary>
/// <remarks>
/// The restriction is a control only because the handler opens the run around the orchestrator
/// (<c>DelegationRoster.Begin</c> in <c>RunOrchestratedTaskCommandHandler.Handle</c>). Unit tests of the
/// tool open a run themselves, so they stay green if the handler stops doing it; this test does not.
/// </remarks>
public sealed class OrchestratedDelegationRestrictionTests
{
    private readonly Mock<ISupervisor> _supervisor = new();
    private readonly Mock<IAgentFactory> _agentFactory = new();
    private readonly Mock<IToolCallAdmissionPipeline> _admissionPipeline = new();

    public OrchestratedDelegationRestrictionTests()
    {
        _admissionPipeline.Setup(p => p.GetTrace()).Returns(GovernanceTrace.Empty);
        _supervisor
            .Setup(s => s.DelegateToNamedAgentAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DelegationResult.Success("helper output", 1, 1));
    }

    /// <summary>Runs one orchestrated task whose orchestrator calls delegate_task with each target in turn.</summary>
    private async Task<(OrchestratedTaskResult Result, List<ToolResult> ToolResults)> RunAsync(params string[] targets)
    {
        var tool = new DelegateToSubagentTool(
            _supervisor.Object, Mock.Of<IAmbientRequestScope>(), NullLogger<DelegateToSubagentTool>.Instance);
        var toolResults = new List<ToolResult>();

        _agentFactory
            .Setup(f => f.CreateAgentFromSkillAsync(
                It.IsAny<string>(), It.IsAny<SkillAgentOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TestableAIAgent(async (_, ct) =>
            {
                foreach (var target in targets)
                {
                    toolResults.Add(await tool.ExecuteAsync("delegate", new Dictionary<string, object?>
                    {
                        ["task"] = $"work for {target}",
                        ["target_agent"] = target
                    }, ct));
                }
                return new AgentResponse(new ChatMessage(ChatRole.Assistant, "final"));
            }));

        var handler = new RunOrchestratedTaskCommandHandler(
            _agentFactory.Object,
            new AgentExecutionContext(),
            _admissionPipeline.Object,
            NullLogger<RunOrchestratedTaskCommandHandler>.Instance);

        var result = await handler.Handle(new RunOrchestratedTaskCommand
        {
            OrchestratorName = "orchestrator-agent",
            TaskDescription = "the task",
            AvailableAgents = ["research-agent"]
        }, CancellationToken.None);

        return (result, toolResults);
    }

    [Fact]
    public async Task Handle_OrchestratorNamesAnUnlistedAgent_TheToolRefusesAndNothingIsDelegated()
    {
        var (_, toolResults) = await RunAsync("other-agent");

        toolResults.Should().ContainSingle().Which.Success.Should().BeFalse();
        _supervisor.Verify(s => s.DelegateToNamedAgentAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_OrchestratorNamesAListedAgent_ItsDelegationBecomesASubAgentResult()
    {
        var (result, _) = await RunAsync("research-agent");

        result.SubAgentResults.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new SubAgentResult
            {
                AgentName = "research-agent",
                Subtask = "work for research-agent",
                Result = "helper output",
                Success = true
            });
    }

    [Fact]
    public async Task Handle_AfterTheRun_DelegationIsNoLongerRestricted()
    {
        await RunAsync("research-agent");

        DelegationRoster.Current.Should().BeNull();
    }
}
