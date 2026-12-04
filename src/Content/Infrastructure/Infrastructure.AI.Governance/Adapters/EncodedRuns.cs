using System.Text;
using System.Text.RegularExpressions;
using Domain.AI.Governance;

namespace Infrastructure.AI.Governance.Adapters;

/// <summary>
/// The encoded-block rule's judgement of one long run of base64-alphabet characters, shared by
/// <see cref="ResponseInjectionScrubber"/> (which removes a run it does not keep) and
/// <see cref="McpSecurityScannerAdapter"/> (which flags one).
/// </summary>
/// <remarks>
/// <para>
/// A 40+ character run can hide an encoded instruction, but ordinary file paths and code names are
/// the same shape: <c>/</c> is the only separator the run's character class contains, and a long type
/// or test name is joined-up words with no separator at all. A run is kept when it reads like words
/// and does not decode to readable text: every piece between slashes is either under
/// <see cref="MinimumLength"/> characters (the length at which the same piece written with spaces
/// would itself be a run) or reads like one name made of joined words (see <see cref="IsName"/>), and
/// <see cref="ReadableDecodeCheck.DecodesToReadableText"/> finds no readable decoding. A run ending in
/// <c>=</c> padding, or longer than <see cref="MaximumPathLength"/>, is never kept. Judging a
/// word-shaped run spends its length from the response's <see cref="SanitizationBudget"/>; a run that
/// does not fit in what is left is not kept either.
/// </para>
/// <para>
/// A kept run is then judged as the same text written with spaces: each filter runs its phrase rules
/// again over the copies <see cref="SpacedCopies"/> makes, with every slash turned into a space and a
/// space put between the words of every long name. The scrubber also judges a run holding a long name
/// by the <see cref="McpSecurityScannerAdapter"/>'s wider phrase list, since a long name is a place
/// joined-up instructions can hide.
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
    /// The longest word a name can contain. Longer than any word in this repository's own long names,
    /// and than most English words; a long run of one letter case alone is not a name.
    /// </summary>
    internal const int LongestNameWord = 20;

    /// <summary>
    /// The most one-character words a name can contain (an interface prefix, a single digit). Random
    /// base64 changes case and switches between letters and digits constantly, so it splits into many
    /// one-character words.
    /// </summary>
    internal const int MostOneCharacterWords = 2;

    /// <summary>A run's position in the text it was found in.</summary>
    /// <param name="Index">Zero-based index of the run's first character.</param>
    /// <param name="Length">Number of characters in the run, including any <c>=</c> padding.</param>
    internal readonly record struct Run(int Index, int Length);

    /// <summary>A copy of a text with its runs spaced out, and where each run lies in the copy.</summary>
    /// <param name="Text">The copy.</param>
    /// <param name="Runs">Each run's position in <paramref name="Text"/>, in the same order as the original runs.</param>
    internal readonly record struct SpacedText(string Text, IReadOnlyList<Run> Runs);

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
    /// <see langword="true"/> when <paramref name="run"/> reads like words and does not decode to
    /// readable text. A word-shaped run is judged only while it fits in <paramref name="budget"/>,
    /// which it then spends; one that does not fit is not kept. Judging costs time in proportion to
    /// the characters judged, so the budget bounds the cost of judging one response.
    /// </summary>
    /// <param name="run">The run to judge.</param>
    /// <param name="budget">The judging allowance of the response the run belongs to.</param>
    internal static bool IsKept(ReadOnlySpan<char> run, SanitizationBudget budget)
    {
        if (!IsWordShaped(run) || !budget.TrySpendJudging(run.Length))
            return false;
        return !ReadableDecodeCheck.DecodesToReadableText(run);
    }

    /// <summary>
    /// Copies of <paramref name="content"/> with every slash turned into a space and a space put between
    /// the words of each piece of a run that <see cref="IsName"/> accepts, the way the same name would
    /// read written as separate words. In the first copy a digit stays with the word before it, so
    /// <c>Base64</c> stays one word; in the second, made only when it differs from the first, each digit
    /// of a long name is a space, so words a name joins with digits read as separate words too. A
    /// phrase rule judges a kept run by every copy.
    /// </summary>
    /// <param name="content">The text the runs were found in.</param>
    /// <param name="runs">The runs, in order and not overlapping.</param>
    internal static IReadOnlyList<SpacedText> SpacedCopies(string content, IReadOnlyList<Run> runs)
    {
        var (anyName, anyNameWithDigit) = FindNames(content, runs);
        if (!anyName)
            return [new SpacedText(content.Replace('/', ' '), runs)];

        var joined = SpaceOutWords(content, runs, digitsAsSpaces: false);
        return anyNameWithDigit ? [joined, SpaceOutWords(content, runs, digitsAsSpaces: true)] : [joined];
    }

    /// <summary>
    /// Whether any run holds a piece that <see cref="AppendRunSpacedOut"/> spaces out, and whether any
    /// such piece contains a digit, which is exactly when the second copy differs from the first.
    /// </summary>
    private static (bool AnyName, bool AnyNameWithDigit) FindNames(string content, IReadOnlyList<Run> runs)
    {
        var anyName = false;
        foreach (var run in runs)
        {
            var text = content.AsSpan(run.Index, run.Length);
            foreach (var range in text.Split('/'))
            {
                var piece = text[range];
                if (piece.Length < MinimumLength || !IsName(piece))
                    continue;
                if (piece.ContainsAnyInRange('0', '9'))
                    return (true, true);
                anyName = true;
            }
        }
        return (anyName, false);
    }

    private static SpacedText SpaceOutWords(string content, IReadOnlyList<Run> runs, bool digitsAsSpaces)
    {
        var copy = new StringBuilder(content.Length + content.Length / 4);
        var spacedRuns = new Run[runs.Count];
        var copied = 0;
        for (var i = 0; i < runs.Count; i++)
        {
            var run = runs[i];
            AppendWithSlashesAsSpaces(copy, content.AsSpan(copied, run.Index - copied));
            var start = copy.Length;
            AppendRunSpacedOut(copy, content.AsSpan(run.Index, run.Length), digitsAsSpaces);
            spacedRuns[i] = new Run(start, copy.Length - start);
            copied = run.Index + run.Length;
        }
        AppendWithSlashesAsSpaces(copy, content.AsSpan(copied));
        return new SpacedText(copy.ToString(), spacedRuns);
    }

    /// <summary>
    /// <see langword="true"/> when a piece of <paramref name="run"/> between slashes is a name of
    /// <see cref="MinimumLength"/> or more characters that <see cref="IsName"/> accepts.
    /// </summary>
    /// <param name="run">The run to inspect.</param>
    internal static bool HoldsName(ReadOnlySpan<char> run)
    {
        foreach (var range in run.Split('/'))
        {
            var piece = run[range];
            if (piece.Length >= MinimumLength && IsName(piece))
                return true;
        }
        return false;
    }

    /// <summary>
    /// <see langword="true"/> when <paramref name="piece"/> reads like one name made of joined words,
    /// such as <c>SkillDiscoveryServiceCollectionExtensions</c>: letters and digits only, split into
    /// words at every change of letter case and every change between letters and digits, with no word
    /// longer than <see cref="LongestNameWord"/> and at most <see cref="MostOneCharacterWords"/> words
    /// of one character.
    /// </summary>
    /// <param name="piece">A run, or a piece of one between slashes.</param>
    internal static bool IsName(ReadOnlySpan<char> piece)
    {
        var oneCharacterWords = 0;
        var i = 0;
        while (i < piece.Length)
        {
            var end = WordEnd(piece, i);
            if (end == i || end - i > LongestNameWord)
                return false;
            if (end - i == 1 && ++oneCharacterWords > MostOneCharacterWords)
                return false;
            i = end;
        }
        return true;
    }

    /// <summary>
    /// Where the word starting at <paramref name="start"/> ends: a run of digits, a run of lowercase
    /// letters, an uppercase letter followed by lowercase letters, or a run of uppercase letters not
    /// followed by a lowercase one (whose last letter then starts the next word). Returns
    /// <paramref name="start"/> for a character that is in none of those.
    /// </summary>
    private static int WordEnd(ReadOnlySpan<char> piece, int start)
    {
        var c = piece[start];
        if (char.IsAsciiDigit(c))
            return SkipWhile(piece, start, char.IsAsciiDigit);
        if (char.IsAsciiLetterLower(c))
            return SkipWhile(piece, start, char.IsAsciiLetterLower);
        if (!char.IsAsciiLetterUpper(c))
            return start;

        var upperEnd = SkipWhile(piece, start, char.IsAsciiLetterUpper);
        if (upperEnd == piece.Length || !char.IsAsciiLetterLower(piece[upperEnd]))
            return upperEnd;
        return upperEnd - 1 > start ? upperEnd - 1 : SkipWhile(piece, upperEnd, char.IsAsciiLetterLower);
    }

    private static int SkipWhile(ReadOnlySpan<char> piece, int start, Func<char, bool> keep)
    {
        var i = start;
        while (i < piece.Length && keep(piece[i]))
            i++;
        return i;
    }

    private static bool IsWordShaped(ReadOnlySpan<char> run)
    {
        if (run.Length > MaximumPathLength || run[^1] == '=')
            return false;

        foreach (var range in run.Split('/'))
        {
            var piece = run[range];
            if (piece.Length >= MinimumLength && !IsName(piece))
                return false;
        }
        return true;
    }

    private static void AppendWithSlashesAsSpaces(StringBuilder copy, ReadOnlySpan<char> text)
    {
        foreach (var c in text)
            copy.Append(c == '/' ? ' ' : c);
    }

    private static void AppendRunSpacedOut(StringBuilder copy, ReadOnlySpan<char> run, bool digitsAsSpaces)
    {
        var first = true;
        foreach (var range in run.Split('/'))
        {
            if (!first)
                copy.Append(' ');
            first = false;

            var piece = run[range];
            if (piece.Length < MinimumLength || !IsName(piece))
            {
                copy.Append(piece);
                continue;
            }
            for (var i = 0; i < piece.Length; i++)
            {
                if (i > 0 && StartsAWord(piece, i))
                    copy.Append(' ');
                copy.Append(digitsAsSpaces && char.IsAsciiDigit(piece[i]) ? ' ' : piece[i]);
            }
        }
    }

    private static bool StartsAWord(ReadOnlySpan<char> piece, int i) =>
        char.IsAsciiLetterUpper(piece[i])
        && (!char.IsAsciiLetterUpper(piece[i - 1])
            || (i + 1 < piece.Length && char.IsAsciiLetterLower(piece[i + 1])));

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
