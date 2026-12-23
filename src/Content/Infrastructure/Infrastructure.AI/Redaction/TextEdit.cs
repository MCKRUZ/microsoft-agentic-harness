namespace Infrastructure.AI.Redaction;

/// <summary>One change to a text: the characters to remove, and what goes in their place.</summary>
/// <param name="Start">Where the removed characters start.</param>
/// <param name="Length">How many characters are removed.</param>
/// <param name="Replacement">What goes in their place.</param>
internal readonly record struct TextEdit(int Start, int Length, string Replacement)
{
    /// <summary>The position just after the removed characters.</summary>
    internal int End => Start + Length;

    /// <summary>
    /// Combines two sets of changes to the same text. Changes that overlap become one that removes
    /// everything either removed, with the replacement from the longer one.
    /// </summary>
    internal static IReadOnlyList<TextEdit> Merge(IEnumerable<TextEdit> first, IEnumerable<TextEdit> second)
    {
        var merged = new List<TextEdit>();
        foreach (var edit in first.Concat(second).OrderBy(edit => edit.Start))
        {
            if (merged.Count == 0 || edit.Start >= merged[^1].End)
            {
                merged.Add(edit);
                continue;
            }

            var last = merged[^1];
            merged[^1] = new TextEdit(
                last.Start,
                Math.Max(last.End, edit.End) - last.Start,
                edit.Length > last.Length ? edit.Replacement : last.Replacement);
        }

        return merged;
    }
}
