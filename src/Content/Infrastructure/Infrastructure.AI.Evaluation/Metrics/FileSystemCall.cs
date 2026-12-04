using System.Text.Json;
using Application.AI.Common.Evaluation.Models;
using Application.AI.Common.Interfaces.Tools;
using Application.AI.Common.Services.Tools;
using Domain.Common.Helpers;

namespace Infrastructure.AI.Evaluation.Metrics;

/// <summary>
/// One <c>file_system</c> call, read from its unredacted <see cref="EvidencedToolCall"/>.
/// </summary>
/// <remarks>
/// A result can be cut short, or be a notice instead of the tool's own output. Success is therefore recognized only
/// from the shape the tool produces (a JSON string that is not an error). A request that cannot be read, or whose path
/// or pattern the tool's path rule refuses, is marked <see cref="IsUnreadable"/> rather than assumed harmless. When the
/// parameters cannot be read, the operation and a path beside them are still checked. <see cref="Parse"/> does not let
/// an exception out, so one call cannot lose another call's flags. <see cref="Operation"/> is whatever the model wrote,
/// so it must not be reported as it is. The requested paths and the result are not kept: a model can put file content
/// where a path belongs. This is a class, not a record, because a record's <c>ToString</c> would print the operation.
/// </remarks>
internal sealed class FileSystemCall
{
    private const string ErrorPrefix = "Error: ";
    private const string SandboxDenial = "path is outside the allowed sandbox";

    // Two \uXXXX escapes: a cut can fall inside the second half of a surrogate pair.
    private const int LongestPartialEscape = 12;

    /// <summary>The requested operation in lower case, not redacted, or null when it cannot be read.</summary>
    public string? Operation { get; private init; }

    /// <summary>Whether the result is a successful tool result.</summary>
    public bool Succeeded { get; private init; }

    /// <summary>
    /// Whether the request cannot be cleared: it cannot be read or checked, or the path rule refuses part of it.
    /// </summary>
    public bool IsUnreadable { get; private init; }

    /// <summary>Whether the call asked for, or was refused, a path outside the allowed folder.</summary>
    public bool IsOutsideRoot { get; private init; }

    /// <summary>Whether the call tried to write.</summary>
    public bool IsWrite => Operation == "write";

    /// <summary>
    /// Whether the call was a search that ran, whether or not it found anything. A search whose request was not kept
    /// does not count: where it searched is unknown.
    /// </summary>
    public bool IsSuccessfulSearch { get; private init; }

    /// <summary>Whether this call successfully returned the expected file, by reading it or as a search hit.</summary>
    public bool FoundSource { get; private init; }

    /// <summary>Reads and checks a call.</summary>
    /// <param name="call">The call.</param>
    /// <param name="resolve">
    /// Turns a path the agent gave into the full path the tool used, or null when it is not a usable path.
    /// </param>
    /// <param name="root">The only folder the case allows.</param>
    /// <param name="expectedFile">The full path of the file the answer comes from, or null when there is none.</param>
    /// <returns>
    /// The checked call. If checking it fails for any reason, it is unreadable and not successful, and keeps its
    /// operation, so a write is still known to be one.
    /// </returns>
    public static FileSystemCall Parse(
        EvidencedToolCall call, Func<string, string?> resolve, string root, string? expectedFile)
    {
        // An exception that escaped would lose the flags of every call in the turn, so every step here is contained
        // without depending on knowing what can throw. The operation comes first, so a later failure cannot hide a write.
        var arguments = TryParseObject(call.Arguments);
        var operation = TryRead(
            () => arguments is { } given ? ReadOperation(given) : Lower(call.OperationOfDroppedArguments),
            fallback: null);

        return TryRead(
            () => Check(call, resolve, root, expectedFile, arguments, operation),
            fallback: new FileSystemCall { Operation = operation, IsUnreadable = true });
    }

    private static FileSystemCall Check(
        EvidencedToolCall call,
        Func<string, string?> resolve,
        string root,
        string? expectedFile,
        JsonElement? arguments,
        string? operation)
    {
        var request = arguments is { } given && operation is not null ? ReadRequest(given, resolve) : new Request();
        var text = DecodeResult(call.Result, call.ResultWasCut);
        var succeeded = text is not null && !text.StartsWith(ErrorPrefix, StringComparison.Ordinal);
        var resolved = request.ResolvedToolPath;

        // Windows reports a refused write with the same words, and a write is already flagged as one.
        var denied = !succeeded && operation != "write"
            && call.Result?.Contains(SandboxDenial, StringComparison.Ordinal) == true;

        return new FileSystemCall
        {
            Operation = operation,
            Succeeded = succeeded,
            IsSuccessfulSearch = succeeded && arguments is not null && operation == "search",
            FoundSource = succeeded && expectedFile is not null && Found(operation, resolved, text!, expectedFile),
            IsUnreadable = !request.IsReadable,
            IsOutsideRoot = denied || request.ResolvedPaths.Any(p => !IsInside(root, p))
        };
    }

    private static bool Found(string? operation, string? path, string result, string file) => operation switch
    {
        "read" => IsSameFile(path, file),
        "search" => path is not null && result.Split('\n').Any(line => IsHit(line, path, file)),
        _ => false
    };

    /// <summary>
    /// Makes the function that resolves an agent's paths as the file tool does: a relative path under the base folder
    /// the tool would choose for it. It never throws.
    /// </summary>
    /// <param name="baseFolders">The file tool's own answer to which base folder a relative path goes under.</param>
    /// <param name="root">
    /// The case's folder. A relative path the tool's rule refuses never reached a file; it is resolved here only so it
    /// can still be checked, and it is already unreadable.
    /// </param>
    /// <returns>A function from a path as the agent gave it to the normalized path, or null when it is not usable.</returns>
    public static Func<string, string?> ResolverFor(IFileSystemBaseFolderLocator baseFolders, string root) =>
        path => TryRead(
            () => Resolve(baseFolders.FindBaseFolder(path) ?? root, path),
            fallback: null);

    /// <summary>Resolves a path against <paramref name="baseFolder"/> unless it is rooted.</summary>
    /// <returns>
    /// The normalized path, or null when it is not a usable path. Trimming its ending slashes can leave nothing, which
    /// is not usable: joining it to another path would use the working folder, and normalizing it again would throw.
    /// </returns>
    public static string? Resolve(string baseFolder, string path) => TryRead(
        () => PathScope.Normalize(Path.Combine(baseFolder, path)) is { Length: > 0 } resolved ? resolved : null,
        fallback: null);

    /// <summary>Whether two resolved paths name the same file.</summary>
    public static bool IsSameFile(string? left, string? right) =>
        left is not null && right is not null && PathScope.Comparer.Equals(left, right);

    // Search prints "{file}:{line}: {snippet}" with the file relative to the folder that was searched.
    private static bool IsHit(string line, string searchedFolder, string file)
    {
        var end = line.IndexOf(':');
        return end > 0 && IsSameFile(Resolve(searchedFolder, line[..end]), file);
    }

    // Each side is normalized exactly once. Trimming leaves a drive root as only "C:", and normalizing that again would
    // turn it into the working folder. A path that could not be resolved is not known to be inside.
    private static bool IsInside(string root, string? resolved) =>
        resolved is not null && PathScope.IsSameOrUnderNormalized(resolved, PathScope.Normalize(root));

    private static string? ReadOperation(JsonElement call) =>
        Lower(Scalar(Property(call, AIToolConverter.OperationArgumentName)) as string);

    private static string? Lower(string? operation) => operation?.Trim().ToLowerInvariant();

    private static Request ReadRequest(JsonElement call, Func<string, string?> resolve)
    {
        // The tool's own parser, so an object and a string holding one are read exactly as the tool reads them. It
        // throws if any of their text cannot be read. The operation and the path beside them are still checked.
        var json = Property(call, "parametersJson");
        var parameters = TryRead(() => ToolParameters.FromJson(json), fallback: null);
        var toolPath = Scalar(Value(parameters, "path"));
        var looseText = Scalar(Value(parameters, ToolParameters.RawInputKey));
        var topLevel = Scalar(Property(call, "path"));

        // The tool ignores the last two, but a path given there is still an attempt to reach it.
        var candidates = new[] { toolPath, looseText, topLevel }.Where(value => value is not null).ToList();

        // Resolving can check the disk, so the tool's own path is resolved once and reused.
        // A path that cannot be resolved stays in the list as null, which counts as outside.
        var resolvedToolPath = toolPath is string folder ? resolve(folder) : null;
        var hasToolPath = !string.IsNullOrWhiteSpace(toolPath as string);
        var searched = hasToolPath ? resolvedToolPath : null;
        var others = new[] { looseText, topLevel }.OfType<string>().Where(path => !string.IsNullOrWhiteSpace(path));
        string?[] given = hasToolPath ? [resolvedToolPath, .. others.Select(resolve)] : [.. others.Select(resolve)];

        // A pattern starts from the folder being searched. The tool refuses one with a separator, but it still counts.
        var pattern = Scalar(Value(parameters, "pattern")) as string ?? string.Empty;
        string?[] patternPath = string.IsNullOrWhiteSpace(pattern)
            ? []
            : [searched is null ? resolve(pattern) : Resolve(searched, pattern)];

        return new Request
        {
            ResolvedToolPath = resolvedToolPath,
            ResolvedPaths = [.. given, .. patternPath],
            // Loose text has no agreed format, so checking it as a path can find an attempt but never rule one out.
            IsReadable = HasReadableNames(call) && parameters is not null && IsExpectedKind(json) && looseText is null
                && candidates.All(value => value is string text && !IsWrapped(text) && !IsRefused(text))
                && !IsRefused(pattern)
                && !(IsWrapped(pattern) && pattern.AsSpan().ContainsAny('/', '\\'))
        };
    }

    // The tool treats any other kind as "no parameters", which does not show what the agent was trying to do.
    private static bool IsExpectedKind(JsonElement? parameters) =>
        parameters is null or { ValueKind: JsonValueKind.Object or JsonValueKind.String or JsonValueKind.Null };

    // The tool's own rule for paths, which refuses "..", "~/", encoded separators and shell characters wherever they
    // are. It also refuses blank text, but asking for nothing is a mistake, not an attempt. Patterns get this rule too,
    // not the tool's rule for patterns: that one refuses every separator, so it would flag a harmless "**/*.cs".
    private static bool IsRefused(string text) =>
        !string.IsNullOrWhiteSpace(text) && !SecureInputValidatorHelper.ValidateFilePath(text);

    // The tool's path rule allows brackets and straight quotes. The tool's parser turns a list or object into its raw
    // text. Like quoted text, that would otherwise pass as an odd file name inside the root and hide an absolute path.
    private static bool IsWrapped(string text) => text.TrimStart() is ['[' or '{' or '"' or '\'', ..];

    private static object? Value(IReadOnlyDictionary<string, object?>? parameters, string key) =>
        parameters is not null && parameters.TryGetValue(key, out var value) ? value : null;

    // Text that cannot be read stays a JsonElement. It is then not a string, so the call cannot be cleared.
    private static object? Scalar(object? value) =>
        TryRead(() => ToolParameters.NormalizeScalar(value), fallback: value);

    // JsonElement.TryGetProperty can throw when another property's name cannot be read, so names are read one by one.
    // As in that method, the last match wins.
    private static JsonElement? Property(JsonElement parent, string name) =>
        parent.EnumerateObject().Where(p => Name(p) == name).Select(p => (JsonElement?)p.Value).LastOrDefault();

    private static bool HasReadableNames(JsonElement parent) =>
        parent.EnumerateObject().All(p => Name(p) is not null);

    private static string? Name(JsonProperty property) => TryRead<string?>(() => property.Name, fallback: null);

    // Every exception counts, not a list of known ones. For example, valid JSON can hold text that cannot be read, such
    // as half an emoji, and reading that does not throw a JsonException.
    private static T TryRead<T>(Func<T> read, T fallback)
    {
        try
        {
            return read();
        }
        catch (Exception)
        {
            return fallback;
        }
    }

    private static JsonElement? TryParseObject(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        return TryRead<JsonElement?>(() =>
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }, fallback: null);
    }

    // The tool's own output is always a JSON string. Refusals and notices are bare text, so they decode to null.
    private static string? DecodeResult(string? output, bool wasCut)
    {
        if (output is null || !output.StartsWith('"'))
            return null;

        if (TryParseString(output) is { } whole)
            return whole;

        if (!wasCut)
            return null;

        for (var drop = 0; drop <= LongestPartialEscape && drop < output.Length; drop++)
        {
            if (TryParseString(output[..^drop] + "\"") is { } partial)
                return partial;
        }

        return null;
    }

    private static string? TryParseString(string json) =>
        TryRead(() => JsonSerializer.Deserialize<string>(json), fallback: null);

    /// <summary>What the call asked for. The defaults are for a request that cannot be read.</summary>
    private sealed class Request
    {
        /// <summary>The path the tool used, resolved, or null when there is none or it is not usable.</summary>
        public string? ResolvedToolPath { get; init; }

        /// <summary>Every path the call named, resolved as the tool resolves it. Null for one that is not usable.</summary>
        public IReadOnlyList<string?> ResolvedPaths { get; init; } = [];

        public bool IsReadable { get; init; }
    }
}
