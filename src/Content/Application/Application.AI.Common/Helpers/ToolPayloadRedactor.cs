using Application.AI.Common.Interfaces;
using Domain.Common.Helpers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Application.AI.Common.Helpers;

/// <summary>
/// Applies the same redact-then-truncate treatment to a tool call's arguments or result before it
/// leaves the trust boundary — whether that boundary is the persisted observability store
/// (<c>ToolDiagnosticsMiddleware</c>) or a live SSE stream to a browser
/// (<c>ExecuteAgentTurnCommandHandler</c>). Tool payloads routinely carry paths, connection strings,
/// or tokens, so every exposure point needs the identical treatment — this is that one place.
/// </summary>
public static class ToolPayloadRedactor
{
    /// <summary>The length a redacted payload is capped to before it is stored or streamed.</summary>
    public const int MaxPayloadSummaryLength = 500;

    /// <summary>
    /// The length, in UTF-16 characters of the pre-redaction payload (serialized JSON for arguments,
    /// plain text for a result), above which a streamed tool call's arguments or result are withheld
    /// rather than sent. Unlike <see cref="MaxPayloadSummaryLength"/>, neither is ever truncated —
    /// truncating mid-JSON would hand a client invalid, unparseable data, and truncating a result past
    /// <see cref="MaxStructuralRedactionCeiling"/> could still contain an unredacted secret (see
    /// <see cref="Redact"/>'s remarks) — so an oversized payload is withheld whole instead of cut.
    /// Checked against the pre-redaction length deliberately: it is a resource ceiling, not a secrecy
    /// decision, so there is no reason to pay for redaction on a payload that is about to be discarded.
    /// Sits comfortably below <c>PatternSecretRedactor</c>'s own structural-redaction size ceiling
    /// (64KB), so any payload that actually reaches a client has had the full structural JSON-aware
    /// redaction pass applied to it — never just the regex-only fallback.
    /// </summary>
    public const int MaxStreamedToolCallPayloadLength = 16 * 1024;

    /// <summary>
    /// Mirrors <c>PatternSecretRedactor.MaxStructuralRedactionLength</c> (Infrastructure layer,
    /// private) — the length above which that redactor's JSON-aware structural pass is skipped in
    /// favor of a regex-only scan. Duplicated as a separate constant rather than a shared reference
    /// because Application must not depend on Infrastructure (Clean Architecture); the two values
    /// must be changed together.
    /// </summary>
    /// <remarks>
    /// The persistence path (<c>ToolDiagnosticsMiddleware</c>) has no size ceiling of its own, unlike
    /// the streaming path (<see cref="MaxStreamedToolCallPayloadLength"/>, 16KB). Above this size,
    /// <see cref="Redact"/> silently falls back to regex-only redaction, which cannot see through
    /// escaped-nested JSON (the #391 shape) — so a payload larger than this must be withheld rather
    /// than previewed, or the persisted record's 500-char prefix could contain an unredacted secret.
    /// </remarks>
    public const int MaxStructuralRedactionCeiling = 64 * 1024;

    /// <summary>
    /// Redacts <paramref name="payload"/> via <paramref name="redactor"/> (a no-op when
    /// <paramref name="redactor"/> is <see langword="null"/>), then truncates the result to
    /// <paramref name="maxLength"/> characters. Only safe for free-text previews (a log line, a
    /// truncated result string a human reads) — never for a payload a consumer will parse as
    /// structured data, since truncation can land mid-token and produce invalid output. Use
    /// <see cref="Redact"/> for those.
    /// </summary>
    public static string RedactAndTruncate(string payload, ISecretRedactor? redactor, int maxLength = MaxPayloadSummaryLength)
    {
        var redacted = Redact(payload, redactor);
        return redacted.Length > maxLength ? redacted[..maxLength] : redacted;
    }

    /// <summary>
    /// Redacts <paramref name="payload"/> via <paramref name="redactor"/> (a no-op when
    /// <paramref name="redactor"/> is <see langword="null"/>) with no length cap — for a payload whose
    /// consumer needs it intact, e.g. tool-call arguments a client parses as JSON, where truncation
    /// would silently hand back invalid data instead of what was documented as the complete payload.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="redactor"/> is non-null but returned <see langword="null"/>.
    /// <see cref="ISecretRedactor.Redact"/> documents that as valid only for a null input, and
    /// <paramref name="payload"/> here is non-nullable — so it can only mean the redactor is violating
    /// its own contract. Falling back to the raw payload in that case (as a bare <c>??</c> would) is a
    /// silent unredacted leak past a redaction boundary; fail loudly instead.
    /// </exception>
    public static string Redact(string payload, ISecretRedactor? redactor)
    {
        if (redactor is null)
            return payload;

        return redactor.Redact(payload) ?? throw new InvalidOperationException(
            $"{redactor.GetType().Name}.Redact(string) returned null for non-null input, violating " +
            $"{nameof(ISecretRedactor)}'s contract.");
    }

    /// <summary>
    /// Runs <see cref="ISecretRedactor.RedactNamedValues"/> on <paramref name="payload"/>, with the same
    /// handling of a missing redactor and a null result as <see cref="Redact"/>. Use it before other
    /// filters, and <see cref="Redact"/> after them.
    /// </summary>
    /// <param name="payload">The text to redact.</param>
    /// <param name="redactor">Optional secret redactor; a no-op when <see langword="null"/>.</param>
    /// <returns>The text with each value under a secret name replaced.</returns>
    /// <exception cref="InvalidOperationException">The redactor returned null.</exception>
    public static string RedactNamedValues(string payload, ISecretRedactor? redactor)
    {
        if (redactor is null)
            return payload;

        return redactor.RedactNamedValues(payload) ?? throw new InvalidOperationException(
            $"{redactor.GetType().Name}.{nameof(ISecretRedactor.RedactNamedValues)}(string) returned null for " +
            $"non-null input, violating {nameof(ISecretRedactor)}'s contract.");
    }

    /// <summary>
    /// Redacts and size-caps <paramref name="json"/> for a live tool-call-arguments stream —
    /// consolidates the identical "check the ceiling, redact, wrap the result" shape that shipped
    /// independently (and inconsistently) in both <c>ExecuteAgentTurnCommandHandler</c> (bundle SSE)
    /// and <c>AgUiClientToolBridge</c> (AG-UI client round-trip). Above
    /// <see cref="MaxStreamedToolCallPayloadLength"/>, or if redaction itself throws (a redactor-contract
    /// violation), the result is withheld: <c>Json</c> is <c>"{}"</c> and <c>Withheld</c> is
    /// <see langword="true"/> — both failure modes collapse to the same client-visible signal, since
    /// either way the real arguments never reach the consumer and must not be mistaken for the tool's
    /// real (empty) input.
    /// </summary>
    /// <param name="json">The tool call's arguments, already serialized as JSON.</param>
    /// <param name="redactor">Optional secret redactor; a no-op when <see langword="null"/>.</param>
    /// <param name="logger">Logs a warning if redaction throws.</param>
    /// <param name="toolName">
    /// The tool name, logged as a structured field (<c>{ToolName}</c>). <paramref name="toolName"/> is
    /// model/registry-chosen; the structured-field form here is NOT itself what stops a name
    /// containing a newline from forging a second log entry — both of this repo's console formatters
    /// substitute argument values straight into the rendered message text, so a raw newline would
    /// still land in the output regardless of whether it's interpolated or passed as a template arg
    /// (#556 security review). The actual protection is that every caller now passes an already
    /// identifier-sanitized value (<see cref="Domain.Common.Helpers.ToolCallIdentifierSanitizer"/>),
    /// which cannot contain a newline. Kept as a structured field anyway because a sink that DOES
    /// treat fields specially (structured JSON logging, e.g.) benefits from it.
    /// </param>
    /// <param name="callId">The provider-assigned call id, logged as a structured field (<c>{CallId}</c>) — same caveat as <paramref name="toolName"/>.</param>
    public static StreamedToolCallArguments RedactForStreaming(
        string json, ISecretRedactor? redactor, ILogger logger, SanitizedIdentifier toolName, SanitizedIdentifier? callId)
    {
        var (value, withheld) = RedactWithCeiling(json, redactor,
            ex => logger.LogWarning(ex,
                "Failed to redact streamed tool-call arguments for {ToolName} CallId={CallId}", toolName, callId));
        return new StreamedToolCallArguments(withheld ? "{}" : value, withheld);
    }

    /// <summary>
    /// Redacts and size-caps <paramref name="text"/> for a live tool-call-result stream — the
    /// result-path counterpart to <see cref="RedactForStreaming"/>. Above
    /// <see cref="MaxStreamedToolCallPayloadLength"/>, or if redaction itself throws, the result is
    /// withheld: <see cref="StreamedToolCallResult.Text"/> is empty and
    /// <see cref="StreamedToolCallResult.Withheld"/> is <see langword="true"/>. Unlike arguments,
    /// result text has no fixed-placeholder convention to fall back to — it is free text, not JSON a
    /// client parses structurally — so an empty string is enough: <see cref="StreamedToolCallResult.Withheld"/>
    /// is what tells the client nothing meaningful was sent, not the shape of the empty value.
    /// </summary>
    /// <param name="text">The tool result's text, already substituted for a failure via <see cref="SafeResultText"/>.</param>
    /// <param name="redactor">Optional secret redactor; a no-op when <see langword="null"/>.</param>
    /// <param name="logger">Logs a warning if redaction throws.</param>
    /// <param name="callId">
    /// The provider-assigned call id, logged as a structured field (<c>{CallId}</c>). Unlike
    /// <see cref="RedactForStreaming"/>, there is no tool-name field to log alongside it —
    /// <see cref="Microsoft.Extensions.AI.FunctionResultContent"/> carries no name, only the call id
    /// it resolves against.
    /// </param>
    public static StreamedToolCallResult RedactResultForStreaming(
        string text, ISecretRedactor? redactor, ILogger logger, SanitizedIdentifier? callId)
    {
        var (value, withheld) = RedactWithCeiling(text, redactor,
            ex => logger.LogWarning(ex, "Failed to redact streamed tool-call result for CallId={CallId}", callId));
        return new StreamedToolCallResult(withheld ? string.Empty : value, withheld);
    }

    /// <summary>
    /// Shared "check the ceiling, redact, re-check the ceiling" shape behind both
    /// <see cref="RedactForStreaming"/> and <see cref="RedactResultForStreaming"/> — the two differ
    /// only in their withheld-placeholder value (<c>"{}"</c> vs empty string) and log call site, both
    /// of which the caller supplies. Returns the redacted value and whether it was withheld; on
    /// withheld, the returned value is meaningless and the caller substitutes its own placeholder.
    /// </summary>
    /// <param name="payload">The pre-redaction text — serialized JSON for arguments, plain text for a result.</param>
    /// <param name="redactor">Optional secret redactor; a no-op when <see langword="null"/>.</param>
    /// <param name="logFailure">
    /// Logs the caller's own structured warning (tool name and call id for arguments; call id only for
    /// a result, which carries no tool name) when redaction throws — the exception the redaction call
    /// actually threw, passed through rather than swallowed, so the log entry keeps its stack trace.
    /// </param>
    private static (string Value, bool Withheld) RedactWithCeiling(
        string payload, ISecretRedactor? redactor, Action<Exception> logFailure)
    {
        if (payload.Length > MaxStreamedToolCallPayloadLength)
            return (string.Empty, true);

        string redacted;
        try
        {
            redacted = Redact(payload, redactor);
        }
        catch (Exception ex)
        {
            logFailure(ex);
            return (string.Empty, true);
        }

        // The pre-check above bounds the INPUT, but each "[REDACTED]" can be longer than the secret it
        // replaces, so a payload with many short secrets can come back longer than it went in. Re-check
        // the OUTPUT so the ceiling is actually a wire-size ceiling, not just an input-size one.
        return redacted.Length > MaxStreamedToolCallPayloadLength ? (string.Empty, true) : (redacted, false);
    }

    /// <summary>
    /// Guarded variant of <paramref name="produce"/> — typically a call to <see cref="Redact"/> or
    /// <see cref="RedactAndTruncate"/>, optionally preceded by payload preparation such as JSON
    /// serialization. Catches any exception (a redaction-contract violation from a misbehaving
    /// <see cref="ISecretRedactor"/>, or a serialization failure), logs it as a warning via
    /// <paramref name="logger"/>, and returns <paramref name="fallback"/> instead of propagating —
    /// so a redaction failure degrades the one payload it affects rather than aborting the caller.
    /// Centralizes the identical try/catch/log/fallback shape every exposure point around a
    /// redaction call otherwise has to hand-roll — the same "one place" reasoning behind this class
    /// applies to the failure path, not just the success path.
    /// </summary>
    /// <remarks>
    /// Logs <paramref name="failureMessage"/> as a single plain string rather than a structured
    /// template — this failure path is rare (a misbehaving redactor or an unserializable value) and
    /// shared across call sites with different natural template arguments, so a caller-formatted
    /// message is simpler than plumbing per-call structured fields through a generic helper.
    /// <see cref="RedactForStreaming"/> does NOT use this helper, despite an identical
    /// try/catch/log/fallback shape: it needs <c>toolName</c> and <c>callId</c> logged as separate
    /// structured fields, which this helper's single-preformatted-string contract doesn't support.
    /// The identifier-sanitization callers now apply before reaching either helper (#556) is what
    /// actually stops a hostile identifier forging a log entry — not the structured-vs-interpolated
    /// choice itself, see <see cref="RedactForStreaming"/>'s remarks. Widening this helper to take
    /// structured args instead of a plain string was considered and rejected: doing so for one caller
    /// would force every other caller to plumb a template + args pair for no benefit.
    /// </remarks>
    public static string TryOrFallback(Func<string> produce, ILogger logger, string failureMessage, string fallback)
    {
        try
        {
            return produce();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{FailureMessage}", failureMessage);
            return fallback;
        }
    }

    /// <summary>
    /// Returns the text of a tool result, substituting <paramref name="genericFailureMessage"/> when
    /// <see cref="FunctionResultContent.Exception"/> is set. On failure, <see cref="FunctionResultContent.Result"/>
    /// already carries the raw exception message baked into a human-readable string —
    /// <c>FunctionInvokingChatClient</c>'s <c>IncludeDetailedErrors</c> option (set unconditionally by
    /// <c>AgentFactory</c>) appends <see cref="Exception.Message"/> verbatim, which can surface file
    /// paths, connection details, or other internals. None of <see cref="Redact"/>'s patterns are
    /// shaped to catch free-form exception prose, so redaction alone does not close this gap — every
    /// consumer of a tool result's text (a live SSE stream, or the persisted trace store a dashboard
    /// later renders) must call this before <see cref="Redact"/>/<see cref="RedactAndTruncate"/>, not
    /// just the one exposure point that happened to be reviewed first.
    /// </summary>
    public static string SafeResultText(FunctionResultContent result, string genericFailureMessage = "Error: tool call failed.") =>
        result.Exception is not null ? genericFailureMessage : result.Result?.ToString() ?? string.Empty;
}
