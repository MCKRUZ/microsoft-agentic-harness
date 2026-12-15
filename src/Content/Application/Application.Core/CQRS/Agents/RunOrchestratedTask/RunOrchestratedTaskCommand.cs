using Application.AI.Common.Interfaces.MediatR;
using Application.Common.Interfaces.MediatR;
using MediatR;

namespace Application.Core.CQRS.Agents.RunOrchestratedTask;

/// <summary>
/// Runs an orchestrated task: one governed run of an orchestrator agent, which does the work itself and
/// delegates a self-contained piece to one of <see cref="AvailableAgents"/> when that agent fits it better.
/// </summary>
/// <remarks>
/// Does NOT implement <c>IAgentScopedRequest</c>: the handler initializes the scoped
/// <c>AgentExecutionContext</c> itself, before the orchestrator is built, so its construction spans carry
/// attribution. How many rounds of tool calls the run may make is
/// <c>AgentFramework:MaxToolRoundsPerRequest</c>, and how many tokens it may spend (its helpers' included) is
/// <c>AgentFramework:DefaultTokenBudget</c>, as for every agent.
/// </remarks>
public record RunOrchestratedTaskCommand : IRequest<OrchestratedTaskResult>, IHasTimeout, IContentScreenable
{
	/// <inheritdoc/>
	/// <remarks>10 minutes: one orchestrator run, including every delegation it makes (each up to 5 minutes).</remarks>
	public TimeSpan? Timeout => TimeSpan.FromMinutes(10);
	/// <summary>
	/// The orchestrator agent name/skill ID.
	/// </summary>
	public required string OrchestratorName { get; init; }

	/// <summary>
	/// Description of the task to be orchestrated.
	/// </summary>
	public required string TaskDescription { get; init; }

	/// <summary>
	/// Ids of the registered agents the orchestrator may delegate to. Empty means it does all the work itself.
	/// The run is restricted to this list: a delegation to any other agent, or one that asks the supervisor to
	/// pick by capability, is refused.
	/// </summary>
	public required IReadOnlyList<string> AvailableAgents { get; init; }

	/// <summary>
	/// Optional progress callback: "running" when the orchestrator starts, then one "delegation" event per
	/// delegation and "complete", both reported after the run finishes. A run that fails reports neither.
	/// </summary>
	public Func<OrchestrationProgress, Task>? OnProgress { get; init; }

	/// <inheritdoc/>
	/// <remarks>
	/// The caller's task text, screened before the orchestrator sees it (INC-05). The orchestrator's own
	/// delegation text is model output and is not screened again. A blocked task surfaces as
	/// <c>ContentSafetyException</c>, because <see cref="OrchestratedTaskResult"/> is not a <c>Result</c>.
	/// </remarks>
	public string ContentToScreen => TaskDescription;

	/// <summary>
	/// Conversation identifier shared across all turns of this orchestration.
	/// </summary>
	public string ConversationId { get; init; } = Guid.NewGuid().ToString();
}

/// <summary>
/// Result of an orchestrated multi-agent task.
/// </summary>
public record OrchestratedTaskResult
{
	/// <summary>Whether the orchestrator's run completed.</summary>
	public required bool Success { get; init; }

	/// <summary>The orchestrator's final reply.</summary>
	public required string FinalSynthesis { get; init; }

	/// <summary>Every delegation the orchestrator made, in the order they finished.</summary>
	public required IReadOnlyList<SubAgentResult> SubAgentResults { get; init; }

	/// <summary>
	/// Tool calls the orchestrator itself made, its <c>delegate_task</c> calls included. A helper's own tool
	/// calls are not counted here.
	/// </summary>
	public int TotalToolInvocations { get; init; }

	/// <summary>A stable <see cref="OrchestrationErrors"/> code when the run failed.</summary>
	public string? Error { get; init; }
}

/// <summary>
/// Result from a single sub-agent delegation.
/// </summary>
public record SubAgentResult
{
	/// <summary>The agent the work went to, as listed in <see cref="RunOrchestratedTaskCommand.AvailableAgents"/>.</summary>
	public required string AgentName { get; init; }

	/// <summary>The task text the orchestrator wrote for the helper.</summary>
	public required string Subtask { get; init; }

	/// <summary>The helper's reply, or the failure reason when <see cref="Success"/> is false.</summary>
	public required string Result { get; init; }

	/// <summary>Whether the delegation completed.</summary>
	public required bool Success { get; init; }
}

/// <summary>
/// Progress update during orchestration.
/// </summary>
public record OrchestrationProgress
{
	public required string Phase { get; init; }
	public required string AgentName { get; init; }
	public required string Status { get; init; }
	public string? Detail { get; init; }
}
