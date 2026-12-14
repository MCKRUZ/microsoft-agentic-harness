using System.Globalization;
using Domain.AI.Agents;

namespace Application.AI.Common.Factories;

/// <summary>
/// The sentence that tells an agent the two limits on answering one message, the rounds of tool calls and the tokens,
/// added as the last paragraph of its instructions.
/// </summary>
/// <remarks>
/// <para>
/// The limits are <c>AppConfig:AI:AgentFramework:MaxToolRoundsPerRequest</c>, enforced by the function-invoking client
/// <see cref="AgentFactory"/> builds, and <c>AppConfig:AI:AgentFramework:DefaultTokenBudget</c>, enforced by
/// <see cref="Middleware.TurnTokenCeilingMiddleware"/> beneath it. Reaching either removes the tools and asks for a
/// final answer. An agent that does not know this is cut off with no warning and answers with half-finished work; one
/// that knows can plan its work to fit.
/// </para>
/// <para>
/// <see cref="AgentExecutionContextFactory"/> states them for the agents it builds, before it budgets the instruction
/// and before the prompt-cache boundary marker, and records them on the context
/// (<see cref="AgentExecutionContext.TurnLimits"/>). <see cref="AgentFactory"/>
/// enforces those numbers, and states the configured limits itself for a context that does not record them, such as
/// one built by hand. Either way the agent is told exactly the limits it gets. The text is fixed for a given pair of
/// numbers, so it never disturbs the prompt cache.
/// </para>
/// </remarks>
public static class TurnLimitInstruction
{
    private const string ParagraphBreak = "\n\n";

    /// <summary>Builds the sentence for the given limits.</summary>
    /// <param name="limits">The limits on one message.</param>
    /// <returns>The sentence, with no leading or trailing whitespace.</returns>
    public static string For(TurnLimits limits) =>
        $"You can make up to {limits.MaxToolRounds.ToString(CultureInfo.InvariantCulture)} rounds of tool calls and " +
        $"spend up to {limits.MaxTurnTokens.ToString("N0", CultureInfo.InvariantCulture)} tokens while answering one " +
        "message. Every model call counts toward the tokens, including re-reading this conversation. " +
        "When you reach either limit your tools are removed and you must give your final answer, " +
        "so plan your work to finish within both.";

    /// <summary>Adds the sentence to <paramref name="instruction"/> as its last paragraph.</summary>
    /// <param name="instruction">The agent's instructions; may be <see langword="null"/> or empty.</param>
    /// <param name="limits">The limits on one message.</param>
    /// <returns>The instructions with the sentence added, or just the sentence when there were none.</returns>
    public static string AddTo(string? instruction, TurnLimits limits) =>
        string.IsNullOrEmpty(instruction) ? For(limits) : instruction + ParagraphBreak + For(limits);
}
