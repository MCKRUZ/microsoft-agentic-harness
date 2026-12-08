using System.Runtime.CompilerServices;
using Application.AI.Common.Services;
using Microsoft.Extensions.AI;

namespace Application.AI.Common.Middleware;

/// <summary>
/// Shows a scored turn's <see cref="ToolCallEvidenceCapture"/> every message the agent's tool loop sends to the model and
/// every reply it gets back, so the tool calls of a turn that fails partway can still be reported.
/// </summary>
/// <remarks>
/// <para>
/// A turn that finishes is copied from its own response. A turn that fails loses that response, and the saved records
/// are filtered, so this is the only unfiltered view of what it did. It sits directly under the tool loop, where it sees
/// what the agent saw: every call the model asked for and every result sent back to the model.
/// </para>
/// <para>
/// It changes nothing it passes on. Unless a turn of this agent is being scored, it only checks one ambient value. It
/// reports to a capture only when that turn armed the capture for this instance, so a child agent's calls, made from
/// inside a tool, never land in the parent turn's copy.
/// </para>
/// </remarks>
public sealed class ToolCallEvidenceObserver : DelegatingChatClient
{
    /// <summary>Initializes a new instance of the <see cref="ToolCallEvidenceObserver"/> class.</summary>
    /// <param name="innerClient">The client below the tool loop.</param>
    public ToolCallEvidenceObserver(IChatClient innerClient)
        : base(innerClient)
    {
    }

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var request = messages as IReadOnlyCollection<ChatMessage> ?? [.. messages];
        ToolCallEvidenceCapture.Observe(this, request);

        var response = await base.GetResponseAsync(request, options, cancellationToken).ConfigureAwait(false);
        ToolCallEvidenceCapture.Observe(this, response.Messages);
        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var request = messages as IReadOnlyCollection<ChatMessage> ?? [.. messages];
        ToolCallEvidenceCapture.Observe(this, request);

        await foreach (var update in base.GetStreamingResponseAsync(request, options, cancellationToken)
                           .ConfigureAwait(false))
        {
            ToolCallEvidenceCapture.Observe(this, update.Contents);
            yield return update;
        }
    }
}
