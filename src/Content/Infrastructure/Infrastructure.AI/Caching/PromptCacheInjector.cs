using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.AI.Caching;
using Infrastructure.AI.Clients;

namespace Infrastructure.AI.Caching;

/// <summary>
/// Pure transform that stamps an Anthropic prompt-cache breakpoint
/// (<c>cache_control: {"type": "ephemeral"}</c>) onto the system message of an
/// OpenAI-format chat-completions request body.
/// </summary>
/// <remarks>
/// <para>
/// Anthropic prompt caching is opt-in: a request must mark which prefix to cache. When the harness
/// talks to Claude through an OpenAI-compatible gateway (e.g. OpenRouter), the breakpoint is a
/// <c>cache_control</c> field on a content block inside the <c>messages</c> array. This transform
/// places a single breakpoint on the <em>last</em> system message — the large, stable prefix
/// (system prompt, and any tool preamble folded into the system block) that repeats every turn.
/// Everything up to and including that block becomes cache-eligible.
/// </para>
/// <para>
/// The transform is defensive by construction: any body it does not recognise (malformed JSON, no
/// <c>messages</c> array, no system message, an unexpected content shape) is returned byte-for-byte
/// unchanged, so it can sit on the live request path without risk of corrupting a request. Run it
/// once per request: a second run cannot see the marker the first one removed, so it would also mark
/// the last system text.
/// </para>
/// <para>
/// Caching only takes effect when the cached prefix exceeds the provider's minimum size (~1024
/// tokens for Sonnet/Opus) and the prefix is byte-identical across turns; below that, the provider
/// silently ignores the breakpoint, so stamping it unconditionally is safe.
/// </para>
/// <para>
/// <strong>Marker-based override.</strong> The "mark whatever is last" rule above is correct only
/// when nothing after the stable prefix is expected to change. Once a caller attaches a genuinely
/// per-turn block after it (see <c>CallerTurnContextProvider</c>), marking "last" would mark the
/// <em>changing</em> content, and the provider would never observe a byte-identical prefix — silent,
/// permanent cache misses. A caller that needs the boundary placed deliberately terminates its
/// stable content with <see cref="CacheBoundaryMarker"/>. This transform splits the first system
/// message whose plain text contains the marker, at its first marker, and marks only the piece
/// before it, ignoring the "last message" scan entirely. If that piece is blank, nothing is marked.
/// </para>
/// <para>
/// Every marker is then removed from every system message, including list content, so none reaches
/// the model. User, assistant and tool messages are never changed.
/// </para>
/// </remarks>
public static class PromptCacheInjector
{
    private const string MessagesProperty = "messages";
    private const string RoleProperty = "role";
    private const string ContentProperty = "content";
    private const string TextProperty = "text";
    private const string CacheControlProperty = "cache_control";
    private const string SystemRole = "system";

    /// <summary>
    /// The boundary sentinel — see <see cref="PromptCacheConventions.CacheBoundaryMarker"/> for the
    /// full contract. Defined in Domain so both this transform and the instruction-building code in
    /// Application.AI.Common (which cannot depend on this Infrastructure project) agree on the exact
    /// string.
    /// </summary>
    public const string CacheBoundaryMarker = PromptCacheConventions.CacheBoundaryMarker;

    /// <summary>
    /// Returns <paramref name="requestJson"/> with a <c>cache_control: ephemeral</c> breakpoint
    /// placed per the rules above, or the original string unchanged when no safe injection applies.
    /// </summary>
    /// <param name="requestJson">The serialized OpenAI chat-completions request body.</param>
    /// <returns>The rewritten body, or <paramref name="requestJson"/> unchanged.</returns>
    public static string InjectSystemCacheControl(string requestJson)
    {
        if (string.IsNullOrWhiteSpace(requestJson))
            return requestJson;

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(requestJson);
        }
        catch (JsonException)
        {
            return requestJson;
        }

        if (root is not JsonObject body || body[MessagesProperty] is not JsonArray messages)
            return requestJson;

        var changed = FindMarkedSystemMessage(messages) is { } markedMessage
            ? TrySplitAtMarker(markedMessage)
            : FindLastSystemMessage(messages) is { } systemMessage && TryMark(systemMessage);

        foreach (var message in messages.Where(IsSystemMessage))
            changed |= RemoveMarkers((JsonObject)message!);

        return changed ? body.ToJsonString() : requestJson;
    }

    private static bool IsSystemMessage(JsonNode? node) =>
        node is JsonObject message && message[RoleProperty]?.GetValue<string>() == SystemRole;

    /// <summary>Removes every marker from the message's text. Returns whether there were any.</summary>
    private static bool RemoveMarkers(JsonObject message)
    {
        if (message[ContentProperty] is not JsonArray parts)
            return RemoveMarkers(message, ContentProperty);

        var changed = false;
        foreach (var part in parts.OfType<JsonObject>())
            changed |= RemoveMarkers(part, TextProperty);
        return changed;
    }

    private static bool RemoveMarkers(JsonObject owner, string property)
    {
        if (owner[property] is not JsonValue value
            || !value.TryGetValue<string>(out var text)
            || !text.Contains(CacheBoundaryMarker, StringComparison.Ordinal))
            return false;

        owner[property] = CacheMarkerRemovingChatClient.RemoveMarker(text);
        return true;
    }

    /// <summary>
    /// Finds the system message whose plain-string content contains <see cref="CacheBoundaryMarker"/>,
    /// or <see langword="null"/> when no system message carries one — including when a system
    /// message's content is already an array (the marker is only ever appended to the plain-string
    /// static instruction, never to array-shaped content), which uses the "last message" rule.
    /// </summary>
    private static JsonObject? FindMarkedSystemMessage(JsonArray messages)
    {
        foreach (var node in messages)
        {
            if (IsSystemMessage(node)
                && node is JsonObject message
                && message[ContentProperty] is JsonValue value
                && value.TryGetValue<string>(out var text)
                && text.Contains(CacheBoundaryMarker, StringComparison.Ordinal))
            {
                return message;
            }
        }

        return null;
    }

    /// <summary>
    /// Splits a marked system message's string content at <see cref="CacheBoundaryMarker"/> into two
    /// text blocks — the stable prefix (marked cacheable) and whatever a caller appended after it
    /// (left unmarked, so it is sent fresh every turn without ever being the cached content). A blank
    /// part is left out. Returns <see langword="false"/> without splitting when the stable prefix is
    /// blank, or if the content shape changed between detection and this call (defensive; cannot
    /// happen via the single call site above).
    /// </summary>
    private static bool TrySplitAtMarker(JsonObject markedMessage)
    {
        if (markedMessage[ContentProperty] is not JsonValue value || !value.TryGetValue<string>(out var text))
            return false;

        var markerIndex = text.IndexOf(CacheBoundaryMarker, StringComparison.Ordinal);
        if (markerIndex < 0)
            return false;

        var stable = text[..markerIndex];
        if (string.IsNullOrWhiteSpace(stable))
            return false;

        var rest = CacheMarkerRemovingChatClient.RemoveMarker(text[markerIndex..]);

        var blocks = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "text",
                [TextProperty] = stable,
                [CacheControlProperty] = Ephemeral(),
            },
        };

        if (!string.IsNullOrWhiteSpace(rest))
        {
            blocks.Add(new JsonObject
            {
                ["type"] = "text",
                [TextProperty] = rest,
            });
        }

        markedMessage[ContentProperty] = blocks;
        return true;
    }

    private static JsonObject? FindLastSystemMessage(JsonArray messages)
    {
        JsonObject? found = null;
        foreach (var node in messages)
        {
            if (IsSystemMessage(node))
                found = (JsonObject)node!;
        }

        return found;
    }

    /// <summary>Marks the system message in place. Returns false when the content shape is unsupported.</summary>
    private static bool TryMark(JsonObject systemMessage)
    {
        var content = systemMessage[ContentProperty];

        // Plain string content → convert to a single cached text block.
        if (content is JsonValue value && value.TryGetValue<string>(out var text))
        {
            systemMessage[ContentProperty] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    [TextProperty] = text,
                    [CacheControlProperty] = Ephemeral()
                }
            };
            return true;
        }

        // Array content → mark the last block (idempotent).
        if (content is JsonArray parts && parts.Count > 0 && parts[^1] is JsonObject lastBlock)
        {
            if (lastBlock[CacheControlProperty] is null)
                lastBlock[CacheControlProperty] = Ephemeral();
            return true;
        }

        return false;
    }

    private static JsonObject Ephemeral() => new() { ["type"] = "ephemeral" };
}
