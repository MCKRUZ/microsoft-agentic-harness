using System.Text;
using System.Text.RegularExpressions;

namespace Infrastructure.AI.Redaction;

/// <summary>
/// A text that several rules change one after another, and that remembers where each character it kept
/// came from. <see cref="ToEdits"/> turns the result into changes to the original text, so they can be
/// made somewhere that text is written differently, such as inside a JSON string.
/// </summary>
/// <remarks>Immutable. A call that changes nothing returns the same instance and the same string.</remarks>
internal sealed class TracedText
{
    private const int Inserted = -1;

    private readonly int[]? _origins;
    private readonly int _originalLength;

    /// <summary>Starts with <paramref name="text"/> unchanged.</summary>
    internal TracedText(string text) : this(text, null, text.Length)
    {
    }

    private TracedText(string text, int[]? origins, int originalLength)
    {
        Text = text;
        _origins = origins;
        _originalLength = originalLength;
    }

    /// <summary>The text after every change so far.</summary>
    internal string Text { get; }

    /// <summary>Replaces every match, with the same substitutions (<c>$1</c>) as <see cref="Regex.Replace(string, string)"/>.</summary>
    /// <exception cref="RegexMatchTimeoutException">The pattern timed out.</exception>
    internal TracedText Replace(Regex pattern, string replacement) => Apply(FindMatches(Text, pattern, replacement));

    /// <summary>Finds the changes <see cref="Replace"/> would make to <paramref name="text"/>.</summary>
    /// <exception cref="RegexMatchTimeoutException">The pattern timed out.</exception>
    internal static IReadOnlyList<TextEdit> FindMatches(string text, Regex pattern, string replacement)
    {
        var edits = new List<TextEdit>();
        for (var match = pattern.Match(text); match.Success; match = match.NextMatch())
        {
            // A rule that starts by repeating its own label ($1) keeps that label as it was written.
            var result = match.Result(replacement);
            var kept = match.ValueSpan.CommonPrefixLength(result);
            if (kept < match.Length || kept < result.Length)
                edits.Add(new TextEdit(match.Index + kept, match.Length - kept, result[kept..]));
        }

        return edits;
    }

    /// <summary>Makes <paramref name="edits"/>, which must be in order and must not overlap.</summary>
    internal TracedText Apply(IReadOnlyList<TextEdit> edits)
    {
        if (edits.Count == 0)
            return this;

        var text = new StringBuilder(Text.Length);
        var origins = new List<int>(Text.Length);
        var position = 0;
        foreach (var edit in edits)
        {
            Keep(edit.Start);
            text.Append(edit.Replacement);
            origins.AddRange(Enumerable.Repeat(Inserted, edit.Replacement.Length));
            position = edit.End;
        }

        Keep(Text.Length);
        return new TracedText(text.ToString(), [.. origins], _originalLength);

        void Keep(int end)
        {
            text.Append(Text, position, end - position);
            for (var i = position; i < end; i++)
                origins.Add(_origins is null ? i : _origins[i]);
        }
    }

    /// <summary>Every change so far, as changes to the original text, in order.</summary>
    internal IReadOnlyList<TextEdit> ToEdits()
    {
        if (_origins is null)
            return [];

        var edits = new List<TextEdit>();
        var inserted = new StringBuilder();
        var next = 0;
        for (var i = 0; i < _origins.Length; i++)
        {
            if (_origins[i] == Inserted)
            {
                inserted.Append(Text[i]);
                continue;
            }

            AddEditUpTo(_origins[i]);
            next = _origins[i] + 1;
        }

        AddEditUpTo(_originalLength);
        return edits;

        void AddEditUpTo(int origin)
        {
            if (inserted.Length == 0 && origin == next)
                return;

            edits.Add(new TextEdit(next, origin - next, inserted.ToString()));
            inserted.Clear();
        }
    }
}
