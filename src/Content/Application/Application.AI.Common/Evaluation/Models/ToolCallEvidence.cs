using Application.AI.Common.Helpers;
using Microsoft.Extensions.AI;

namespace Application.AI.Common.Evaluation.Models;

/// <summary>
/// One turn's tool calls as the agent saw them, <b>not redacted</b>, for a metric that must check them exactly.
/// </summary>
/// <remarks>
/// <para>
/// <b>Never store, log, report, stream or send this to a model.</b> It can hold secrets and personal data that the
/// filters for saved records would remove. Those filters recognize secrets, not ordinary file content, so they do not
/// make it safe to print. A metric should report only counts, yes/no values and fixed words. Only an
/// <see cref="Interfaces.IToolEvidenceMetric"/> receives it, and only while a case is being scored.
/// </para>
/// <para>
/// It exists because <see cref="Application.AI.Common.Models.Conversations.ToolCallRecord"/> cannot be used as proof.
/// Those records are filtered as text after they become JSON, which can break the JSON or hide an ordinary file path.
/// This is a separate type so that passing it to something that stores or replays records does not compile.
/// </para>
/// <para>
/// "As the agent saw them" matters: filters on what a tool returns to the agent have already run. Text the agent never
/// saw is not here, so a metric cannot give credit for it.
/// </para>
/// <para>
/// Content is reachable only through <see cref="GetCalls"/>, a method, because serializers and structured loggers read
/// properties.
/// </para>
/// </remarks>
public sealed class ToolCallEvidence
{
    /// <summary>The most calls kept for one turn. The earliest are kept.</summary>
    public const int MaxCalls = 64;

    /// <summary>The most characters kept of one call's arguments, and of its result.</summary>
    public const int MaxPayloadChars = 65_536;

    private readonly IReadOnlyList<EvidencedToolCall> _calls;

    private ToolCallEvidence(IReadOnlyList<EvidencedToolCall> calls, ToolCallEvidenceGaps gaps)
    {
        _calls = calls;
        Gaps = gaps;
    }

    /// <summary>
    /// Whether this shows every tool call made while the case ran. When false, a metric must not treat "not seen" as
    /// "did not happen", or trust that a call is shown with its own result.
    /// </summary>
    /// <remarks>
    /// False when the turn made more than <see cref="MaxCalls"/> calls; when a call or result could not be matched by a
    /// unique ID; when the model provider ran a tool itself; when a call needed approval; when the turn held content of
    /// a kind that might show tool use (see <see cref="CanShowToolUse"/>); when delegated or nested work ran, because
    /// its calls are not here; or when a second turn tried to claim the capture. <see cref="Gaps"/> says which.
    /// </remarks>
    public bool HasEveryCall => Gaps == ToolCallEvidenceGaps.None;

    /// <summary>Why this might not show every call; <see cref="ToolCallEvidenceGaps.None"/> when it shows them all.</summary>
    public ToolCallEvidenceGaps Gaps { get; }

    /// <summary>Copies a turn's tool calls, within the limits above.</summary>
    /// <param name="exchanges">The turn's extracted calls, in order, before any treatment for saved records.</param>
    /// <param name="contents">
    /// The original content those calls were extracted from. It is compared with them and not kept. It is required
    /// because extraction alone cannot show what it left out.
    /// </param>
    /// <returns>The copy. It is empty, not null, when the turn used no tools.</returns>
    public static ToolCallEvidence From(IReadOnlyList<ToolExchange> exchanges, IEnumerable<AIContent> contents)
    {
        ArgumentNullException.ThrowIfNull(exchanges);
        ArgumentNullException.ThrowIfNull(contents);

        var tooMany = exchanges.Count > MaxCalls ? ToolCallEvidenceGaps.TooManyCalls : ToolCallEvidenceGaps.None;
        return new ToolCallEvidence(
            Array.AsReadOnly(exchanges.Take(MaxCalls).Select(exchange => new EvidencedToolCall(exchange)).ToArray()),
            tooMany | FindGaps(exchanges, contents));
    }

    /// <summary>Whether a piece of a turn's content might show that a tool was used.</summary>
    /// <param name="content">One piece of the turn's content.</param>
    /// <returns>
    /// False only for text, reasoning and usage. Every other kind counts, including kinds added to the library later, so
    /// content nobody has checked makes a copy incomplete rather than being ignored. Code that keeps only part of a
    /// turn's content before calling <see cref="From"/> must use this to decide what to keep.
    /// </returns>
    public static bool CanShowToolUse(AIContent content) =>
        content is not (TextContent or TextReasoningContent or UsageContent);

    /// <summary>Returns the same calls, marked as missing some for the given reasons as well.</summary>
    internal ToolCallEvidence WithGaps(ToolCallEvidenceGaps gaps) => new(_calls, Gaps | gaps);

    /// <summary>Returns the calls, in order. See this type's remarks before using what they hold.</summary>
    public IReadOnlyList<EvidencedToolCall> GetCalls() => _calls;

    // Extraction pairs by ID for replay. It drops a call whose ID is blank or repeated, and can then give the first call
    // the dropped call's result. It reads only function calls and results, so any other kind means something is missing:
    // a tool the model provider ran, for example, or a call inside an approval request.
    private static ToolCallEvidenceGaps FindGaps(IReadOnlyList<ToolExchange> exchanges, IEnumerable<AIContent> contents)
    {
        var toolUse = contents.Where(CanShowToolUse).ToList();
        var calls = toolUse.OfType<FunctionCallContent>().ToList();
        var unanswered = calls.Select(call => call.CallId).ToHashSet(StringComparer.Ordinal);
        var gaps = calls.Count == exchanges.Count ? ToolCallEvidenceGaps.None : ToolCallEvidenceGaps.UnmatchedCalls;

        // Removing each ID as it is answered also catches a second result for the same call.
        foreach (var content in toolUse)
        {
            gaps |= content switch
            {
                FunctionCallContent => ToolCallEvidenceGaps.None,
                FunctionResultContent result when unanswered.Remove(result.CallId) => ToolCallEvidenceGaps.None,
                FunctionResultContent => ToolCallEvidenceGaps.UnmatchedCalls,
                _ => ToolCallEvidenceGaps.UnrecognizedContent
            };
        }

        return gaps;
    }
}
