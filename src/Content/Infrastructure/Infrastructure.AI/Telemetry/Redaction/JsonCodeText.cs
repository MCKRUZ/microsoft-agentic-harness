using System.Globalization;
using System.Text;

namespace Infrastructure.AI.Telemetry.Redaction;

/// <summary>
/// Text that may be JSON, with each JSON escape read as the character it stands for. The number rules
/// search <see cref="Text"/>, and <see cref="SourcePosition"/> says where to make the change in
/// <see cref="Source"/>.
/// </summary>
/// <remarks>
/// <para>
/// As written, the digits of an escape can look like part of a number. Removing any of them breaks the JSON.
/// Read as one character, an escape can only be kept or removed whole.
/// </para>
/// <para>
/// JSON stored as a string inside other JSON doubles every backslash, so an escape starts with 1, 2, 4, 8 or a higher
/// power of two of them. Any backslashes before those are real ones. The escape has the largest power of two that divides the count:
/// 1 of 3, or 2 of 6. The whole text does not have to be valid JSON, because a record can be cut off or sit inside other
/// text.
/// </para>
/// </remarks>
internal sealed class JsonCodeText
{
    /// <summary>Where each character of <see cref="Text"/> starts, then where the last one ends. Null when nothing was escaped.</summary>
    private readonly int[]? _starts;

    private JsonCodeText(string source, string text, int[]? starts)
    {
        Source = source;
        Text = text;
        _starts = starts;
    }

    /// <summary>The text as it was written.</summary>
    internal string Source { get; }

    /// <summary>The text to search.</summary>
    internal string Text { get; }

    /// <summary>Leaves every character as it was written.</summary>
    internal static JsonCodeText AsWritten(string source) => new(source, source, null);

    /// <summary>Reads each escape as the character it stands for.</summary>
    internal static JsonCodeText Read(string source)
    {
        if (!source.Contains('\\'))
            return AsWritten(source);

        var text = new StringBuilder(source.Length);
        var starts = new List<int>(source.Length + 1);
        for (var position = 0; position < source.Length;)
        {
            var backslashes = CountBackslashes(source, position);
            var (character, length) = ReadEscape(source.AsSpan(position + backslashes));
            var ofEscape = length > 0 ? backslashes & -backslashes : 0;

            // The real backslashes before the escape. Without an escape, all of them, or the next character.
            var end = position + (ofEscape > 0 ? backslashes - ofEscape : Math.Max(backslashes, 1));
            for (; position < end; position++)
            {
                starts.Add(position);
                text.Append(source[position]);
            }

            if (ofEscape > 0)
            {
                starts.Add(position);
                text.Append(character);
                position += ofEscape + length;
            }
        }

        starts.Add(source.Length);
        return new JsonCodeText(source, text.ToString(), [.. starts]);
    }

    /// <summary>Where the character at <paramref name="index"/> in <see cref="Text"/> starts in <see cref="Source"/>.</summary>
    internal int SourcePosition(int index) => _starts is null ? index : _starts[index];

    private static int CountBackslashes(string source, int start)
    {
        var length = source.AsSpan(start).IndexOfAnyExcept('\\');
        return length < 0 ? source.Length - start : length;
    }

    /// <summary>Reads what comes after the backslashes. The length is 0 when it does not finish an escape.</summary>
    private static (char Character, int Length) ReadEscape(ReadOnlySpan<char> rest) =>
        rest is [] ? default : rest[0] switch
        {
            '"' or '/' => (rest[0], 1),
            'b' => ('\b', 1),
            'f' => ('\f', 1),
            'n' => ('\n', 1),
            'r' => ('\r', 1),
            't' => ('\t', 1),
            'u' when rest.Length >= 5 && ushort.TryParse(
                rest[1..5], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code) => ((char)code, 5),
            _ => default,
        };
}
