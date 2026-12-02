using System.Diagnostics.CodeAnalysis;
using Domain.AI.Caching;
using Microsoft.Extensions.AI;

namespace Infrastructure.AI.Clients;

/// <summary>
/// Removes <see cref="PromptCacheConventions.CacheBoundaryMarker"/> from the instructions and system messages,
/// for connections that do not use it, so it is never sent to a model.
/// </summary>
/// <remarks>
/// <para>
/// Always removes it, whatever <c>EnablePromptCaching</c> is now, because an agent keeps the instructions it was
/// built with after the setting changes.
/// </para>
/// <para>
/// The caller's messages and options are never changed, because agents reuse them. Only what contains the marker
/// is copied. A copied message or text leaves out its <c>RawRepresentation</c>, because some providers send that
/// instead of the text, and it would still contain the marker.
/// </para>
/// </remarks>
/// <param name="inner">The client that sends the request.</param>
internal sealed class CacheMarkerRemovingChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    /// <inheritdoc />
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        base.GetResponseAsync(RemoveFromMessages(messages), RemoveFromOptions(options), cancellationToken);

    /// <inheritdoc />
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        base.GetStreamingResponseAsync(RemoveFromMessages(messages), RemoveFromOptions(options), cancellationToken);

    /// <summary>
    /// Removes every marker from <paramref name="text"/>, including one made by removing a marker inside it.
    /// </summary>
    /// <param name="text">The text to remove it from, which can be null.</param>
    /// <returns>The text without any marker, or null if <paramref name="text"/> is null.</returns>
    [return: NotNullIfNotNull(nameof(text))]
    internal static string? RemoveMarker(string? text)
    {
        if (!HasMarker(text))
            return text;

        const string marker = PromptCacheConventions.CacheBoundaryMarker;
        var kept = new char[text.Length];
        var length = 0;
        foreach (var character in text)
        {
            kept[length++] = character;

            // Going back over a complete marker lets the text on either side of it make another one.
            if (kept.AsSpan(0, length).EndsWith(marker))
                length -= marker.Length;
        }

        return new string(kept, 0, length);
    }

    private static ChatOptions? RemoveFromOptions(ChatOptions? options)
    {
        if (!HasMarker(options?.Instructions))
            return options;

        var copy = options!.Clone();
        copy.Instructions = RemoveMarker(copy.Instructions);
        return copy;
    }

    private static IEnumerable<ChatMessage> RemoveFromMessages(IEnumerable<ChatMessage> messages)
    {
        // Some sequences can be read only once, so one that is not already a list is read into one.
        var all = messages as IReadOnlyList<ChatMessage> ?? [.. messages];

        return all.Any(HasMarker) ? all.Select(m => HasMarker(m) ? CopyWithoutMarker(m) : m).ToList() : all;
    }

    private static ChatMessage CopyWithoutMarker(ChatMessage message)
    {
        // Clone shares the original's contents and properties, so both are replaced, not edited.
        var copy = message.Clone();
        copy.Contents = [.. message.Contents.Select(c => HasMarker(c) ? CopyWithoutMarker((TextContent)c) : c)];
        copy.AdditionalProperties = message.AdditionalProperties?.Clone();
        copy.RawRepresentation = null;
        return copy;
    }

    private static TextContent CopyWithoutMarker(TextContent content) => new(RemoveMarker(content.Text))
    {
        AdditionalProperties = content.AdditionalProperties?.Clone(),
        Annotations = content.Annotations?.ToList()
    };

    private static bool HasMarker(ChatMessage message) =>
        message.Role == ChatRole.System && message.Contents.Any(HasMarker);

    private static bool HasMarker(AIContent content) => content is TextContent text && HasMarker(text.Text);

    private static bool HasMarker([NotNullWhen(true)] string? text) =>
        text?.Contains(PromptCacheConventions.CacheBoundaryMarker, StringComparison.Ordinal) == true;
}
