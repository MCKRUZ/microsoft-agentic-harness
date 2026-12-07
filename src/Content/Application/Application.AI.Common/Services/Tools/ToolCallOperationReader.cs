using System.Text.Json;
using Domain.AI.Permissions;

namespace Application.AI.Common.Services.Tools;

/// <summary>
/// Reads the <see cref="ToolCallOperation"/> governance checks out of a tool call's arguments: the operation
/// it asks for and the parameters that operation receives. Every path that dispatches a tool builds its
/// admission request through here, so a permission rule or safety gate sees the same call on each.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Two argument shapes, one reading.</strong> A converted first-party tool takes
/// <c>operation</c> plus a <c>parametersJson</c> object (the shape <see cref="AIToolConverter"/>
/// publishes); an MCP tool and a plan step take one flat set of named arguments. Governance cannot always
/// tell which binding the receiving tool uses, so it reads every value either binding could act on: the
/// members of <c>parametersJson</c> and every other top-level argument except <c>operation</c> itself.
/// Reading more than the tool will use only ever makes a safety gate fire more often; reading less could
/// let a protected path through unchecked.
/// </para>
/// <para>
/// <strong>Ambiguity is unreadable, never resolved.</strong> Parameter names are compared without regard
/// to case, because the tools read them that way (<see cref="ToolParameters.FromJson"/> builds a
/// case-insensitive dictionary). When two arguments name the same parameter, picking either could check
/// one path while the tool reads the other, so the parameters are reported as unreadable (null) and the
/// resolver asks instead of allowing. The same holds for a <c>parametersJson</c> in a shape this class
/// cannot parse, and for an operation that is neither absent, null nor a string. It also holds for the
/// <c>operation</c> and <c>parametersJson</c> keys themselves: an argument dictionary that compares keys
/// with case (an MCP call's does) can carry <c>Operation</c> instead of, or beside, <c>operation</c>, and
/// governance cannot know which spelling the receiving tool honours.
/// </para>
/// </remarks>
public static class ToolCallOperationReader
{
    /// <summary>
    /// Reads the operation and parameters of a call whose operation travels inside its arguments under
    /// <see cref="AIToolConverter.OperationArgumentName"/>: the agent turn, an MCP call and a plan step.
    /// </summary>
    /// <param name="arguments">The call's arguments, exactly as they will be handed to the tool.</param>
    /// <returns>The call as governance reads it.</returns>
    public static ToolCallOperation Read(IReadOnlyDictionary<string, object?> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var parameters = ReadParameters(arguments);
        var spellings = CountSpellings(arguments, AIToolConverter.OperationArgumentName);
        if (!arguments.TryGetValue(AIToolConverter.OperationArgumentName, out var raw))
        {
            return spellings == 0
                ? ToolCallOperation.Of(null, parameters)
                : ToolCallOperation.WithUnreadableName(parameters);
        }

        if (spellings > 1)
            return ToolCallOperation.WithUnreadableName(parameters);

        return ToolParameters.NormalizeScalar(raw) switch
        {
            null or JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } =>
                ToolCallOperation.Of(null, parameters),
            string name => ToolCallOperation.Of(name, parameters),
            _ => ToolCallOperation.WithUnreadableName(parameters)
        };
    }

    /// <summary>
    /// Reads the parameters a call passes to its operation, merging a <c>parametersJson</c> object with the
    /// call's other top-level arguments.
    /// </summary>
    /// <param name="arguments">The call's arguments, or the parameters a caller supplied directly.</param>
    /// <returns>
    /// A case-insensitive dictionary of the parameters, or null when they could not be read unambiguously.
    /// </returns>
    public static IReadOnlyDictionary<string, object?>? ReadParameters(IReadOnlyDictionary<string, object?> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var merged = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var hasParametersJson = arguments.TryGetValue(AIToolConverter.ParametersJsonArgumentName, out var rawJson);
        var spellings = CountSpellings(arguments, AIToolConverter.ParametersJsonArgumentName);
        if (spellings > (hasParametersJson ? 1 : 0))
            return null;

        if (hasParametersJson)
        {
            if (!TryReadParametersJson(rawJson, out var parametersJson))
                return null;

            foreach (var (key, value) in ToolParameters.FromJson(parametersJson))
                merged[key] = value;
        }

        foreach (var (key, value) in arguments)
        {
            if (IsWireArgument(key))
                continue;

            if (!merged.TryAdd(key, ToolParameters.NormalizeScalar(value)))
                return null;
        }

        return merged;
    }

    /// <summary>
    /// Reads a raw <c>parametersJson</c> argument, and reports whether it could be read at all. A check on
    /// these parameters is only meaningful when governance and the tool see the same values, so each shape
    /// is accepted only where that is true.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    ///   <item><description>
    ///   <b>A <see cref="JsonElement"/> of any kind</b> is passed through. The standard Microsoft.Extensions.AI
    ///   pipeline always supplies one, and the tool's own binding hands that same element to
    ///   <see cref="ToolParameters.FromJson"/>: one parser on one value, including its double-encoded-string
    ///   handling.
    ///   </description></item>
    ///   <item><description>
    ///   <b>A CLR <see cref="string"/></b> is NOT passed through unexamined. The tool's binding JSON-parses it
    ///   before <see cref="ToolParameters.FromJson"/> sees it, so a string holding a JSON <em>string
    ///   literal</em> of an object is decoded twice there and not here (#823). A string is therefore trusted
    ///   only when it parses to a top-level JSON object, the one shape both sides read identically. A blank
    ///   string is "no parameters", as <see cref="ToolParameters.FromJson"/> defines it.
    ///   </description></item>
    ///   <item><description>
    ///   <b>Any other shape</b> (a <c>JsonNode</c>, a dictionary, a POCO) is unreadable: the binding may
    ///   serialize it into values this method cannot see.
    ///   </description></item>
    /// </list>
    /// Treating an unreadable shape as empty would read "nothing to check" and pass the call, the
    /// null-versus-empty conflation this mechanism exists to prevent.
    /// </remarks>
    /// <param name="value">The raw argument value.</param>
    /// <param name="parametersJson">What was read, or null for absent, null or blank.</param>
    /// <returns>
    /// <see langword="true"/> when the value is null, blank, a <see cref="JsonElement"/> or a string holding
    /// a JSON object; <see langword="false"/> otherwise, which the caller must treat as unknown (#823).
    /// </returns>
    internal static bool TryReadParametersJson(object? value, out JsonElement? parametersJson)
    {
        parametersJson = null;
        switch (value)
        {
            case null:
                return true;
            case JsonElement element:
                parametersJson = element;
                return true;
            case string text when string.IsNullOrWhiteSpace(text):
                return true;
            case string text:
                parametersJson = TryParseObject(text);
                return parametersJson is not null;
            default:
                return false;
        }
    }

    private static int CountSpellings(IReadOnlyDictionary<string, object?> arguments, string name) =>
        arguments.Keys.Count(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase));

    private static bool IsWireArgument(string key) =>
        string.Equals(key, AIToolConverter.OperationArgumentName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, AIToolConverter.ParametersJsonArgumentName, StringComparison.OrdinalIgnoreCase);

    private static JsonElement? TryParseObject(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
