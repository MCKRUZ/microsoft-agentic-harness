using System.Text.Json;
using Application.AI.Common.Exceptions;
using Application.AI.Common.Interfaces.MetaHarness;
using Application.AI.Common.Services.Tools;
using Application.Core.CQRS.Agents.RunOrchestratedTask;
using Domain.Common.MetaHarness;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Infrastructure.AI.MetaHarness;

/// <summary>
/// Proposer implementation that runs an orchestrated agent via MediatR
/// to analyze execution traces and return a structured harness change proposal.
/// </summary>
/// <remarks>
/// Dispatches a <see cref="RunOrchestratedTaskCommand"/> using the <c>harness-proposer</c>
/// skill, then extracts the JSON proposal block from the agent's final synthesis string.
/// Throws <see cref="HarnessProposerRunFailedException"/> when the run itself failed and
/// <see cref="HarnessProposalParsingException"/> on malformed output, so the outer loop can
/// mark the candidate as failed, with the right reason, and continue.
/// <para>
/// <b>One DI scope per call (#1132).</b> The optimizer resolves one proposer for a whole run and calls it
/// once per iteration. Each run is a new conversation, and the command's handler binds the scope's
/// <c>IAgentExecutionContext</c> to it; that context refuses to rebind to another conversation. Sent from
/// the proposer's own scope, every iteration after the first was refused and recorded as a failed
/// candidate. Each call therefore sends from a fresh child scope, as <c>AgentEvaluationService</c> runs
/// each eval task in its own. The handler binds and arms that scope itself, so nothing is copied into it.
/// </para>
/// <para>
/// <b>Read-only by construction (#847).</b> The skill is granted <c>evidence_reader</c>, a tool with no write
/// operation, confined to the run directory. It used to be granted <c>file_system</c>: a session that reads
/// agent traces (text other runs produced) with a tool that can also write, where the skill's declared
/// operations are not enforced when a tool is called, could change files in the workspace instead of
/// returning a proposal.
/// </para>
/// </remarks>
public sealed class OrchestratedHarnessProposer : IHarnessProposer
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OrchestratedHarnessProposer> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="OrchestratedHarnessProposer"/>.
    /// </summary>
    /// <param name="scopeFactory">Opens the fresh scope each proposer run is sent from.</param>
    /// <param name="logger">Records each iteration's proposal summary.</param>
    public OrchestratedHarnessProposer(
        IServiceScopeFactory scopeFactory,
        ILogger<OrchestratedHarnessProposer> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task<HarnessProposal> ProposeAsync(
        HarnessProposerContext context,
        CancellationToken cancellationToken)
    {
        var command = new RunOrchestratedTaskCommand
        {
            OrchestratorName = "harness-proposer",
            TaskDescription = BuildTaskPrompt(context),
            // The proposer does its own work with the read-only evidence tool, so it may delegate to no one.
            AvailableAgents = []
        };

        // The session reads this run's directory through the read-only evidence tool and nothing else.
        // The scope narrows the tool to that one directory for the length of the awaited dispatch.
        using var readable = EvidenceReadScope.Begin(context.OptimizationRunDirectoryPath);
        await using var runScope = _scopeFactory.CreateAsyncScope();
        var result = await runScope.ServiceProvider.GetRequiredService<ISender>().Send(command, cancellationToken);

        // A failed run has no synthesis; reported as a parse failure, it would hide why the run failed.
        if (!result.Success)
            throw new HarnessProposerRunFailedException(result.Error ?? OrchestrationErrors.RunFailed);

        var proposal = ParseProposal(result.FinalSynthesis);

        _logger.LogInformation(
            "Proposer iteration {Iteration}: {SkillCount} skill change(s), {ConfigCount} config change(s), system prompt changed: {HasPromptChange}",
            context.Iteration,
            proposal.ProposedSkillChanges.Count,
            proposal.ProposedConfigChanges.Count,
            proposal.ProposedSystemPromptChange is not null);

        return proposal;
    }

    private static string BuildTaskPrompt(HarnessProposerContext context)
    {
        var priorIds = context.PriorCandidateIds.Count > 0
            ? string.Join(", ", context.PriorCandidateIds.Select(id => id.ToString("N")[..8]))
            : "(none — this is the first iteration)";

        var learningsSection = string.IsNullOrWhiteSpace(context.PriorLearnings)
            ? string.Empty
            : $"""

               ## Prior Learnings (cross-iteration memory)
               The following was recorded from previous iterations. Use it to avoid re-attempting
               failed approaches and to build on what worked:

               {context.PriorLearnings}
               """;

        return $"""
            Optimization run directory: {context.OptimizationRunDirectoryPath}
            Current iteration: {context.Iteration}
            Current candidate ID: {context.CurrentCandidate.CandidateId:N}
            Prior candidate IDs (oldest first, short form): {priorIds}
            {learningsSection}

            Analyze the execution traces in the candidates/ subdirectory and propose targeted
            harness improvements. Respond with a single JSON object only (no markdown fences,
            no preamble text).

            Include a "learnings" key (string) with your observations about what worked, what
            failed, and patterns you noticed this iteration. This will be saved as cross-iteration
            memory for future iterations.
            """;
    }

    private HarnessProposal ParseProposal(string rawOutput)
    {
        var start = rawOutput.IndexOf('{');
        var end = rawOutput.LastIndexOf('}');

        if (start < 0 || end <= start)
            throw new HarnessProposalParsingException(rawOutput);

        var json = rawOutput[start..(end + 1)];

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new HarnessProposalParsingException(rawOutput, inner: ex);
        }

        using (doc)
        {
            var root = doc.RootElement;

            var reasoning = root.TryGetProperty("reasoning", out var r) && r.ValueKind == JsonValueKind.String
                ? r.GetString() ?? ""
                : "";

            var skillChanges = ReadStringDict(root, "proposed_skill_changes");
            var configChanges = ReadStringDict(root, "proposed_config_changes");
            var promptChange = root.TryGetProperty("proposed_system_prompt_change", out var sp)
                               && sp.ValueKind == JsonValueKind.String
                ? sp.GetString()
                : null;

            var learnings = root.TryGetProperty("learnings", out var l) && l.ValueKind == JsonValueKind.String
                ? l.GetString()
                : null;

            return new HarnessProposal
            {
                Reasoning = reasoning,
                ProposedSkillChanges = skillChanges,
                ProposedConfigChanges = configChanges,
                ProposedSystemPromptChange = promptChange,
                Learnings = learnings,
            };
        }
    }

    private static IReadOnlyDictionary<string, string> ReadStringDict(JsonElement root, string key)
    {
        if (!root.TryGetProperty(key, out var prop) || prop.ValueKind != JsonValueKind.Object)
            return new Dictionary<string, string>();

        return prop.EnumerateObject()
            .Where(p => p.Value.ValueKind == JsonValueKind.String)
            .ToDictionary(p => p.Name, p => p.Value.GetString()!);
    }
}
