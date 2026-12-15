using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Agent;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.OpenTelemetry.Metrics;
using Application.AI.Common.Services.Agent;
using Application.AI.Common.Services.Governance;
using Domain.AI.Skills;
using Domain.AI.Telemetry.Conventions;
using MediatR;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Application.Core.CQRS.Agents.RunOrchestratedTask;

/// <summary>
/// Handles <see cref="RunOrchestratedTaskCommand"/> as one governed run of the orchestrator agent. The
/// orchestrator decides for itself what to do directly and what to hand to one of the listed agents with
/// <c>delegate_task</c>; there is no fixed plan, delegate-each, then synthesize sequence.
/// </summary>
/// <remarks>
/// <para>
/// The run is restricted to <see cref="RunOrchestratedTaskCommand.AvailableAgents"/> by opening a
/// <see cref="DelegationRun"/> around it (<see cref="DelegationRoster.Begin"/>). Both <c>delegate_task</c>
/// and the supervisor refuse any other target while it is open. The run records each top-level delegation,
/// and those records become <see cref="OrchestratedTaskResult.SubAgentResults"/>.
/// </para>
/// <para>
/// How long the run may go on is bounded the way every agent's turn is: the tool-round limit
/// (<c>AgentFramework:MaxToolRoundsPerRequest</c>) and the turn's token budget
/// (<c>AgentFramework:DefaultTokenBudget</c>, which the helpers' tokens count toward), both of which the
/// orchestrator is told in its instructions, and the command's timeout.
/// </para>
/// <para>
/// <b>One run per DI scope.</b> The handler binds the scope's <see cref="IAgentExecutionContext"/> to the
/// command's <see cref="RunOrchestratedTaskCommand.ConversationId"/>, and that context refuses to rebind. A
/// caller that sends several runs must send each from its own scope, as
/// <c>OrchestratedHarnessProposer</c> does; a second run from the same scope with a different conversation id
/// (each command gets a new one by default) fails as
/// <see cref="OrchestrationErrors.RunFailed"/> (#1132).
/// </para>
/// </remarks>
public class RunOrchestratedTaskCommandHandler : IRequestHandler<RunOrchestratedTaskCommand, OrchestratedTaskResult>
{
	private readonly IAgentFactory _agentFactory;
	private readonly IAgentExecutionContext _executionContext;
	private readonly IToolCallAdmissionPipeline _admissionPipeline;
	private readonly ILogger<RunOrchestratedTaskCommandHandler> _logger;

	/// <summary>Initializes a new instance of the <see cref="RunOrchestratedTaskCommandHandler"/> class.</summary>
	/// <param name="agentFactory">Builds the orchestrator from its skill.</param>
	/// <param name="executionContext">The request's agent context, initialized for the orchestrator.</param>
	/// <param name="admissionPipeline">The request's tool-call admission chain, published around the run.</param>
	/// <param name="logger">Records the run's outcome.</param>
	public RunOrchestratedTaskCommandHandler(
		IAgentFactory agentFactory,
		IAgentExecutionContext executionContext,
		IToolCallAdmissionPipeline admissionPipeline,
		ILogger<RunOrchestratedTaskCommandHandler> logger)
	{
		_agentFactory = agentFactory;
		_executionContext = executionContext;
		_admissionPipeline = admissionPipeline;
		_logger = logger;
	}

	/// <inheritdoc />
	public async Task<OrchestratedTaskResult> Handle(RunOrchestratedTaskCommand request, CancellationToken cancellationToken)
	{
		_logger.LogInformation("Starting orchestrated task with {Orchestrator}, {AgentCount} available agents",
			request.OrchestratorName, request.AvailableAgents.Count);

		try
		{
			ArmRequestScope(request);
			await ReportProgress(request, "running", request.OrchestratorName, "Working on the task...");

			var (response, outcomes) = await RunRestrictedAsync(request, cancellationToken);

			var subAgentResults = await ReportDelegationsAsync(request, outcomes);
			var toolCalls = CountToolCalls(response);

			_logger.LogInformation(
				"Orchestration completed: {DelegationCount} delegations, {ToolCount} orchestrator tool calls",
				subAgentResults.Count, toolCalls);
			await ReportProgress(request, "complete", request.OrchestratorName, "Completed");

			return new OrchestratedTaskResult
			{
				Success = true,
				FinalSynthesis = response.Text ?? string.Empty,
				SubAgentResults = subAgentResults,
				TotalToolInvocations = toolCalls
			};
		}
		catch (Exception ex)
		{
			// The exception text can carry provider or model detail, so the caller gets a stable code.
			_logger.LogError(ex, "Orchestrated task failed for {Orchestrator}", request.OrchestratorName);

			return new OrchestratedTaskResult
			{
				Success = false,
				FinalSynthesis = string.Empty,
				SubAgentResults = [],
				Error = OrchestrationErrors.RunFailed
			};
		}
	}

	private void ArmRequestScope(RunOrchestratedTaskCommand request)
	{
		// Nested MediatR sends within a conversation share one scope, so without this an orchestrated
		// task inherits the governance decisions and loop-guard history of whatever ran before it.
		_admissionPipeline.Reset();

		// Initialized before the orchestrator is built: construction loads skills, connects MCP clients
		// and resolves tools, and those spans need the orchestrator's attribution. Hand-rolled because
		// this command is not IAgentScopedRequest. The conversation id is the call-once scope, exactly
		// as AgentContextPropagationBehavior uses it for an ordinary turn.
		_executionContext.Initialize(
			request.OrchestratorName, request.ConversationId, 1, callOnceScopeId: request.ConversationId);
	}

	/// <summary>
	/// Builds and runs the orchestrator inside a delegation run limited to the command's agents, and returns
	/// its reply with the delegations the run recorded.
	/// </summary>
	/// <remarks>
	/// The run is opened before the orchestrator is built, so not even its first tool round can delegate
	/// outside the list. It is opened here, not in <see cref="Handle"/>, so it covers the orchestrator only:
	/// the progress callbacks the handler raises afterwards run outside it.
	/// </remarks>
	private async Task<(AgentResponse Response, IReadOnlyList<DelegationOutcome> Outcomes)> RunRestrictedAsync(
		RunOrchestratedTaskCommand request, CancellationToken cancellationToken)
	{
		using var run = DelegationRoster.Begin(request.AvailableAgents);

		var orchestrator = await _agentFactory.CreateAgentFromSkillAsync(
			request.OrchestratorName,
			new SkillAgentOptions { AdditionalContext = BuildDelegationContext(request.AvailableAgents) },
			cancellationToken);

		// Exposes this scope's admission chain to the governed tool wrappers for the orchestrator's own
		// calls. A delegated agent arms its own chain in a child scope, so it is unaffected. The task is the
		// user message, not part of the system prompt: it is the caller's text.
		using (ToolAdmissionAccessor.Begin(_admissionPipeline))
		{
			var response = await orchestrator.RunAsync(
				[new ChatMessage(ChatRole.User, request.TaskDescription)], cancellationToken: cancellationToken);
			return (response, run.Outcomes);
		}
	}

	/// <summary>
	/// Turns the run's records into results and reports each one, with the spawn metric the old
	/// delegate-each loop emitted.
	/// </summary>
	private static async Task<IReadOnlyList<SubAgentResult>> ReportDelegationsAsync(
		RunOrchestratedTaskCommand request, IReadOnlyList<DelegationOutcome> outcomes)
	{
		var results = new List<SubAgentResult>(outcomes.Count);
		foreach (var outcome in outcomes)
		{
			OrchestrationMetrics.SubagentSpawns.Add(1,
				new KeyValuePair<string, object?>(AgentConventions.Name, outcome.AgentName),
				new KeyValuePair<string, object?>(AgentConventions.ParentName, request.OrchestratorName));

			results.Add(new SubAgentResult
			{
				AgentName = outcome.AgentName,
				Subtask = outcome.Task,
				Result = outcome.Output,
				Success = outcome.Success
			});

			await ReportProgress(request, "delegation", outcome.AgentName,
				outcome.Success ? "Completed" : "Failed");
		}

		return results;
	}

	/// <summary>
	/// The orchestrator's view of who it can delegate to. The names come from the command, not the caller's
	/// task text, so they are safe in the system prompt.
	/// </summary>
	private static string BuildDelegationContext(IReadOnlyList<string> agentNames)
	{
		if (agentNames.Count == 0)
		{
			return """
				## Delegation
				No agents are available to delegate to in this run. Do all of the work yourself.
				""";
		}

		var catalog = string.Join("\n", agentNames.Select(name => $"- {name}"));
		return $"""
			## Agents you can delegate to
			{catalog}

			To delegate, call `delegate_task` with one of these ids as `target_agent`. Any other target is
			refused. Do small or tightly connected work yourself; delegate a piece when it is self-contained
			and one of these agents is better suited to it.
			""";
	}

	private static int CountToolCalls(AgentResponse response)
		=> response.Messages.Sum(m => m.Contents.OfType<FunctionCallContent>().Count());

	private static async Task ReportProgress(RunOrchestratedTaskCommand request, string phase, string agent, string status)
	{
		if (request.OnProgress != null)
		{
			await request.OnProgress(new OrchestrationProgress
			{
				Phase = phase,
				AgentName = agent,
				Status = status
			});
		}
	}
}
