using System.Text.RegularExpressions;
using Application.AI.Common.Interfaces;
using Domain.Common.Config.MetaHarness;
using Infrastructure.AI.Redaction;
using Microsoft.Extensions.Options;

namespace Infrastructure.AI.Security;

/// <summary>
/// Regex-based secret redactor that scans free-text strings for known secret patterns
/// and filters config keys by a configurable denylist.
/// </summary>
/// <remarks>
/// <para>
/// Patterns are compiled once at construction time from <see cref="MetaHarnessConfig.SecretsRedactionPatterns"/>
/// and the hardcoded free-text regex set. Config changes are not reflected at runtime — restart
/// the service to pick up updated denylist patterns.
/// </para>
/// <para>
/// All methods are thread-safe: compiled <see cref="Regex"/> instances are stateless after
/// construction, and the denylist is an immutable snapshot captured at startup.
/// </para>
/// </remarks>
public sealed class PatternSecretRedactor : ISecretRedactor
{
    private readonly IReadOnlyList<string> _denylistPatterns;
    private readonly IReadOnlyList<(Regex Pattern, string Replacement)> _redactionPatterns;
    private readonly JsonTextEditor _json;
    private readonly JsonTextEditor _jsonNamesOnly;

    /// <summary>
    /// Initializes a new instance using the meta-harness configuration for the denylist.
    /// </summary>
    /// <param name="config">
    /// The meta-harness configuration monitor. Only <see cref="MetaHarnessConfig.SecretsRedactionPatterns"/>
    /// is read, and only at construction time. Changes to the config after startup are ignored.
    /// </param>
    public PatternSecretRedactor(IOptionsMonitor<MetaHarnessConfig> config)
        : this(config.CurrentValue.SecretsRedactionPatterns ?? [])
    {
    }

    /// <summary>
    /// Initializes a new instance with an explicit denylist. Intended for testing.
    /// </summary>
    /// <param name="denylistPatterns">
    /// Case-insensitive substrings matched against config key names by <see cref="IsSecretKey"/>.
    /// Must not be null; pass an empty list to disable key filtering.
    /// </param>
    public PatternSecretRedactor(IReadOnlyList<string> denylistPatterns)
    {
        _denylistPatterns = denylistPatterns;
        _redactionPatterns = Array.AsReadOnly(BuildRedactionPatterns());
        IReadOnlyList<TextEdit> FindInText(string text) => RedactFreeText(text).ToEdits();
        _json = new JsonTextEditor(FindInText, IsSecretKeyName, editWritten: FindInText);
        _jsonNamesOnly = new JsonTextEditor(_ => [], IsSecretKeyName, keepFromSecret: StartAndEndMarks);
    }

    /// <summary>
    /// Above this length the structural JSON pass in <see cref="Redact"/> is skipped in favor of the
    /// regex-only fallback. <see cref="Redact"/> is called on tool outputs specifically <em>above</em>
    /// a token-compression threshold (see <c>ToolOutputCompressionBehavior</c>), so nothing bounds
    /// how large an input reaches this method — scanning every value of an unbounded
    /// payload against every pattern on that path would trade one regex scan for an unbounded number.
    /// Payloads above this size keep only regex-based protection: a secret escaped inside
    /// nested JSON in a payload this large goes unredacted by the structural pass, but every
    /// unescaped/URL-embedded shape the regex patterns already cover is still caught. Mirrored as
    /// <c>ToolPayloadRedactor.MaxStructuralRedactionCeiling</c> (Application layer) so a caller with
    /// no size cap of its own — <c>ToolDiagnosticsMiddleware</c>'s persisted-record path — can
    /// withhold rather than preview a payload this large, instead of risking an unredacted secret in
    /// what it persists. Keep the two values in sync if either changes.
    /// </summary>
    private const int MaxStructuralRedactionLength = 64 * 1024;

    /// <inheritdoc />
    /// <remarks>
    /// When <paramref name="input"/> is valid JSON and no longer than
    /// <see cref="MaxStructuralRedactionLength"/>, it is redacted one value at a time instead of as raw
    /// text: a value whose key names a secret is replaced outright, and a string value that is itself
    /// JSON (the escaped-nested-payload shape, e.g. a request body serialized as a string field) is
    /// redacted the same way. This closes the gap the regex-only pass cannot: a key/value pair whose
    /// surrounding quotes are escaped (<c>\"api_key\":\"secret\"</c>) never matches a pattern written
    /// for the unescaped shape. Every other string value still runs through the regex passes below, so
    /// free-text secrets embedded in an otherwise ordinary value (a token in a URL query string) are
    /// still caught.
    /// <para>
    /// The JSON is edited in place (see <see cref="JsonTextEditor"/>), never parsed and written again.
    /// Do not run this before other filters. Its text patterns can remove part of a secret or an attack
    /// that a filter needs to see whole. <see cref="RedactNamedValues"/> is the one to run first.
    /// </para>
    /// Uses the regex-only pass for anything else, and when a pattern times out partway through the
    /// JSON. Every value is scanned against every pattern, each with its own timeout, so a large
    /// document has more chances to hit one than a single scan of the whole text.
    /// </remarks>
    public string? Redact(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        if (input.Length <= MaxStructuralRedactionLength)
        {
            try
            {
                if (_json.Edit(input) is { } edits)
                    return new TracedText(input).Apply(edits).Text;
            }
            catch (RegexMatchTimeoutException)
            {
                // Regex-only still redacts what it can.
            }
        }

        return RedactFreeText(input).Text;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Text longer than <see cref="MaxStructuralRedactionLength"/> is returned unchanged. The marks it keeps
    /// are the first and last lines of a private key and the start and end of a comment. The response
    /// sanitizers need both ends to remove what is between them, and the ends can be in different values.
    /// Removing one leaves the rest of a key, or a hidden attack, in the other values.
    /// </remarks>
    public string? RedactNamedValues(string? input) =>
        input is { Length: > 0 and <= MaxStructuralRedactionLength } && _jsonNamesOnly.Edit(input) is { } edits
            ? new TracedText(input).Apply(edits).Text
            : input;

    /// <summary>
    /// Applies the free-text regex pattern set. Used for input that is not JSON or is too long, and
    /// for each JSON string value.
    /// </summary>
    private TracedText RedactFreeText(string input)
    {
        var result = new TracedText(input);
        foreach (var (pattern, replacement) in _redactionPatterns)
            result = result.Replace(pattern, replacement);
        return result;
    }

    /// <inheritdoc />
    public bool IsSecretKey(string configKey)
    {
        if (string.IsNullOrEmpty(configKey))
            return false;

        foreach (var pattern in _denylistPatterns)
        {
            if (configKey.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    // Every compiled pattern below gets a match timeout — this redactor now sits on a client-facing
    // hot path (streamed tool-call arguments/results), fed by tool-controlled text, and the pattern
    // set is expected to keep growing. None of today's patterns has a super-linear backtracking path,
    // but a timeout is cheap insurance that a future addition can't turn a large tool result into a
    // CPU stall on the request thread.
    //
    // 100ms was too tight in practice: reproduced RegexMatchTimeoutException on a 20-CHARACTER input
    // ("AccountKey=[REDACTED]") under nothing more exotic than a full-solution parallel test run —
    // CPU scheduling contention alone, not backtracking, pushed a trivial match past the deadline.
    // RegexMatchTimeoutException propagates uncaught from RedactFreeText (the regex-only path has no
    // exception handling of its own — see Redact's fail-loud contract), so a timeout this tight risks
    // throwing out of every caller under ordinary production load, not just synthetic pathological
    // input. 2 seconds still bounds a genuinely catastrophic pattern (today's patterns would need
    // orders of magnitude worse backtracking to approach even the old 100ms) while sitting far clear
    // of realistic scheduling jitter.
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The marks to keep (see <see cref="RedactNamedValues"/>). Each is fixed text, never a pattern that
    /// part of a secret could match. The lookahead also finds marks that overlap, as in <c>&lt;!--&gt;</c>.
    /// Declared after <see cref="MatchTimeout"/>, which must be set first.
    /// </summary>
    private static readonly Regex StartOrEndMark = new(
        "(?=(<!--|-->|-----(?:BEGIN|END) (?:RSA |EC |DSA |OPENSSH |ENCRYPTED )?PRIVATE KEY-----))",
        RegexOptions.Compiled, MatchTimeout);

    private static string StartAndEndMarks(string value) =>
        string.Concat(StartOrEndMark.Matches(value).Select(match => match.Groups[1].Value));

    // Keys covered by both the JSON-quoted pattern and the generic key=value/key:value pattern below —
    // kept as one shared alternation so the two patterns can't drift out of sync (a key redacted in one
    // shape but not the other was exactly the bug that motivated this constant). Extended (security
    // review on #391/#392) after measuring that common real-world secret key names were missing:
    // x-api-key, refresh/id/bearer tokens, private/secret-access keys, authorization, credentials,
    // passphrases, and subscription-key headers (Ocp-Apim-Subscription-Key) all passed through
    // unredacted before this list included them.
    private const string SecretKeyAlternation =
        "api[_-]?key|access[_-]?token|refresh[_-]?token|id[_-]?token|bearer[_-]?token|token|" +
        "secret[_-]?key|secret[_-]?access[_-]?key|client[_-]?secret|private[_-]?key|secret|" +
        "password|pwd|passphrase|credentials?|authorization|auth[_-]?token|" +
        "account[_-]?key|shared[_-]?access[_-]?key|connection[_-]?string|sas[_-]?token|" +
        "subscription[_-]?key|x[_-]api[_-]key|ocp[_-]apim[_-]subscription[_-]key";

    // Anchored (whole-key) match for JSON property names — deliberately distinct
    // from IsSecretKey/_denylistPatterns, which is a separate, config-driven, substring-match
    // denylist used only for filtering config-snapshot keys. Conflating the two would change
    // IsSecretKey's contract for its existing callers. Built once from the same SecretKeyAlternation
    // the free-text patterns use, so a JSON object key and the equivalent free-text "key=value" shape
    // can never redact one and miss the other. The key is trimmed before matching — a key with
    // incidental leading/trailing whitespace (a sloppily-serialized tool argument) is still exactly
    // "api_key" as far as an attacker or a careless tool author is concerned.
    private static readonly Regex SecretKeyNameRegex = new(
        $"^(?:{SecretKeyAlternation})$", RegexOptions.Compiled | RegexOptions.IgnoreCase, MatchTimeout);

    private static bool IsSecretKeyName(string key) => SecretKeyNameRegex.IsMatch(key.Trim());

    private static (Regex Pattern, string Replacement)[] BuildRedactionPatterns() =>
    [
        // Bearer tokens: case-insensitive; replaces entire match preserving the "Bearer" prefix.
        // The character class [A-Za-z0-9\-._~+/] excludes '[' and ']', so "[REDACTED]" is immune.
        (
            new Regex(
                @"Bearer\s+[A-Za-z0-9\-._~+/]+=*",
                RegexOptions.Compiled | RegexOptions.IgnoreCase, MatchTimeout),
            "Bearer [REDACTED]"
        ),

        // Connection string value segments: AccountKey=..., Password=..., etc.
        // Negative lookahead (?!\[REDACTED\]) ensures idempotency — already-redacted values
        // are not re-matched on a second Redact() call.
        (
            new Regex(
                @"(?i)(AccountKey|Password|pwd|SharedAccessKey)\s*=\s*(?!\[REDACTED\])[^;""'\s]+",
                RegexOptions.Compiled, MatchTimeout),
            "$1=[REDACTED]"
        ),

        // Generic key=value / key:value secret pairs, covering both quoted and unquoted values (a
        // bare key with a quoted value — "api_key: \"value\"" in YAML, "api_key=\"value\"" in a log
        // line — is a normal, common shape the JSON-quoted pattern below does NOT cover, since that
        // pattern requires the KEY to be quoted too).
        //
        // The value alternation tries, in order: a double-quoted string, a single-quoted string, then
        // a bounded unquoted run. Two mistakes this specifically avoids, both shipped and caught by
        // review before merge:
        //   1. A bare \S+ is greedy across the whole rest of a whitespace-free string, so on compact
        //      JSON (no spaces) a key found inside a serialized string value (e.g. "...?api_key=abc123"
        //      embedded in a URL) would consume every remaining character in the document — the
        //      closing quote, every later key, the closing brace — corrupting the JSON and silently
        //      dropping the rest of the payload.
        //   2. Narrowing the value class to [^;"'\s]+ alone (excluding quotes) fixes (1) but makes the
        //      pattern quote-hostile: a value that starts with a quote has nothing left to match at
        //      that position, so the match fails outright and the secret passes through completely
        //      unredacted — worse than the greedy-corruption bug it replaced, since (1) still exposed
        //      the leaked leading string of the secret while (2) exposed the whole one. The quoted
        //      alternatives above must be tried first so a quoted value is matched by its own bounded
        //      class instead of falling through to the unquoted one.
        //
        // The separator is captured (not hardcoded) so the replacement preserves whichever of "=" or
        // ":" the input actually used, rather than silently rewriting "api_key: value" into
        // "api_key=value" and potentially invalidating the surrounding document.
        // Negative lookahead (?!\[REDACTED\]) ensures idempotency. A second negative lookahead,
        // (?!Bearer\s), defers to the Bearer-token pattern above for a value shaped "Bearer <token>" —
        // added when SecretKeyAlternation grew "authorization"/"auth_token": without it, this pattern's
        // unquoted-value branch (which stops at the first whitespace) matched just the word "Bearer" as
        // the "value" for a key like "Authorization", corrupting "Authorization: Bearer [REDACTED]"
        // (correctly redacted by the pattern above) into "Authorization: [REDACTED] [REDACTED]".
        (
            new Regex(
                $@"(?i)({SecretKeyAlternation})(\s*[=:]\s*)(?!\[REDACTED\])(?!Bearer\s)(?:""[^""]*""|'[^']*'|[^;""'\s]+)",
                RegexOptions.Compiled, MatchTimeout),
            "$1$2[REDACTED]"
        ),

        // JSON-quoted key/value secret pairs: "api_key":"value". The generic pattern above requires
        // an unquoted key, so it never matches this shape — and tool payloads streamed to clients are
        // routinely JSON (function-call arguments, tool results serialized as objects).
        // The value matcher (?:\\.|[^"\\])* is escape-aware — it treats "\"" as part of the value
        // rather than ending the match there, unlike a plain [^"]* which stops at the first quote
        // character regardless of the preceding backslash and truncates the match mid-value, leaking
        // the remainder of an escaped secret and corrupting the surrounding JSON in the output.
        // Negative lookahead (?!\[REDACTED\]) ensures idempotency.
        (
            new Regex(
                $@"(?i)""({SecretKeyAlternation})""\s*:\s*""(?!\[REDACTED\])(?:\\.|[^""\\])*""",
                RegexOptions.Compiled, MatchTimeout),
            @"""$1"":""[REDACTED]"""
        ),
    ];
}
