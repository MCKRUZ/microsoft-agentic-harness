namespace Domain.AI.Governance;

/// <summary>
/// One response's allowance for the sanitizers' costlier judging work, shared by every piece of that
/// response a sanitizer is handed.
/// </summary>
/// <remarks>
/// <para>
/// A tool result can reach the sanitizers as several pieces (an MCP result's content blocks, and the
/// blocks nested inside them), each sanitized by its own call. Create one budget per response and pass
/// the same instance to every call for that response, so the response as a whole is judged within
/// one allowance. A call made without a budget gets a fresh one of its own.
/// </para>
/// <para>
/// Mutable and not thread-safe by design: it lives for one response and is spent by the calls that
/// sanitize that response, in order. Never share an instance across responses or store one on a
/// long-lived sanitizer.
/// </para>
/// </remarks>
public sealed class SanitizationBudget
{
    /// <summary>The characters of text one response may have judged.</summary>
    public const int JudgingCharacters = 256 * 1024;

    /// <summary>Characters of judging left in this response's allowance.</summary>
    public int RemainingJudgingCharacters { get; private set; } = JudgingCharacters;

    /// <summary>
    /// Spends <paramref name="characters"/> from the allowance when they fit in what is left.
    /// </summary>
    /// <param name="characters">The characters about to be judged.</param>
    /// <returns>
    /// <see langword="true"/> when they fit and were spent; <see langword="false"/> when they do not
    /// fit, in which case nothing is spent.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="characters"/> is negative.</exception>
    public bool TrySpendJudging(int characters)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(characters);

        if (characters > RemainingJudgingCharacters)
            return false;

        RemainingJudgingCharacters -= characters;
        return true;
    }
}
