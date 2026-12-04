using System.Text.Json;
using Domain.AI.Governance;
using Domain.AI.SkillEvidence;
using Domain.Common.Helpers;
using Microsoft.Agents.AI;

namespace Application.AI.Common.Helpers;

/// <summary>
/// Reduces a completed turn's tool exchanges and governance trace to a <see cref="TurnSkillActivity"/>: the
/// skill-relevant facts skill-evidence capture records, without any tool argument or output.
/// </summary>
/// <remarks>
/// <para>
/// Works from the <see cref="ToolExchange"/>s the turn handler already extracted; a thrown call is the one
/// whose <see cref="ToolExchange.Threw"/> is set, never one whose result merely reads like a failure.
/// Nothing here guesses: a denial or a tool's own reported failure reaches the model as ordinary text, so
/// both record <see cref="ToolUseStatus.Returned"/>, and denials are listed separately from the governance
/// trace. A denied tool's name is narrowed to an identifier shape, as the extractor narrows every other
/// tool name, because the trace keeps the name exactly as the model sent it.
/// </para>
/// <para>
/// A <c>load_skill</c> call's <c>skillName</c> argument is the one argument read, because it names
/// configuration (a skill), not user content. A call whose arguments cannot be read contributes no name.
/// </para>
/// </remarks>
public static class TurnSkillActivityBuilder
{
    /// <summary>The argument of <c>load_skill</c> that names the skill to load.</summary>
    internal const string LoadSkillNameArgument = "skillName";

    /// <summary>Builds the activity of a turn that completed.</summary>
    /// <param name="exchanges">The turn's extracted tool exchanges, in call order.</param>
    /// <param name="governance">The turn's governance trace, or <see langword="null"/> when none was kept.</param>
    public static TurnSkillActivity BuildCompleted(
        IReadOnlyList<ToolExchange> exchanges,
        GovernanceTrace? governance)
    {
        ArgumentNullException.ThrowIfNull(exchanges);

        return new TurnSkillActivity
        {
            LoadedSkillNames = exchanges
                .Where(e => string.Equals(e.ToolName, AgentSkillsProvider.LoadSkillToolName, StringComparison.OrdinalIgnoreCase))
                .Select(e => ReadSkillName(e.ArgsJson))
                .OfType<string>()
                .ToList(),
            ToolUses = exchanges
                .Select(e => new SkillToolUse(e.ToolName, StatusOf(e), e.RoundOrdinal))
                .ToList(),
            DeniedToolNames = governance?.ToolDecisions
                .Where(d => d.Outcome == ToolDecisionOutcome.Denied)
                .Select(d => ToolCallIdentifierSanitizer.SanitizeOrNull(d.ToolName))
                .OfType<string>()
                .ToList() ?? [],
            Outcome = SkillEvidenceOutcome.Succeeded
        };
    }

    private static ToolUseStatus StatusOf(ToolExchange exchange) =>
        !exchange.HasResult ? ToolUseStatus.NoResult
        : exchange.Threw ? ToolUseStatus.Threw
        : ToolUseStatus.Returned;

    private static string? ReadSkillName(string? argsJson)
    {
        if (string.IsNullOrWhiteSpace(argsJson))
            return null;

        try
        {
            using var document = JsonDocument.Parse(argsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, LoadSkillNameArgument, StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(property.Value.GetString()))
                {
                    return property.Value.GetString();
                }
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
