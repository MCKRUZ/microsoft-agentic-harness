using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Anthropic.Models.Messages;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Infrastructure.AI.Clients;

/// <summary>
/// Adapts the Claude SDK's <see cref="IChatClient"/> to what the harness expects: one system prompt, no
/// sampling settings, and token counts that do not overlap.
/// </summary>
/// <remarks>
/// <para>
/// <b>System prompt.</b> <see cref="ChatOptions.Instructions"/> and then every system message, in order, go at
/// the front. The SDK puts instructions last and leaves a later system message (such as a structured-output
/// retry's) in the conversation, where the API rejects it unless the model accepts one there. Blank text is
/// left out, because the SDK would send it as a block of its own.
/// </para>
/// <para>
/// <b>Sampling settings.</b> The API version the SDK uses rejects temperature, top-p and top-k. The SDK drops
/// them silently, so this class drops them first in order to log a warning: a run that asked for temperature 0
/// would otherwise look repeatable when it is not.
/// </para>
/// <para>
/// <b>Token counts.</b> The SDK's input count includes cache reads and writes. The harness bills the three
/// separately, so they are separated here. The total is left unset for consumers to work out.
/// </para>
/// <para>The caller's messages and options are never changed, because agents reuse them.</para>
/// </remarks>
/// <param name="inner">The client that sends the request.</param>
/// <param name="warnedSettings">
/// The settings already warned about. Shared by every client a factory builds, because some are built again for
/// each call. It holds only the three setting names, so it cannot grow.
/// </param>
/// <param name="logger">Receives the warnings, if set.</param>
internal sealed class AnthropicHarnessChatClient(
    IChatClient inner,
    ConcurrentDictionary<string, byte> warnedSettings,
    ILogger? logger) : DelegatingChatClient(inner)
{
    private const string CacheReadKey = nameof(Usage.CacheReadInputTokens);
    private const string CacheCreationKey = nameof(Usage.CacheCreationInputTokens);

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(
            MoveSystemTextToFront(messages, options?.Instructions), PrepareOptions(options), cancellationToken);

        if (response.Usage is { } usage)
            response.Usage = SeparateCachedTokens(usage);

        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var updates = base.GetStreamingResponseAsync(
            MoveSystemTextToFront(messages, options?.Instructions), PrepareOptions(options), cancellationToken);

        await foreach (var update in updates)
        {
            foreach (var usage in update.Contents.OfType<UsageContent>())
                usage.Details = SeparateCachedTokens(usage.Details);

            yield return update;
        }
    }

    private static IReadOnlyList<ChatMessage> MoveSystemTextToFront(
        IEnumerable<ChatMessage> messages, string? instructions)
    {
        var all = messages.ToList();
        List<AIContent> system = [];

        if (!string.IsNullOrEmpty(instructions))
            system.Add(new TextContent(instructions));
        system.AddRange(all.Where(m => m.Role == ChatRole.System).SelectMany(m => m.Contents));
        system.RemoveAll(c => c is TextContent text && string.IsNullOrWhiteSpace(text.Text));

        var conversation = all.Where(m => m.Role != ChatRole.System);
        return system.Count == 0
            ? [.. conversation]
            : [new ChatMessage(ChatRole.System, system), .. conversation];
    }

    /// <summary>Copies the options without the instructions, which are now a message, or sampling settings.</summary>
    private ChatOptions? PrepareOptions(ChatOptions? options)
    {
        if (options is null)
            return null;

        WarnIfSet(nameof(ChatOptions.Temperature), options.Temperature.HasValue);
        WarnIfSet(nameof(ChatOptions.TopP), options.TopP.HasValue);
        WarnIfSet(nameof(ChatOptions.TopK), options.TopK.HasValue);

        var prepared = options.Clone();
        prepared.Instructions = null;
        prepared.Temperature = null;
        prepared.TopP = null;
        prepared.TopK = null;
        return prepared;
    }

    private void WarnIfSet(string setting, bool isSet)
    {
        if (isSet && warnedSettings.TryAdd(setting, 0))
        {
            logger?.LogWarning(
                "{Setting} is left out of Claude requests because the Claude API rejects it, so setting it has " +
                "no effect on Claude. This is logged once for each setting.",
                setting);
        }
    }

    private static UsageDetails SeparateCachedTokens(UsageDetails usage)
    {
        var cacheRead = usage.CachedInputTokenCount ?? 0;
        var counts = new AdditionalPropertiesDictionary<long>();
        foreach (var (name, count) in usage.AdditionalCounts ?? [])
            counts[name] = count;
        counts[CacheReadKey] = cacheRead;
        counts.TryAdd(CacheCreationKey, 0);

        return new UsageDetails
        {
            InputTokenCount = usage.InputTokenCount - cacheRead - counts[CacheCreationKey],
            OutputTokenCount = usage.OutputTokenCount,
            ReasoningTokenCount = usage.ReasoningTokenCount,
            AdditionalCounts = counts
        };
    }
}
