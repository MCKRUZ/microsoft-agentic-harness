using Domain.AI.SkillEvidence;

namespace Application.AI.Common.Interfaces.MediatR;

/// <summary>
/// Marker interface for the result of an agent turn execution.
/// Consumed by <c>KnowledgeExtractionBehavior</c> to inspect turn outcome
/// without introducing a circular project reference to <c>Application.Core</c>.
/// </summary>
public interface IAgentTurnResult
{
    /// <summary>Gets whether the agent turn completed successfully.</summary>
    bool Success { get; }

    /// <summary>Gets the assistant's response text. Empty string on failure.</summary>
    string Response { get; }

    /// <summary>Gets the input (prompt) tokens consumed across the LLM calls in this turn.</summary>
    int InputTokens { get; }

    /// <summary>Gets the output (completion) tokens produced across the LLM calls in this turn.</summary>
    int OutputTokens { get; }

    /// <summary>
    /// Gets the ids of the skill(s) active for this turn's agent, for attributing turn outcomes back to
    /// the skill(s) responsible (#695). Empty when no skill could be attributed.
    /// </summary>
    IReadOnlyList<string> SkillIds { get; }

    /// <summary>
    /// Gets the turn's skill-relevant facts — skills loaded on demand, tool calls and how each ended, calls
    /// governance denied, and how the turn ended — for skill-evidence capture. Holds no tool argument or
    /// output. <see cref="TurnSkillActivity.Empty"/> when the turn observed none (for example, a
    /// multi-agent turn).
    /// </summary>
    TurnSkillActivity SkillActivity { get; }
}
