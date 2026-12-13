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
/// The run is restricted to <see cref="RunOrchestratedTaskCommand.AvailableAgents"/> through the request's
/// <see cref="DelegationRoster"/>, which <c>delegate_task</c> reads from the calling request's scope. The
/// same roster records each delegation, and those records become
/// <see cref="OrchestratedTaskResult.SubAgentResults"/>.
/// </para>
/// <para>
/// How long the run may go on is bounded the way every agent's turn is: the tool-round limit
/// (<c>AgentFramework:MaxToolRoundsPerRequest</c>), which the orchestrator is told in its instructions,
/// and the command's timeout.
/// </para>
/// </remarks>
public class RunOrchestratedTaskCommandHandler : IRequestHandler<RunOrchestratedTaskCommand, OrchestratedTaskResult>
{
	private readonly IAgentFactory _agentFactory;
	private readonly IAgentExecutionContext _executionContext;
	private readonly IToolCallAdmissionPipeline _admissionPipeline;
	private readonly DelegationRoster _roster;
	private readonly ILogger<RunOrchestratedTaskCommandHandler> _logger;

	/// <summary>Initializes a new instance of the <see cref="RunOrchestratedTaskCommandHandler"/> class.</summary>
	/// <param name="agentFactory">Builds the orchestrator from its skill.</param>
	/// <param name="executionContext">The request's agent context, initialized for the orchestrator.</param>
	/// <param name="admissionPipeline">The request's tool-call admission chain, published around the run.</param>
	/// <param name="roster">The request's delegation roster, restricted to the command's agents.</param>
	/// <param name="logger">Records the run's outcome.</param>
	public RunOrchestratedTaskCommandHandler(
		IAgentFactory agentFactory,
		IAgentExecutionContext executionContext,
		IToolCallAdmissionPipeline admissionPipeline,
		DelegationRoster roster,
		ILogger<RunOrchestratedTaskCommandHandler> logger)
	{
		_agentFactory = agentFactory;
		_executionContext = executionContext;
		_admissionPipeline = admissionPipeline;
		_roster = roster;
		_logger = logger;
	}

	/// <inheritdoc />
	public async Task<OrchestratedTaskResult> Handle(RunOrchestratedTaskCommand request, CancellationToken cancellationToken)
	{
		_logger.LogInformation("Starting orchestrated task with {Orchestrator}, {AgentCount} available agents",
			request.OrchestratorName, request.AvailableAgents.Count);

		try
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

			// Before the run, so not even the orchestrator's first tool round can delegate outside the list.
			_roster.Restrict(request.AvailableAgents);

			var orchestrator = await _agentFactory.CreateAgentFromSkillAsync(
				request.OrchestratorName,
				new SkillAgentOptions { AdditionalContext = BuildDelegationContext(request.AvailableAgents) },
				cancellationToken);

			await ReportProgress(request, "running", request.OrchestratorName, "Working on the task...");

			// The task is the user message, not part of the system prompt: it is the caller's text.
			var response = await RunGovernedAsync(() => orchestrator.RunAsync(
				[new ChatMessage(ChatRole.User, request.TaskDescription)], cancellationToken: cancellationToken));

			var subAgentResults = await ReportDelegationsAsync(request);
			var toolCalls = CountToolCalls(response);

			_logger.LogInformation(
				"Orchestration completed: {DelegationCount} delegations, {ToolCount} orchestrator tool calls",
				subAgentResults.Count, toolCalls);
			await ReportProgress(request, "complete", request.OrchestratorName, "Completed");

			return new OrchestratedTaskResult
			{
				Success = true,
				FinalSynthesis = ExtractContent(response),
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

	private async Task<T> RunGovernedAsync<T>(Func<Task<T>> orchestratorCall)
	{
		// Exposes this scope's admission chain to the governed tool wrappers for the orchestrator's own
		// calls. A delegated agent arms its own chain in a child scope, so it is unaffected.
		using (ToolAdmissionAccessor.Begin(_admissionPipeline))
		{
			return await orchestratorCall();
		}
	}

	/// <summary>
	/// Turns the roster's records into results and reports each one, with the spawn metric the old
	/// delegate-each loop emitted.
	/// </summary>
	private async Task<IReadOnlyList<SubAgentResult>> ReportDelegationsAsync(RunOrchestratedTaskCommand request)
	{
		var results = new List<SubAgentResult>(_roster.Outcomes.Count);
		foreach (var outcome in _roster.Outcomes)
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

	private static string ExtractContent(object? response)
	{
		if (response is null) return string.Empty;
		if (response is string str) return str;

		if (response is ChatResponse chatResponse)
		{
			return string.Join("\n", chatResponse.Messages
				.Where(m => m.Role == ChatRole.Assistant)
				.SelectMany(m => m.Contents.OfType<TextContent>())
				.Select(tc => tc.Text));
		}

		var contentProp = response.GetType().GetProperty("Content");
		return contentProp?.GetValue(response)?.ToString() ?? response.ToString() ?? string.Empty;
	}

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
