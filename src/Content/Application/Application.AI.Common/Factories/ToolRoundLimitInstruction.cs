using System.Diagnostics.CodeAnalysis;
using Domain.AI.Caching;

namespace Application.AI.Common.Factories;

/// <summary>
/// The sentence that tells an agent how many rounds of tool calls it may make while answering one message,
/// added to its instructions by <see cref="AgentExecutionContextFactory"/> and <see cref="AgentFactory"/>.
/// </summary>
/// <remarks>
/// <para>
/// The limit is <c>AppConfig:AI:AgentFramework:MaxToolRoundsPerRequest</c>, enforced by the function-invoking
/// client <see cref="AgentFactory"/> builds. On the last round that client removes the tools and asks for a final
/// answer. An agent that does not know this is cut off with no warning and answers with half-finished work; one
/// that knows can plan its work to fit.
/// </para>
/// <para>
/// <see cref="AgentFactory"/> adds it, because that is where the limit is enforced: every agent built there, however
/// its context was made, is both limited and told. <see cref="AgentExecutionContextFactory"/> adds it first, so the
/// instructions it budgets are the ones the model is sent; the factory then finds a limit already stated and leaves
/// it. If a configuration reload changes the number between those two reads, the stated number is the earlier one
/// for that agent. The text is fixed for a given limit, so it goes with the stable
/// instructions, before <see cref="PromptCacheConventions.CacheBoundaryMarker"/> when the instructions end with it,
/// and changes nothing about what is cached from one turn to the next.
/// </para>
/// </remarks>
public static class ToolRoundLimitInstruction
{
    private const string ParagraphBreak = "\n\n";

    // The part of the sentence that does not depend on the number, so a limit already stated is found whatever
    // number it gives.
    private const string LimitPhrase = " rounds of tool calls while answering one message.";

    /// <summary>Builds the sentence for the given limit.</summary>
    /// <param name="maxToolRounds">The configured rounds of tool calls allowed per message.</param>
    /// <returns>The sentence, with no leading or trailing whitespace.</returns>
    public static string For(int maxToolRounds) =>
        $"You can make up to {maxToolRounds}{LimitPhrase} " +
        "On the last round your tools are removed and you must give your final answer, " +
        "so plan your work to finish within that.";

    /// <summary>
    /// Adds the sentence to <paramref name="instruction"/> as its last paragraph when the agent has tools to call.
    /// </summary>
    /// <param name="instruction">The agent's instructions; may be <see langword="null"/> or empty.</param>
    /// <param name="hasTools">Whether the agent can call any tool.</param>
    /// <param name="maxToolRounds">The configured rounds of tool calls allowed per message.</param>
    /// <returns>
    /// The instructions with the sentence added; just the sentence when there were no instructions; or the
    /// instructions unchanged when the agent has no tools or they already state a limit.
    /// </returns>
    [return: NotNullIfNotNull(nameof(instruction))]
    public static string? AddTo(string? instruction, bool hasTools, int maxToolRounds)
    {
        if (!hasTools)
            return instruction;

        var sentence = For(maxToolRounds);
        if (string.IsNullOrEmpty(instruction))
            return sentence;
        if (instruction.Contains(LimitPhrase, StringComparison.Ordinal))
            return instruction;

        const string marker = PromptCacheConventions.CacheBoundaryMarker;
        return instruction.EndsWith(marker, StringComparison.Ordinal)
            ? instruction[..^marker.Length] + ParagraphBreak + sentence + marker
            : instruction + ParagraphBreak + sentence;
    }
}
