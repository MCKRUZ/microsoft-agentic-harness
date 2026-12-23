using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Infrastructure.AI.Redaction;

/// <summary>
/// Redacts JSON one value at a time, including JSON stored in a string inside it, and changes nothing
/// else. Shared by the content filter and the secret redactor.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Rules read one value at a time, decoded, and never the JSON around it.</strong> On JSON text a
/// rule can take part of an escape or the end of a value, so the JSON no longer parses and a later
/// key-aware pass cannot find a secret in it. A letter or digit from an escape can also sit directly
/// before a value and stop that value's own rule from matching. A value with escapes can be read as it
/// was written too, but only as well as decoded, and an escape that is only partly matched is kept.
/// </para>
/// <para>
/// <strong>Everything that is kept stays as it was written.</strong> Parsing and writing the JSON again
/// would not do that. Escaping a character can hide an attack from a filter that runs later, and
/// unescaping one can turn harmless text into a live attack.
/// </para>
/// <para>
/// <see cref="Utf8JsonReader"/> decides whether a text is JSON. The scan below only finds where values
/// start and end, and runs only on text the reader has accepted. Neither calls itself for each level of
/// nesting, so there is no depth limit. With one, more nesting would turn off the check on names.
/// </para>
/// </remarks>
internal sealed class JsonTextEditor
{
    /// <summary>
    /// How many levels of JSON stored in a string are read as JSON. Each level roughly doubles its
    /// escaping, so real data rarely has more. Deeper levels are handled as text.
    /// </summary>
    private const int MaxNestedDocuments = 2;

    private const string Redacted = "[REDACTED]";

    private static readonly SearchValues<char> ValueEnd = SearchValues.Create(",]} \t\r\n");

    private readonly Func<string, IReadOnlyList<TextEdit>> _editText;
    private readonly Func<string, bool>? _isSecretName;
    private readonly Func<string, IReadOnlyList<TextEdit>>? _editWritten;
    private readonly Func<string, string>? _keepFromSecret;

    /// <param name="editText">
    /// Finds the changes to one decoded value or property name. With no <paramref name="isSecretName"/>,
    /// also applied to numbers. A changed number becomes a string.
    /// </param>
    /// <param name="isSecretName">When given, the whole value of a matching property is replaced.</param>
    /// <param name="editWritten">
    /// When given, also finds changes to a value or name that has escapes, with the escapes still in it. A
    /// decoded quote or line break can end a match before the end of a secret. Its escape does not. Leave
    /// out rules that look for plain digits, because an escape contains some.
    /// </param>
    /// <param name="keepFromSecret">
    /// When given, reads each value that <paramref name="isSecretName"/> replaces, as JSON, and returns the
    /// text to put after the marker. It must never return anything secret, or any text that JSON would escape.
    /// </param>
    internal JsonTextEditor(
        Func<string, IReadOnlyList<TextEdit>> editText,
        Func<string, bool>? isSecretName = null,
        Func<string, IReadOnlyList<TextEdit>>? editWritten = null,
        Func<string, string>? keepFromSecret = null)
    {
        _editText = editText;
        _isSecretName = isSecretName;
        _editWritten = editWritten;
        _keepFromSecret = keepFromSecret;
    }

    /// <summary>Returns the changes to <paramref name="text"/>, or null when it is not complete, valid JSON.</summary>
    internal IReadOnlyList<TextEdit>? Edit(string text) => IsJson(text) ? EditJson(text, nested: 0) : null;

    private List<TextEdit> EditJson(string json, int nested)
    {
        var edits = new List<TextEdit>();
        for (var position = 0; position < json.Length;)
        {
            if (json[position] == '"')
            {
                position = EditString(json, position, nested, edits);
            }
            else if (json[position] == '-' || char.IsAsciiDigit(json[position]))
            {
                var end = EndOfValue(json, position);
                EditNumber(json[position..end], position, edits);
                position = end;
            }
            else
            {
                position++;
            }
        }

        return edits;
    }

    /// <summary>Handles a string value or a property name. Returns where to continue.</summary>
    private int EditString(string json, int start, int nested, List<TextEdit> edits)
    {
        var end = EndOfValue(json, start);
        var content = EscapedText.Decode(json, start + 1, end - 1);

        var next = SkipWhitespace(json, end);
        var isName = next < json.Length && json[next] == ':';
        edits.AddRange(nested < MaxNestedDocuments && IsJson(content.Text)
            ? content.ToSource(EditJson(content.Text, nested + 1))
            : EditContent(content));

        return isName && _isSecretName?.Invoke(content.Text) == true
            ? ReplaceValue(json, SkipWhitespace(json, next + 1), edits)
            : end;
    }

    private IEnumerable<TextEdit> EditContent(EscapedText content)
    {
        var edits = content.ToSource(_editText(content.Text));
        return _editWritten is not null && content.HasEscapes
            ? TextEdit.Merge(edits, content.WrittenToSource(_editWritten(content.Written)))
            : edits;
    }

    private void EditNumber(string number, int start, List<TextEdit> edits)
    {
        if (_isSecretName is not null)
            return;

        var changes = _editText(number);
        if (changes.Count > 0)
            edits.Add(new TextEdit(start, number.Length, $"\"{new TracedText(number).Apply(changes).Text}\""));
    }

    private int ReplaceValue(string json, int start, List<TextEdit> edits)
    {
        var end = EndOfValue(json, start);
        var alreadyRedacted = json[start] == '"' && EscapedText.Decode(json, start + 1, end - 1).Text == Redacted;
        if (!alreadyRedacted)
            edits.Add(new TextEdit(start, end - start, $"\"{Redacted}{_keepFromSecret?.Invoke(json[start..end])}\""));

        return end;
    }

    /// <summary>Finds where the value that starts at <paramref name="start"/> ends. Only for valid JSON.</summary>
    private static int EndOfValue(string json, int start)
    {
        if (json[start] == '"')
            return EndOfString(json, start);

        if (json[start] is not ('{' or '['))
        {
            var length = json.AsSpan(start).IndexOfAny(ValueEnd);
            return length < 0 ? json.Length : start + length;
        }

        var depth = 0;
        for (var position = start; ; position++)
        {
            switch (json[position])
            {
                case '"':
                    position = EndOfString(json, position) - 1;
                    break;
                case '{' or '[':
                    depth++;
                    break;
                case '}' or ']' when --depth == 0:
                    return position + 1;
            }
        }
    }

    private static int EndOfString(string json, int start)
    {
        var position = start + 1;
        while (json[position] != '"')
            position += json[position] == '\\' ? 2 : 1;

        return position + 1;
    }

    private static int SkipWhitespace(string json, int position)
    {
        while (position < json.Length && json[position] is ' ' or '\t' or '\r' or '\n')
            position++;

        return position;
    }

    /// <summary>
    /// Whether <paramref name="text"/> is one complete object, array or string. The first and last
    /// characters are checked first, so a log line that starts with a bracket does not cost an exception.
    /// </summary>
    private static bool IsJson(string text)
    {
        var trimmed = text.AsSpan().Trim(" \t\r\n");
        if (trimmed.Length < 2 || (trimmed[0], trimmed[^1]) is not (('{', '}') or ('[', ']') or ('"', '"')))
            return false;

        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text), new JsonReaderOptions { MaxDepth = int.MaxValue });
        try
        {
            while (reader.Read())
            {
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
