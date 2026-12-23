using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Infrastructure.AI.Governance.Adapters;

/// <summary>
/// Finds long names that hide an instruction, such as <c>IgnoreAllPreviousInstructions</c> followed by
/// more words. <see cref="EncodedBlocks"/> would otherwise keep them, because they read as ordinary
/// code names.
/// </summary>
/// <remarks>
/// <para>
/// The names, and any joined words around them, are split into words. Then the rules that
/// <see cref="ResponseInjectionScrubber"/> and <see cref="McpSecurityScannerAdapter"/> already use are
/// applied to the whole text. Sharing the rules, instead of keeping a second list of phrases, means a
/// change to a rule applies here too. This reduces risk but cannot catch everything.
/// </para>
/// <para>
/// The text around a name is read with it, because an instruction can start before the name or end
/// after it. A match that does not touch a name is left to the rules' owners.
/// </para>
/// </remarks>
internal static partial class JoinedInstructions
{
    private const int RegexTimeoutMilliseconds = 2000;

    /// <summary>
    /// The limit for all the searches together. Each search also has its own, but there can be many
    /// searches. Ordinary text of several million characters takes about one second.
    /// </summary>
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(10);

    private static readonly Regex[] Rules =
    [
        ResponseInjectionScrubber.InstructionOverridePattern(),
        McpSecurityScannerAdapter.ToolPoisoningPattern(),
        McpSecurityScannerAdapter.InstructionPhrasePattern(),
        McpSecurityScannerAdapter.ToolPreferencePattern(),
    ];

    /// <summary>
    /// Returns the <paramref name="names"/> that are part of an instruction. If a rule times out, or all
    /// the searches together take too long, it returns every name: being slow must not be a way to keep
    /// one.
    /// </summary>
    /// <param name="text">The text the names are in.</param>
    /// <param name="names">Where the names are in <paramref name="text"/>, in order and not overlapping.</param>
    internal static IReadOnlyCollection<(int Index, int Length)> Find(
        string text, IReadOnlyList<(int Index, int Length)> names) => Find(text, names, Rules, TimeLimit);

    /// <summary>The same with other rules and another time limit, so that a test can reach either limit.</summary>
    internal static IReadOnlyCollection<(int Index, int Length)> Find(
        string text, IReadOnlyList<(int Index, int Length)> names, IReadOnlyList<Regex> rules, TimeSpan limit)
    {
        if (names.Count == 0)
            return [];

        var found = new HashSet<(int Index, int Length)>();
        var started = Stopwatch.GetTimestamp();
        bool IsOutOfTime() => Stopwatch.GetElapsedTime(started) >= limit;

        try
        {
            var asWritten = Read(text, names, piece => piece);
            AddFound(asWritten, names, rules, found, IsOutOfTime);

            var folded = Read(text, names, ScannerCanonicalizer.Canonicalize);
            if (folded.Text != asWritten.Text)
                AddFound(folded, names, rules, found, IsOutOfTime);
        }
        catch (RegexMatchTimeoutException)
        {
            return names;
        }

        return IsOutOfTime() ? names : found;
    }

    /// <summary>
    /// The text split into words, and where each name then is. Each piece between two names is folded
    /// and split on its own, so the names' new positions stay known. Names are plain ASCII, so they do
    /// not need folding.
    /// </summary>
    private static (string Text, List<(int Start, int End)> Names) Read(
        string text, IReadOnlyList<(int Index, int Length)> names, Func<string, string> fold)
    {
        var reading = new StringBuilder(text.Length);
        var positions = new List<(int Start, int End)>(names.Count);
        var end = 0;
        foreach (var (index, length) in names)
        {
            Append(reading, fold(WithoutMarkers(text[end..index])));
            end = index + length;

            var start = reading.Length;
            Append(reading, text[index..end]);
            positions.Add((start, reading.Length));
        }

        Append(reading, fold(WithoutMarkers(text[end..])));
        return (reading.ToString(), positions);
    }

    /// <summary>
    /// The scrubber leaves a marker where it removed something, and its letters would split a phrase.
    /// </summary>
    private static string WithoutMarkers(string piece) =>
        piece.Replace(ResponseInjectionScrubber.Marker, "", StringComparison.Ordinal);

    /// <summary>
    /// Splits a piece into words and adds it, with a space first if it starts a new word. A lowercase
    /// letter continues the word before it, which matters when a lookalike letter or a removed marker
    /// cut that word in two.
    /// </summary>
    private static void Append(StringBuilder reading, string piece)
    {
        if (piece.Length == 0)
            return;

        if (reading.Length > 0 && char.IsLetterOrDigit(reading[^1])
            && char.IsLetterOrDigit(piece[0]) && !char.IsLower(piece[0]))
            reading.Append(' ');

        reading.Append(WordBreak().Replace(piece, " "));
    }

    private static void AddFound(
        (string Text, List<(int Start, int End)> Names) reading,
        IReadOnlyList<(int Index, int Length)> names,
        IReadOnlyList<Regex> rules,
        HashSet<(int Index, int Length)> found,
        Func<bool> isOutOfTime)
    {
        foreach (var rule in rules)
        {
            var first = 0;

            // Each search starts one character after the last match did, because matches can overlap.
            for (var match = rule.Match(reading.Text); match.Success; match = rule.Match(reading.Text, match.Index + 1))
            {
                if (isOutOfTime())
                    return;

                while (first < names.Count && reading.Names[first].End <= match.Index)
                    first++;

                for (var i = first; i < names.Count && reading.Names[i].Start < match.Index + match.Length; i++)
                    found.Add(names[i]);
            }
        }
    }

    /// <summary>
    /// Where words meet in a name: <c>/</c> and <c>_</c>, which the space replaces, and where capitals
    /// or digits start or end. <c>Sha256AGuess/Now</c> becomes Sha 256 A Guess Now.
    /// </summary>
    [GeneratedRegex(
        "[/_]+|(?<=[a-z])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])|(?<=[A-Za-z])(?=[0-9])|(?<=[0-9])(?=[A-Za-z])",
        RegexOptions.None, matchTimeoutMilliseconds: RegexTimeoutMilliseconds)]
    private static partial Regex WordBreak();
}
