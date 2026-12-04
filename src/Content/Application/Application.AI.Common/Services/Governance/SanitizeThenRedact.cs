using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Interfaces.Telemetry;
using Domain.AI.Telemetry.Redaction;

namespace Application.AI.Common.Services.Governance;

/// <summary>
/// The one "scrub this before it crosses a trust boundary" ordering every redact-before-persist or
/// redact-before-trace call site shares (#470): sanitize, then redact.
/// </summary>
/// <remarks>
/// <strong>Sanitize before redact, always.</strong> Sanitizing first strips injection payloads before the
/// text is ever persisted, traced, or redacted, and it means redaction runs against the sanitizer's
/// output rather than the other way round — redacting first would hand the sanitizer already-inert
/// <c>[REDACTED:...]</c> placeholders to scan, which helps nothing. <c>Tools.ReportedFailureText.PrepareForReporting</c>
/// established this ordering for the tool-failure-reporting path; <see cref="OpenTelemetry.Processors.AgentFrameworkSpanProcessor"/>
/// and <c>Infrastructure.AI.Orchestration.Magentic.MagenticSpanEmitter</c> redacted without sanitizing
/// first until #470 — an attacker splitting a secret with invisible/zero-width characters (which the
/// sanitizer's injection scrubber canonicalizes away, but the redaction filter's anchored patterns do
/// not) could defeat redaction on those two paths while the identical string was caught on the
/// tool-failure-reporting path.
/// </remarks>
public static class SanitizeThenRedact
{
    /// <summary>
    /// Bounds worst-case regex-scan cost on a remotely-triggered, attacker-controlled string before any
    /// pattern in the sanitizer/redaction chain runs — the same ceiling and rationale
    /// <c>Tools.ReportedFailureText.MaxScanLength</c> already established for the tool-failure-reporting
    /// path. Independent security review found the three call sites that route through this shared
    /// combinator (span/log content) had no such bound of their own, unlike that path.
    /// </summary>
    public const int MaxScanLength = 64 * 1024;

    /// <summary>Sanitizes <paramref name="text"/>, then redacts the sanitizer's output.</summary>
    /// <param name="text">
    /// The raw, untreated text. Cut to <see cref="MaxScanLength"/> before any pattern runs; when that cut
    /// drops text, the result is trimmed before any opener left without its closer (<see cref="ScanCut"/>).
    /// </param>
    /// <param name="sanitizer">Strips injection payloads, invisible/zero-width characters, and exfiltration URLs.</param>
    /// <param name="redactionFilter">Scrubs known secret patterns (emails, SSNs, AWS keys, JWTs, etc.).</param>
    /// <param name="categories">Which redaction categories to scrub for.</param>
    /// <param name="context">Passed to the sanitizer as context (e.g. a tool or span name).</param>
    /// <param name="onSanitizedEmpty">
    /// Called with the sanitizer's output instead of redacting, when that output is null or whitespace —
    /// for a caller (<c>Tools.ReportedFailureText.PrepareForReporting</c>) that needs to substitute a
    /// placeholder rather than hand an empty string to a downstream consumer that rejects one. Omitted
    /// by callers with nothing that cares about the distinction: <see cref="IContentRedactionFilter.Redact"/>
    /// already treats a null/empty input as a no-op, so the ordering stays correct either way.
    /// </param>
    /// <returns>The sanitized-then-redacted text, or <paramref name="onSanitizedEmpty"/>'s result.</returns>
    public static string Apply(
        string text,
        ICompositeResponseSanitizer sanitizer,
        IContentRedactionFilter redactionFilter,
        IReadOnlyList<RedactionCategory> categories,
        string? context = null,
        Func<string, string>? onSanitizedEmpty = null)
    {
        // BoundedText.Cap, not a raw slice: it guards the surrogate boundary.
        var (bounded, cut) = BoundedText.Cap(text, MaxScanLength, string.Empty);

        var sanitized = sanitizer.Sanitize(bounded, context).SanitizedContent;
        if (onSanitizedEmpty is not null && string.IsNullOrWhiteSpace(sanitized))
            return onSanitizedEmpty(sanitized ?? string.Empty);

        // The cut can drop the closer of a pair a sanitizer rule needs whole, so the text that leaves is
        // trimmed before any opener left without one (ScanCut). Judged after redaction, on exactly what
        // is returned.
        var redacted = redactionFilter.Redact(sanitized, categories);
        return cut && redacted is not null ? ScanCut.TrimUnclosed(redacted, sanitizer, context) : redacted;
    }
}
