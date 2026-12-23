using System.Globalization;
using System.Text;

namespace Infrastructure.AI.Redaction;

/// <summary>
/// Text decoded from JSON string escapes, with the position each decoded character was written at, so
/// a change to the decoded text can be made where it was written.
/// </summary>
internal sealed class EscapedText
{
    private readonly string _source;
    private readonly int _start;
    private readonly int _end;

    /// <summary>Where each decoded character starts, then where the last one ends. Null when nothing was escaped.</summary>
    private readonly int[]? _starts;

    private EscapedText(string source, int start, int end, string text, int[]? starts)
    {
        _source = source;
        _start = start;
        _end = end;
        Text = text;
        _starts = starts;
    }

    /// <summary>The decoded text.</summary>
    internal string Text { get; }

    /// <summary>Whether anything was decoded, so <see cref="Text"/> differs from what was written.</summary>
    internal bool HasEscapes => _starts is not null;

    /// <summary>The text as it was written, escapes included.</summary>
    internal string Written => _source[_start.._end];

    /// <summary>
    /// Decodes part of <paramref name="source"/>. A backslash that does not start a JSON escape is
    /// kept, so this can also read text that is not JSON.
    /// </summary>
    internal static EscapedText Decode(string source, int start, int end)
    {
        if (!source.AsSpan(start, end - start).Contains('\\'))
            return new EscapedText(source, start, end, source[start..end], null);

        var text = new StringBuilder(end - start);
        var starts = new List<int>(end - start + 1);
        for (var position = start; position < end;)
        {
            starts.Add(position);
            var (character, length) = ReadCharacter(source.AsSpan(position, end - position));
            text.Append(character);
            position += length;
        }

        if (text.Length == end - start)
            return new EscapedText(source, start, end, source[start..end], null);

        starts.Add(end);
        return new EscapedText(source, start, end, text.ToString(), [.. starts]);
    }

    /// <summary>
    /// Turns changes to <see cref="Text"/> into changes to the source, escaping what they insert. If
    /// the source is itself inside a string, the caller escapes the result again for that level.
    /// </summary>
    internal IEnumerable<TextEdit> ToSource(IReadOnlyList<TextEdit> edits)
    {
        foreach (var edit in edits)
        {
            var start = SourcePosition(edit.Start);
            yield return new TextEdit(start, SourcePosition(edit.End) - start, Escape(edit.Replacement));
        }
    }

    /// <summary>
    /// Turns changes to <see cref="Written"/> into changes to the source that never split an escape. An
    /// escape that a change covers only part of is kept.
    /// </summary>
    internal IEnumerable<TextEdit> WrittenToSource(IReadOnlyList<TextEdit> edits)
    {
        foreach (var edit in edits)
        {
            var start = NextCharacter(_start + edit.Start);
            var end = PreviousCharacter(_start + edit.End);
            if (start < end)
                yield return new TextEdit(start, end - start, Escape(edit.Replacement));
        }
    }

    private int NextCharacter(int position)
    {
        var index = _starts is null ? 0 : Array.BinarySearch(_starts, position);
        return index >= 0 ? position : _starts![~index];
    }

    private int PreviousCharacter(int position)
    {
        var index = _starts is null ? 0 : Array.BinarySearch(_starts, position);
        return index >= 0 ? position : _starts![~index - 1];
    }

    private int SourcePosition(int index) => _starts is null ? _start + index : _starts[index];

    private static (char Character, int Length) ReadCharacter(ReadOnlySpan<char> source)
    {
        if (source[0] != '\\' || source.Length < 2)
            return (source[0], 1);

        return source[1] switch
        {
            '"' or '\\' or '/' => (source[1], 2),
            'b' => ('\b', 2),
            'f' => ('\f', 2),
            'n' => ('\n', 2),
            'r' => ('\r', 2),
            't' => ('\t', 2),
            'u' when source.Length >= 6 && ushort.TryParse(
                source[2..6], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code) => ((char)code, 6),
            _ => (source[0], 1),
        };
    }

    /// <summary>
    /// Escapes only what JSON requires. The inserted text is a placeholder, and at most the quotes
    /// around it, so control characters cannot appear in it.
    /// </summary>
    private static string Escape(string inserted) =>
        inserted.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}
