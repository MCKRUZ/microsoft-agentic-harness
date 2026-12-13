namespace Application.AI.Common.Factories;

/// <summary>
/// The sentence that tells an agent how many rounds of tool calls it may make while answering one message,
/// added to the end of its instructions.
/// </summary>
/// <remarks>
/// <para>
/// The limit is <c>AppConfig:AI:AgentFramework:MaxToolRoundsPerRequest</c>, enforced by the function-invoking
/// client <see cref="AgentFactory"/> builds. On the last round that client removes the tools and asks for a final
/// answer. An agent that does not know this is cut off with no warning and answers with half-finished work; one
/// that knows can plan its work to fit.
/// </para>
/// <para>
/// The text is fixed for a given limit, so it belongs with the stable instructions, before the prompt-cache
/// boundary marker, and changes nothing about what is cached from one turn to the next.
/// </para>
/// </remarks>
public static class ToolRoundLimitInstruction
{
    /// <summary>Builds the sentence for the given limit.</summary>
    /// <param name="maxToolRounds">The configured rounds of tool calls allowed per message.</param>
    /// <returns>The sentence, starting on a new paragraph.</returns>
    public static string For(int maxToolRounds) =>
        $"\n\nYou can make up to {maxToolRounds} rounds of tool calls while answering one message. " +
        "On the last round your tools are removed and you must give your final answer, " +
        "so plan your work to finish within that.";

    /// <summary>
    /// Appends the sentence to <paramref name="instruction"/> when the agent has tools to call; returns the
    /// instruction unchanged otherwise.
    /// </summary>
    /// <param name="instruction">The agent's instructions; may be <see langword="null"/>.</param>
    /// <param name="hasTools">Whether the agent can call any tool.</param>
    /// <param name="maxToolRounds">The configured rounds of tool calls allowed per message.</param>
    /// <returns>The instructions with the sentence added, or unchanged.</returns>
    public static string? AppendTo(string? instruction, bool hasTools, int maxToolRounds) =>
        hasTools ? (instruction ?? string.Empty) + For(maxToolRounds) : instruction;
}
