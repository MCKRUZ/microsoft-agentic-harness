namespace Application.AI.Common.Factories;

/// <summary>
/// The sentence that tells an agent how many rounds of tool calls it may make while answering one message,
/// added as the last paragraph of its instructions.
/// </summary>
/// <remarks>
/// <para>
/// The limit is <c>AppConfig:AI:AgentFramework:MaxToolRoundsPerRequest</c>, enforced by the function-invoking
/// client <see cref="AgentFactory"/> builds. On the last round that client removes the tools and asks for a final
/// answer. An agent that does not know this is cut off with no warning and answers with half-finished work; one
/// that knows can plan its work to fit.
/// </para>
/// <para>
/// <see cref="AgentExecutionContextFactory"/> states it for the agents it builds, before it budgets the instruction
/// and before the prompt-cache boundary marker, and records the number on the context. <see cref="AgentFactory"/>
/// enforces that number, and states the configured limit itself for a context that does not record one, such as
/// one built by hand. Either way the agent is told exactly the limit it gets.
/// </para>
/// </remarks>
public static class ToolRoundLimitInstruction
{
    private const string ParagraphBreak = "\n\n";

    /// <summary>Builds the sentence for the given limit.</summary>
    /// <param name="maxToolRounds">The rounds of tool calls allowed per message.</param>
    /// <returns>The sentence, with no leading or trailing whitespace.</returns>
    public static string For(int maxToolRounds) =>
        $"You can make up to {maxToolRounds} rounds of tool calls while answering one message. " +
        "On the last round your tools are removed and you must give your final answer, " +
        "so plan your work to finish within that.";

    /// <summary>Adds the sentence to <paramref name="instruction"/> as its last paragraph.</summary>
    /// <param name="instruction">The agent's instructions; may be <see langword="null"/> or empty.</param>
    /// <param name="maxToolRounds">The rounds of tool calls allowed per message.</param>
    /// <returns>The instructions with the sentence added, or just the sentence when there were none.</returns>
    public static string AddTo(string? instruction, int maxToolRounds) =>
        string.IsNullOrEmpty(instruction)
            ? For(maxToolRounds)
            : instruction + ParagraphBreak + For(maxToolRounds);
}
