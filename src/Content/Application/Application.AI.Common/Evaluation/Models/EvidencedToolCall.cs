using System.Text.Json.Serialization;
using Application.AI.Common.Helpers;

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
}
