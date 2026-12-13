using Application.AI.Common.Interfaces;
using Application.Core.CQRS.Agents.RunOrchestratedTask;
using MediatR;
using Microsoft.Extensions.Logging;
using Presentation.ConsoleUI.Common.Helpers;
using Spectre.Console;

namespace Presentation.ConsoleUI.Examples;

/// <summary>
/// Demonstrates the OrchestratorAgent: one run that does small work itself and delegates
/// self-contained pieces to the research agent, then gives one final answer.
/// </summary>
public class OrchestratorExample
{
	private readonly ISender _sender;
	private readonly IAgentMetadataRegistry _agentRegistry;
	private readonly ILogger<OrchestratorExample> _logger;

	public OrchestratorExample(ISender sender, IAgentMetadataRegistry agentRegistry, ILogger<OrchestratorExample> logger)
	{
		_sender = sender;
		_agentRegistry = agentRegistry;
		_logger = logger;
	}

	/// <summary>
	/// Runs the interactive orchestrator demo.
	/// </summary>
	public async Task RunAsync(CancellationToken cancellationToken = default)
	{
		ConsoleHelper.DisplayHeader("Orchestrator", Color.Yellow);

		var agentDef = ConsoleHelper.RequireAgent(_agentRegistry, "orchestrator-agent");
		if (agentDef is null) return;

		ConsoleHelper.DisplayAgentInfo(
			agentDef.Name,
			agentDef.Description,
			"Multi-Agent Orchestrator",
			["Delegates to: research-agent"]);

		var taskDescription = AnsiConsole.Ask<string>("[bold]Describe the task to orchestrate:[/]");
		if (string.IsNullOrWhiteSpace(taskDescription)) return;

		AnsiConsole.MarkupLine("\n[bold]Starting orchestration...[/]\n");

		var result = await _sender.Send(new RunOrchestratedTaskCommand
		{
			OrchestratorName = "orchestrator-agent",
			TaskDescription = taskDescription,
			AvailableAgents = ["research-agent"],
			OnProgress = progress =>
			{
				ConsoleHelper.DisplayOrchestrationResult(
					progress.Phase,
					progress.AgentName,
					progress.Status,
					progress.Detail);
				return Task.CompletedTask;
			}
		}, cancellationToken);

		AnsiConsole.WriteLine();

		if (result.Success)
		{
			// Show sub-agent results
			if (result.SubAgentResults.Count > 0)
			{
				AnsiConsole.MarkupLine("[bold]Sub-Agent Results:[/]");
				foreach (var sub in result.SubAgentResults)
				{
					var statusColor = sub.Success ? "green" : "red";
					AnsiConsole.MarkupLine($"  [{statusColor}]{Markup.Escape(sub.AgentName)}[/]: {Markup.Escape(sub.Subtask)}");
				}
				AnsiConsole.WriteLine();
			}

			// Show the orchestrator's final answer
			ConsoleHelper.DisplayInfo("Final Synthesis", Markup.Escape(result.FinalSynthesis));

			ConsoleHelper.DisplaySuccess(
				$"Orchestration completed: {result.SubAgentResults.Count} delegations, " +
				$"{result.TotalToolInvocations} orchestrator tool calls");
		}
		else
		{
			ConsoleHelper.DisplayError($"Orchestration failed: {result.Error}");
		}
	}
}
