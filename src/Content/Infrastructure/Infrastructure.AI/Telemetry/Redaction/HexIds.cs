using System.Text.RegularExpressions;

namespace Infrastructure.AI.Telemetry.Redaction;

/// <summary>
/// Recognises hashes, trace ids and GUIDs. The number rules allow letters next to a number, and a long
/// hexadecimal id often contains enough digits in a row to look like one.
/// </summary>
/// <remarks>
/// Letters do not protect a number unless the whole run could be an id. A span id with fewer than four
/// letters (about one in ten) is not recognised, because a number with a letter beside it can look the
/// same.
/// </remarks>
internal static class HexIds
{
    /// <summary>The lengths of a span id, a trace id or MD5 hash, and the SHA-1, SHA-256, SHA-384 and SHA-512 hashes.</summary>
    private static readonly int[] Lengths = [16, 32, 40, 64, 96, 128];

    /// <summary>Nearly every id longer than a span id has at least this many letters.</summary>
    private const int MinLetters = 4;

    private const int GuidLength = 36;

    /// <summary>
    /// How far to read on each side of a match. Without a limit, every number in a very long run would
    /// read the whole run again. A run that reaches it is longer than every id.
    /// </summary>
    private const int MaxReach = 128;

    /// <summary>Whether <paramref name="match"/> is inside a GUID, or a hexadecimal id with enough letters.</summary>
    internal static bool Contains(string text, Match match)
    {
        var matchEnd = match.Index + match.Length;
        var start = match.Index;
        var end = matchEnd;
        while (start > 0 && match.Index - start < MaxReach && char.IsAsciiLetterOrDigit(text[start - 1])
            && !IsAfterUrlEscape(text, start))
            start--;
        while (end < text.Length && end - matchEnd < MaxReach && char.IsAsciiLetterOrDigit(text[end]))
            end++;

        var run = text.AsSpan(start, end - start);
        return (Lengths.Contains(run.Length) && IsHexWithLetters(run)) || IsInGuid(text, match.Index, matchEnd);
    }

    /// <summary>
    /// Returns the length of <paramref name="match"/>, found in <paramref name="text"/>, or 0 when it is inside an id
    /// (<see cref="Contains"/>).
    /// </summary>
    internal static int GenuineLength(string text, Match match) => Contains(text, match) ? 0 : match.Length;

    private static bool IsAfterUrlEscape(string text, int position) =>
        position >= 3 && text[position - 3] == '%'
        && char.IsAsciiHexDigit(text[position - 2]) && char.IsAsciiHexDigit(text[position - 1]);

    /// <summary>Tries each place a GUID around the match could start, because a hyphen can come directly before one.</summary>
    private static bool IsInGuid(string text, int matchStart, int matchEnd)
    {
        var last = Math.Min(matchStart, text.Length - GuidLength);
        for (var start = Math.Max(0, matchEnd - GuidLength); start <= last; start++)
        {
            if (Guid.TryParseExact(text.AsSpan(start, GuidLength), "D", out _))
                return true;
        }

        return false;
    }

    private static bool IsHexWithLetters(ReadOnlySpan<char> run)
    {
        var letters = 0;
        foreach (var character in run)
        {
            if (!char.IsAsciiHexDigit(character))
                return false;
            if (char.IsAsciiLetter(character))
                letters++;
        }

        return letters >= MinLetters;
    }
}
