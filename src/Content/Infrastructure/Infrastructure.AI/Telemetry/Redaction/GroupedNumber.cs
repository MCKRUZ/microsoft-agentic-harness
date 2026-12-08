using System.Buffers;
using System.Text.RegularExpressions;

namespace Infrastructure.AI.Telemetry.Redaction;

/// <summary>
/// Finds numbers whose groups can have anything but letters and digits between them
/// (<see cref="Separator"/>). Many ordinary numbers match such a loose pattern, so a match counts only when
/// its groups, put together, pass their check digits.
/// </summary>
internal static class GroupedNumber
{
    /// <summary>
    /// Up to 12 characters that are not letters or digits. An HTML code or URL escape counts as one, and its
    /// letters and digits are never read as part of a group. Unicode counts the Japanese long vowel mark as a
    /// letter, but it is also used as a dash.
    /// </summary>
    internal const string Separator = @"(?>&#?[A-Za-z0-9]{1,6};|%[0-9A-Fa-f]{2}|[^\p{L}\p{Nd}]|[\u30FC\uFF70]){1,12}";

    private const string Name = "group";

    private static readonly SearchValues<char> JsonMarks = SearchValues.Create("\",[]{}");

    /// <summary>A pattern for one group.</summary>
    internal static string Group(string pattern) => $"(?<{Name}>{pattern})";

    /// <summary>A pattern for <paramref name="groups"/> with a separator between each two.</summary>
    internal static string Separated(params string[] groups) =>
        string.Join(Separator, groups.Select(Group));

    /// <summary>A pattern for <paramref name="groups"/> where each separator can be missing.</summary>
    internal static string OptionallySeparated(params string[] groups) =>
        string.Join($"(?:{Separator})?", groups.Select(Group));

    /// <summary>
    /// Returns how much of <paramref name="match"/>, up to the end of a group, is genuine, or 0. A last
    /// group that makes the check fail can be a separate number.
    /// </summary>
    internal static int GenuineLength(Match match, Func<string, bool> isGenuine)
    {
        var groups = match.Groups[Name].Captures;
        for (var count = groups.Count; count > 0; count--)
        {
            if (isGenuine(string.Concat(groups.Take(count).Select(group => group.Value))))
                return groups[count - 1].Index + groups[count - 1].Length - match.Index;
        }

        return 0;
    }

    /// <summary>
    /// Splits the first <paramref name="length"/> characters of <paramref name="match"/> wherever a mark that
    /// can separate JSON values comes between two groups. Replacing those marks can make the JSON invalid.
    /// Without any, there is one part.
    /// </summary>
    internal static List<(int Start, int End)> SplitAtJsonMarks(string text, Match match, int length)
    {
        var matchEnd = match.Index + length;
        var groups = match.Groups[Name].Captures;
        if (groups.Count < 2)
            return [(match.Index, matchEnd)];

        var parts = new List<(int Start, int End)>();
        foreach (Capture group in groups)
        {
            if (group.Index >= matchEnd)
                break;

            var end = group.Index + group.Length;
            if (parts.Count > 0 && !text.AsSpan(parts[^1].End, group.Index - parts[^1].End).ContainsAny(JsonMarks))
                parts[^1] = (parts[^1].Start, end);
            else
                parts.Add((group.Index, end));
        }

        return parts.Count > 1 ? parts : [(match.Index, matchEnd)];
    }
}
