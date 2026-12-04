using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Application.AI.Common.Helpers;
using Application.AI.Common.Services.Tools;

namespace Application.AI.Common.Evaluation.Models;

/// <summary>One tool call in a <see cref="ToolCallEvidence"/>. Its arguments and result are <b>not redacted</b>.</summary>
/// <remarks>
/// A class rather than a record, because a record's generated <c>ToString</c> would print the content. JSON
/// serialization skips the content too. The warning on <see cref="ToolCallEvidence"/> applies here as well.
/// </remarks>
public sealed class EvidencedToolCall
{
    internal EvidencedToolCall(ToolExchange exchange)
    {
        ToolName = exchange.ToolName;
        Arguments = exchange.ArgsJson is { Length: <= ToolCallEvidence.MaxPayloadChars } ? exchange.ArgsJson : null;
        OperationOfDroppedArguments = Arguments is null ? ReadOperation(exchange.ArgsJson) : null;
        ResultWasCut = exchange.ResultText is { Length: > ToolCallEvidence.MaxPayloadChars };
        Result = ResultWasCut ? exchange.ResultText![..ToolCallEvidence.MaxPayloadChars] : exchange.ResultText;
    }

    /// <summary>The tool's name, already limited to safe identifier characters.</summary>
    public string ToolName { get; }

    /// <summary>
    /// The arguments as JSON. Null when there were none, they could not be read, or they were over the limit. They are
    /// never cut short, because the missing part could be the part that matters.
    /// </summary>
    [JsonIgnore]
    public string? Arguments { get; }

    /// <summary>
    /// The result, or null when the call returned none. A string is kept as it is and anything else is kept as JSON. Text
    /// that a tool returned as JSON is therefore still quoted and escaped. See <see cref="ResultWasCut"/>.
    /// </summary>
    [JsonIgnore]
    public string? Result { get; }

    /// <summary>Whether <see cref="Result"/> holds only the start of a longer result.</summary>
    public bool ResultWasCut { get; }

    /// <summary>
    /// When <see cref="Arguments"/> was dropped for being over the limit: the text of their top-level
    /// <c>operation</c> property, so that the kind of call is still known. Null when the arguments were kept, could not
    /// be read, or name no operation as short text. It is whatever the model wrote, so it must not be reported as it is.
    /// </summary>
    [JsonIgnore]
    public string? OperationOfDroppedArguments { get; }

    // Longer than any real operation name, and short enough that keeping it costs nothing.
    private const int MaxOperationChars = 256;

    // Reads past the rest without keeping it. As in a JSON object, the last property of the same name wins.
    private static string? ReadOperation(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;

        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json));
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return null;

            string? operation = null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isOperation = reader.ValueTextEquals(AIToolConverter.OperationArgumentName);
                reader.Read();
                if (isOperation)
                    operation = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;

                // Past the whole value, so a name inside an object or list is never read as a top-level one.
                reader.Skip();
            }

            return operation is { Length: <= MaxOperationChars } ? operation : null;
        }
        catch (Exception)
        {
            // Text that cannot be read names no operation; the call stays unreadable.
            return null;
        }
    }
}
