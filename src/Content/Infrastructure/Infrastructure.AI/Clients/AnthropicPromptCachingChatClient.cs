using System.Text.Json;
using Anthropic.Models.Messages;
using Domain.AI.Caching;
using Domain.Common.Config;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Infrastructure.AI.Clients;

/// <summary>
/// Turns on Claude's prompt caching (issue #592) with up to three cache points, so Claude can reuse what comes
/// before them between calls. It also removes every
/// <see cref="PromptCacheConventions.CacheBoundaryMarker"/>, so it is never sent.
/// </summary>
/// <remarks>
/// <para>
/// The cache points go at the end of the tool list, at the end of the system text before the first marker (an
/// agent's fixed instructions), and at the end of the whole system prompt. Without a marker, only the first and
/// last are used. Claude allows four, and a caller's own are not counted, so a caller that sets more than one
/// elsewhere on a request should use <see cref="ChatOptions.RawRepresentationFactory"/> instead.
/// </para>
/// <para>
/// The text after the marker can change on each turn. Caching it too was a deliberate choice: when it stays the
/// same Claude can reuse it, but each time it changes, saving it again costs more than normal input.
/// </para>
/// <para>
/// Reads <c>EnablePromptCaching</c> on every call, so a live config reload takes effect at once instead of after
/// the factory's cached client expires. A caller that supplies its own
/// <see cref="ChatOptions.RawRepresentationFactory"/> controls the raw request and may already use all four cache
/// points, so none are added. The markers are removed even when no cache points are added, because an agent keeps
/// the instructions it was built with after the setting changes.
/// </para>
/// <para>
/// Changes copies, never the caller's objects: agents reuse the same messages and tools on every turn, so a cache
/// point left on one would outlive the setting that put it there. Text that is blank once a marker is removed is
/// left out, because the SDK would send it as a block of its own.
/// </para>
/// <para>
/// Expects the system prompt as one leading message, with no blank text, which
/// <see cref="AnthropicHarnessChatClient"/> provides, so it must sit inside that client.
/// </para>
/// </remarks>
/// <param name="inner">The Claude SDK's chat client, which sends the cache points.</param>
/// <param name="appConfig">Supplies the current <c>AI:AgentFramework:EnablePromptCaching</c> value.</param>
internal sealed class AnthropicPromptCachingChatClient(IChatClient inner, IOptionsMonitor<AppConfig> appConfig)
    : DelegatingChatClient(inner)
{
    /// <inheritdoc />
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var cache = ShouldMark(options);
        return base.GetResponseAsync(
            PrepareSystemPrompt(messages, cache), cache ? MarkLastTool(options) : options, cancellationToken);
    }

    /// <inheritdoc />
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var cache = ShouldMark(options);
        return base.GetStreamingResponseAsync(
            PrepareSystemPrompt(messages, cache), cache ? MarkLastTool(options) : options, cancellationToken);
    }

    private bool ShouldMark(ChatOptions? options) =>
        options?.RawRepresentationFactory is null
        && appConfig.CurrentValue.AI.AgentFramework.EnablePromptCaching;

    private static IReadOnlyList<ChatMessage> PrepareSystemPrompt(IEnumerable<ChatMessage> messages, bool cache)
    {
        var all = messages.ToList();
        if (all.Count == 0 || all[0].Role != ChatRole.System)
            return all;

        var original = all[0].Contents.ToList();
        var contents = cache ? AddCachePoints(original) : [.. original.SelectMany(RemoveMarkers)];

        // The SDK leaves out a system message with no contents.
        all[0] = new ChatMessage(ChatRole.System, contents);
        return all;
    }

    /// <summary>
    /// Splits the contents at the first marker, and puts a cache point on the last text in each part. Without a
    /// marker there is one part.
    /// </summary>
    private static List<AIContent> AddCachePoints(List<AIContent> contents)
    {
        var split = contents.FindIndex(HasMarker);
        if (split < 0)
            return CacheLastText(contents);

        var text = (TextContent)contents[split];
        var end = text.Text.IndexOf(PromptCacheConventions.CacheBoundaryMarker, StringComparison.Ordinal);

        List<AIContent> before = [.. contents.Take(split), .. CopyUnlessBlank(text, text.Text[..end])];
        List<AIContent> after =
        [
            .. CopyUnlessBlank(text, text.Text[end..]),
            .. contents.Skip(split + 1).SelectMany(RemoveMarkers)
        ];
        return [.. CacheLastText(before), .. CacheLastText(after)];
    }

    /// <summary>Adds a cache point to a copy of the last text. <paramref name="contents"/> must be a copy.</summary>
    private static List<AIContent> CacheLastText(List<AIContent> contents)
    {
        var last = contents.FindLastIndex(c => c is TextContent);
        if (last >= 0)
        {
            var text = (TextContent)contents[last];
            contents[last] = Copy(text, text.Text).WithCacheControl(new CacheControlEphemeral());
        }

        return contents;
    }

    private static bool HasMarker(AIContent content) =>
        content is TextContent text
        && text.Text.Contains(PromptCacheConventions.CacheBoundaryMarker, StringComparison.Ordinal);

    private static IEnumerable<AIContent> RemoveMarkers(AIContent content) =>
        HasMarker(content) ? CopyUnlessBlank((TextContent)content, ((TextContent)content).Text) : [content];

    /// <summary>
    /// Copies <paramref name="original"/> with <paramref name="text"/> without its markers, or returns nothing if
    /// that leaves only blank text.
    /// </summary>
    private static IEnumerable<AIContent> CopyUnlessBlank(TextContent original, string text)
    {
        var clean = CacheMarkerRemovingChatClient.RemoveMarker(text);
        return string.IsNullOrWhiteSpace(clean) ? [] : [Copy(original, clean)];
    }

    private static TextContent Copy(TextContent original, string text) =>
        new(text) { AdditionalProperties = original.AdditionalProperties?.Clone() };

    private static ChatOptions? MarkLastTool(ChatOptions? options)
    {
        var tools = options?.Tools?.ToList();
        var last = tools?.FindLastIndex(t => t is AIFunctionDeclaration) ?? -1;
        if (last < 0)
            return options;

        tools![last] = new CacheMarkedTool((AIFunctionDeclaration)tools[last]);
        var copy = options!.Clone();
        copy.Tools = tools;
        return copy;
    }

    /// <summary>
    /// A tool's description plus a cache mark. The SDK only reads it to build the request; running the tool
    /// happens outside this client, with the caller's original.
    /// </summary>
    private sealed class CacheMarkedTool(AIFunctionDeclaration tool) : AIFunctionDeclaration
    {
        public override string Name => tool.Name;

        public override string Description => tool.Description;

        public override JsonElement JsonSchema => tool.JsonSchema;

        public override JsonElement? ReturnJsonSchema => tool.ReturnJsonSchema;

        public override IReadOnlyDictionary<string, object?> AdditionalProperties { get; } =
            new Dictionary<string, object?>(tool.AdditionalProperties)
            {
                [nameof(Tool.CacheControl)] = new CacheControlEphemeral()
            };
    }
}
