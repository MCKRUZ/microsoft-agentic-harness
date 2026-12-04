using System.Text.RegularExpressions;

namespace Infrastructure.AI.Evaluation.Metrics;

/// <summary>
/// An agent's reply, split into its <c>ANSWER:</c> and <c>SOURCE:</c> lines. A line that is missing or repeated is
/// null, because a reply that offers two answers has not given one.
/// </summary>
internal sealed partial record GroundedAnswerReply
{
    private const int MatchTimeoutMs = 1000;

    private string Text { get; init; } = string.Empty;

    private string? Answer { get; init; }

    /// <summary>The source path with any trailing line number removed, or null.</summary>
    public string? Source { get; private init; }

    /// <summary>Splits a reply into its parts.</summary>
    public static GroundedAnswerReply Parse(string text)
    {
        var source = SingleLine(SourceLine(), text);
        return new GroundedAnswerReply
        {
            Text = text,
            Answer = SingleLine(AnswerLine(), text),
            Source = string.IsNullOrEmpty(source) ? null : Clean(LineSuffix().Replace(source, string.Empty))
        };
    }

    /// <summary>Whether the reply's one answer equals the expected value.</summary>
    public bool HasAnswer(string expected, bool ignoreCase) =>
        Answer is not null && string.Equals(
            Answer, Clean(expected), ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>Whether the whole expected value appears anywhere in the reply, whatever its format.</summary>
    public bool Mentions(string expected) =>
        Regex.IsMatch(
            Spaces().Replace(Text, " "),
            $@"(?<!\w){Regex.Escape(Clean(expected))}(?!\w)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(MatchTimeoutMs));

    private static string? SingleLine(Regex line, string text)
    {
        var matches = line.Matches(text);
        return matches.Count == 1 ? Clean(matches[0].Groups[1].Value) : null;
    }

    private static string Clean(string value) =>
        Spaces().Replace(value, " ").Trim(' ', '"', '\'', '`', '*', '“', '”', '‘', '’');

    [GeneratedRegex(@"^[ \t>*_`-]*ANSWER[*_`]*[ \t]*:([^\r\n]*)",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex AnswerLine();

    [GeneratedRegex(@"^[ \t>*_`-]*SOURCE[*_`]*[ \t]*:([^\r\n]*)",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex SourceLine();

    [GeneratedRegex(@":\d+(-\d+)?$", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex LineSuffix();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex Spaces();
}
