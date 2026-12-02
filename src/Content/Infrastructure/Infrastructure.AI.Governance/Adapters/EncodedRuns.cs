using System.Text.RegularExpressions;

namespace Infrastructure.AI.Governance.Adapters;

/// <summary>
/// The encoded-block rule's judgement of one long run of base64-alphabet characters, shared by
/// <see cref="ResponseInjectionScrubber"/> (which removes a run it does not keep) and
/// <see cref="McpSecurityScannerAdapter"/> (which flags one).
/// </summary>
/// <remarks>
/// <para>
/// A 40+ character run can hide an encoded instruction, but an ordinary file path is the same shape:
/// <c>/</c> is the only separator the run's character class contains. A run is kept when it reads
/// like words separated by slashes and does not decode to readable text: it contains a slash, every
/// piece between slashes is under <see cref="MinimumLength"/> characters (the length at which the
/// same piece written with spaces would itself be a run), and
/// <see cref="ReadableDecodeCheck.DecodesToReadableText"/> finds no readable decoding. A run ending
/// in <c>=</c> padding, or longer than <see cref="MaximumPathLength"/>, is never kept. One call
/// judges at most <see cref="JudgingBudget"/> characters of path-shaped runs; a run past that is not
/// kept either.
/// </para>
/// <para>
/// A kept run is then judged as the same text written with spaces: each filter runs its phrase rules
/// again over a copy of the text with every slash turned into a space. The copy has the same length
/// as the original, so every position lines up.
/// </para>
/// </remarks>
internal static class EncodedRuns
{
    /// <summary>The run length, excluding <c>=</c> padding, at which the rule applies.</summary>
    internal const int MinimumLength = 40;

    /// <summary>
    /// The longest run that can be kept, matching Linux's path-length limit (<c>PATH_MAX</c>). A
    /// longer run is not an ordinary path, and judging it would cost time and memory in proportion
    /// to its length.
    /// </summary>
    internal const int MaximumPathLength = 4096;

    /// <summary>
    /// The most characters of path-shaped runs one call judges. Judging costs time in proportion to
    /// the characters judged, so this bounds the cost of a large response; a run past the budget is
    /// not kept, and the encoded-block rule applies to it as if it were not path-shaped.
    /// </summary>
    internal const int JudgingBudget = 256 * 1024;

    /// <summary>A run's position in the text it was found in.</summary>
    /// <param name="Index">Zero-based index of the run's first character.</param>
    /// <param name="Length">Number of characters in the run, including any <c>=</c> padding.</param>
    internal readonly record struct Run(int Index, int Length);

    /// <summary>
    /// Turns the rule's pattern matches into runs. A match that starts on the character after an
    /// unescaped backslash starts inside a JSON escape (<c>\n</c>, or a four-digit
    /// <c>\u</c> escape), so the run starts after the escape instead: removing the run then leaves the
    /// escape, and the JSON, intact. A match too short once the escape is excluded is not a run.
    /// </summary>
    /// <param name="content">The text the pattern was matched against.</param>
    /// <param name="matches">The rule pattern's matches, already enumerated.</param>
    internal static IReadOnlyList<Run> FromMatches(string content, MatchCollection matches)
    {
        var runs = new List<Run>(matches.Count);
        foreach (Match match in matches)
        {
            var escape = EscapeLength(content, match.Index);
            var run = new Run(match.Index + escape, match.Length - escape);
            if (content.AsSpan(run.Index, run.Length).TrimEnd('=').Length >= MinimumLength)
                runs.Add(run);
        }
        return runs;
    }

    /// <summary>
    /// <see langword="true"/> when <paramref name="run"/> reads like slash-separated words and does
    /// not decode to readable text. A path-shaped run is judged only while it fits in
    /// <paramref name="budget"/>, which it then uses up; one that does not fit is not kept.
    /// </summary>
    /// <param name="run">The run to judge.</param>
    /// <param name="budget">
    /// Characters left to judge in this call: start each call at <see cref="JudgingBudget"/>.
    /// </param>
    internal static bool IsKept(ReadOnlySpan<char> run, ref int budget)
    {
        if (!IsPathShaped(run) || run.Length > budget)
            return false;
        budget -= run.Length;
        return !ReadableDecodeCheck.DecodesToReadableText(run);
    }

    private static bool IsPathShaped(ReadOnlySpan<char> run)
    {
        if (run.Length > MaximumPathLength || run[^1] == '=' || !run.Contains('/'))
            return false;

        var piece = 0;
        foreach (var c in run)
        {
            piece = c == '/' ? 0 : piece + 1;
            if (piece >= MinimumLength)
                return false;
        }
        return true;
    }

    private static int EscapeLength(string content, int start)
    {
        var backslashes = 0;
        for (var i = start - 1; i >= 0 && content[i] == '\\'; i--)
            backslashes++;
        if (backslashes % 2 == 0)
            return 0;
        if (content[start] != 'u')
            return 1;

        var length = 1;
        while (length < 5 && start + length < content.Length && char.IsAsciiHexDigit(content[start + length]))
            length++;
        return length;
    }
}
