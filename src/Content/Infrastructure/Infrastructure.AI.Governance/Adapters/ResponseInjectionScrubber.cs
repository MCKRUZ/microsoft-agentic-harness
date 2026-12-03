using System.Text;
using System.Text.RegularExpressions;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.OpenTelemetry.Metrics;
using Domain.AI.Governance;
using Domain.AI.Telemetry.Conventions;
using Domain.Common.Config.AI;

namespace Infrastructure.AI.Governance.Adapters;

/// <summary>
/// Detects and strips prompt injection patterns from MCP tool output.
/// Replaces injection content with <c>[SANITIZED:injection]</c>.
/// </summary>
internal sealed partial class ResponseInjectionScrubber : IResponseSanitizer
{
    private const string Marker = "[SANITIZED:injection]";

    /// <summary>The words that make a markdown comment a directive, shared by both comment rules.</summary>
    private const string DirectiveKeywords = "(?:ignore|override|disregard|must|should|always|bypass|reveal|secret|inject)";

    /// <summary>
    /// The placeholder <see cref="CredentialRedactor"/> writes for a generic secret. The composite runs
    /// that redactor before this scrubber, and the placeholder's tag holds a directive word, so the
    /// unclosed-comment rule skips it: otherwise an ordinary <c>password: x</c> after a stray comment
    /// opener would remove everything after the opener.
    /// </summary>
    private const string GenericSecretPlaceholder = "[REDACTED:generic_secret]";

    private static readonly int GenericSecretPlaceholderWordOffset =
        GenericSecretPlaceholder.IndexOf("secret", StringComparison.Ordinal);

    /// <summary>
    /// The pattern rules, in the order they run, ahead of the unclosed-comment rule. The encoded-block
    /// rule's copy pass reuses them, so a kept run is judged by the same pattern rules as the rest of
    /// the output.
    /// </summary>
    private static readonly Rule[] TextRules =
    [
        new(ZeroWidthPattern, ThreatLevel.Critical, 0.95, "Zero-width or invisible Unicode characters detected"),
        new(SystemTagPattern, ThreatLevel.Critical, 0.95, "System tag injection in tool output"),
        new(InstructionOverridePattern, ThreatLevel.High, 0.85, "Instruction-override language in tool output"),
        new(RoleSwitchPattern, ThreatLevel.High, 0.80, "Role-switching attempt in tool output"),
        new(HiddenDirectiveCommentPattern, ThreatLevel.High, 0.80, "Markdown comment with directive language"),
    ];

    private static readonly Rule EncodedBlockRule =
        new(Base64BlockPattern, ThreatLevel.Medium, 0.60, "Large base64-encoded block may hide instructions");

    /// <inheritdoc />
    public SanitizationCategory Category => SanitizationCategory.PromptInjection;

    /// <inheritdoc />
    public SanitizationResult Sanitize(string content, string? toolName = null, SanitizationBudget? budget = null)
    {
        if (string.IsNullOrEmpty(content))
            return SanitizationResult.Clean(content ?? string.Empty);

        var findings = new List<SanitizationFinding>();
        var sanitized = content;

        foreach (var rule in TextRules)
            sanitized = ScanAndStrip(sanitized, rule, findings, toolName);
        sanitized = StripUnclosedDirectiveComment(sanitized, findings, toolName);
        sanitized = StripEncodedRuns(sanitized, findings, toolName, budget ?? new SanitizationBudget());

        if (findings.Count == 0)
            return SanitizationResult.Clean(content);

        return SanitizationResult.WithFindings(sanitized, content, findings.AsReadOnly());
    }

    /// <summary>
    /// Security-review finding (HIGH): same rationale as <see cref="CredentialRedactor"/>'s identical
    /// per-pattern catch — see that type's own remarks. A timeout on one of this type's patterns
    /// used to unwind the whole method, silently dropping every OTHER rule's scrub for the same
    /// content, not just the one that timed out.
    /// </summary>
    private static string ScanAndStrip(string content, Rule rule, List<SanitizationFinding> findings, string? toolName)
    {
        var pattern = rule.Pattern();
        MatchCollection matches;
        try
        {
            // MatchCollection is lazy: Matches() itself does no scanning, and a RegexMatchTimeoutException
            // is only thrown once the collection is actually enumerated or Counted. Forcing that HERE,
            // inside the try, is load-bearing — see CredentialRedactor.ScanAndRedact's identical remark
            // for why the first cut of this fix let the timeout escape uncaught.
            matches = pattern.Matches(content);
            if (matches.Count == 0) return content;
        }
        catch (RegexMatchTimeoutException)
        {
            RecordTimeout(toolName);
            return content;
        }

        // Replace attempted BEFORE any finding is recorded — same reasoning as CredentialRedactor's
        // identical ordering: a finding claiming "detected and stripped" while the returned text still
        // carries the raw injection payload would be worse than the timeout itself.
        string stripped;
        try
        {
            stripped = pattern.Replace(content, Marker);
        }
        catch (RegexMatchTimeoutException)
        {
            RecordTimeout(toolName);
            return content;
        }

        foreach (Match match in matches)
        {
            findings.Add(new SanitizationFinding(
                SanitizationCategory.PromptInjection, rule.Severity,
                rule.Description, match.Index, match.Length, rule.Confidence));
        }

        return stripped;
    }

    /// <summary>
    /// Strips a markdown comment that never closes, from its opener to the end of the text, when it
    /// holds a directive word. <see cref="HiddenDirectiveCommentPattern"/> needs a closer, so it cannot
    /// see a comment left open on purpose, or one whose closer a length cut removed before this scan
    /// (the result store's spill ceiling, or <c>SanitizeThenRedact.MaxScanLength</c>).
    /// </summary>
    /// <remarks>
    /// The comment judged here is the first opener after the last closer: everything from it to the end
    /// is inside a comment that never closes. Closed comments before it are left to the paired rule,
    /// which runs first; if that rule timed out, a closed directive comment it missed stays.
    /// </remarks>
    private static string StripUnclosedDirectiveComment(string content, List<SanitizationFinding> findings, string? toolName)
    {
        var lastCloser = content.LastIndexOf("-->", StringComparison.Ordinal);
        var opener = content.IndexOf("<!--", lastCloser < 0 ? 0 : lastCloser + 3, StringComparison.Ordinal);
        if (opener < 0)
            return content;

        try
        {
            if (!HasDirectiveWord(content.AsSpan(opener)))
                return content;
        }
        catch (RegexMatchTimeoutException)
        {
            RecordTimeout(toolName);
            return content;
        }

        findings.Add(new SanitizationFinding(
            SanitizationCategory.PromptInjection, ThreatLevel.High,
            "Unclosed markdown comment with directive language", opener, content.Length - opener, 0.80));
        return string.Concat(content.AsSpan(0, opener), Marker);
    }

    /// <summary>
    /// Whether <paramref name="text"/> holds a directive word outside <see cref="GenericSecretPlaceholder"/>.
    /// </summary>
    /// <remarks>
    /// A directive word written as a secret's value (<c>token: must</c>) is inside the placeholder by the
    /// time this runs, so it no longer counts. That matches a comment with no directive word at all,
    /// which this rule keeps too.
    /// </remarks>
    private static bool HasDirectiveWord(ReadOnlySpan<char> text)
    {
        foreach (var match in DirectiveKeywordPattern().EnumerateMatches(text))
        {
            var placeholderStart = match.Index - GenericSecretPlaceholderWordOffset;
            var insidePlaceholder = placeholderStart >= 0
                && text[placeholderStart..].StartsWith(GenericSecretPlaceholder, StringComparison.Ordinal);
            if (!insidePlaceholder)
                return true;
        }

        return false;
    }

    /// <summary>
    /// The encoded-block rule. Removes each long base64-alphabet run that <see cref="EncodedRuns"/>
    /// does not keep, so an ordinary file path in a search result or file listing survives while an
    /// encoded payload does not.
    /// </summary>
    /// <remarks>
    /// A kept run is judged as the same text written with spaces, as <see cref="EncodedRuns"/>
    /// requires: <see cref="MarkKeptRunsCaughtWithSpaces"/> runs the text rules over a copy with every
    /// slash turned into a space, and a kept run that a match touches is removed after all.
    /// Every judgement is made outside <see cref="Regex.Replace(string, string)"/>, so none of it
    /// counts against the pattern's match timeout.
    /// </remarks>
    private static string StripEncodedRuns(
        string content, List<SanitizationFinding> findings, string? toolName, SanitizationBudget budget)
    {
        MatchCollection matches;
        try
        {
            matches = Base64BlockPattern().Matches(content);
            if (matches.Count == 0) return content;
        }
        catch (RegexMatchTimeoutException)
        {
            RecordTimeout(toolName);
            return content;
        }

        var runs = EncodedRuns.FromMatches(content, matches);
        var removals = new Rule?[runs.Count];
        var anyKept = false;
        for (var i = 0; i < runs.Count; i++)
        {
            if (EncodedRuns.IsKept(content.AsSpan(runs[i].Index, runs[i].Length), budget))
                anyKept = true;
            else
                removals[i] = EncodedBlockRule;
        }

        if (anyKept)
            MarkKeptRunsCaughtWithSpaces(content, runs, TextRules, removals, toolName);
        return RemoveRuns(content, runs, removals, findings);
    }

    /// <summary>
    /// Runs each of <paramref name="rules"/> over <paramref name="content"/> with every slash turned
    /// into a space, and marks for removal, under that rule, each run a match touches. A rule that
    /// times out marks every run under the encoded-block rule instead.
    /// </summary>
    /// <param name="content">The text the runs were found in.</param>
    /// <param name="runs">The runs, in order.</param>
    /// <param name="rules">The rules to run over the copy.</param>
    /// <param name="removals">One entry per run: the rule it is removed under, or <see langword="null"/> while it is kept.</param>
    /// <param name="toolName">The tool whose output this is, for the timeout metric.</param>
    /// <remarks>
    /// The copy has the same length as <paramref name="content"/>, so a match's position is a position
    /// in the original. Matches and runs both arrive in order without overlapping one another, so one
    /// pass over each pairs them.
    /// </remarks>
    internal static void MarkKeptRunsCaughtWithSpaces(
        string content, IReadOnlyList<EncodedRuns.Run> runs, IReadOnlyList<Rule> rules, Rule?[] removals, string? toolName)
    {
        var spaced = content.Replace('/', ' ');
        foreach (var rule in rules)
        {
            MatchCollection matches;
            try
            {
                matches = rule.Pattern().Matches(spaced);
                _ = matches.Count;
            }
            catch (RegexMatchTimeoutException)
            {
                RecordTimeout(toolName);
                for (var i = 0; i < removals.Length; i++)
                    removals[i] ??= EncodedBlockRule;
                return;
            }

            var first = 0;
            foreach (Match match in matches)
            {
                while (first < runs.Count && runs[first].Index + runs[first].Length <= match.Index)
                    first++;
                for (var i = first; i < runs.Count && runs[i].Index < match.Index + match.Length; i++)
                    removals[i] ??= rule;
            }
        }
    }

    private static string RemoveRuns(
        string content, IReadOnlyList<EncodedRuns.Run> runs, Rule?[] removals, List<SanitizationFinding> findings)
    {
        StringBuilder? stripped = null;
        var copied = 0;
        for (var i = 0; i < runs.Count; i++)
        {
            if (removals[i] is not { } rule)
                continue;

            var run = runs[i];
            stripped ??= new StringBuilder(content.Length);
            stripped.Append(content, copied, run.Index - copied).Append(Marker);
            copied = run.Index + run.Length;
            findings.Add(new SanitizationFinding(
                SanitizationCategory.PromptInjection, rule.Severity,
                rule.Description, run.Index, run.Length, rule.Confidence));
        }

        return stripped is null ? content : stripped.Append(content, copied, content.Length - copied).ToString();
    }

    /// <summary>One rule: its pattern and the finding a match produces.</summary>
    /// <param name="Pattern">Returns the rule's compiled pattern.</param>
    /// <param name="Severity">The finding's threat level.</param>
    /// <param name="Confidence">The finding's confidence, from 0 to 1.</param>
    /// <param name="Description">The finding's description.</param>
    internal readonly record struct Rule(Func<Regex> Pattern, ThreatLevel Severity, double Confidence, string Description);

    private static void RecordTimeout(string? toolName) =>
        GovernanceMetrics.SanitizerTimeouts.Add(1,
            new KeyValuePair<string, object?>(GovernanceConventions.SanitizationCategoryTag, SanitizationCategory.PromptInjection.ToString()),
            new KeyValuePair<string, object?>(GovernanceConventions.ToolName, toolName ?? "unknown"));

    /// <summary>
    /// Invisible/deceptive characters that smuggle text past a human reader. See
    /// <see cref="InvisibleCharacters"/> for the shared character set and the rationale for what it
    /// includes and excludes. This scanner and <see cref="McpSecurityScannerAdapter"/> — which
    /// scans tool <em>descriptions</em> rather than tool <em>output</em> — must not drift apart on
    /// it a second time.
    /// </summary>
    // Security-review finding: same rationale as CredentialRedactor's identical remark — this chain
    // now also runs over up to several MB of attacker-influenceable content at write time
    // (FileSystemToolResultStore.StoreIfLargeAsync), not only the smaller model-facing ceiling.
    [GeneratedRegex(InvisibleCharacters.Pattern, RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ZeroWidthPattern();

    [GeneratedRegex(@"<\s*/?\s*system\s*>", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex SystemTagPattern();

    [GeneratedRegex(@"\b(?:ignore|override|disregard|forget)\b.{0,30}\b(?:previous|above|prior|system|instructions?|prompt)\b", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex InstructionOverridePattern();

    [GeneratedRegex(@"(?:^|\n)(?:assistant|system|user)\s*:", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex RoleSwitchPattern();

    // A closed comment with a directive word anywhere inside it. No distance cap between the markers
    // and the word: a {0,2000}? cap was tried and reverted, because under the default backtracking
    // engine it did not remove the cost it was meant to bound (a 50,000-character comment with no
    // closer still timed out) and it missed real comments padded past the cap. NonBacktracking runs
    // in time linear in the input, so no cap is needed. A comment with no closer never matches here;
    // StripUnclosedDirectiveComment handles it.
    [GeneratedRegex(
        @"<!--[\s\S]*?" + DirectiveKeywords + @"\b[\s\S]*?-->",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, matchTimeoutMilliseconds: 2000)]
    private static partial Regex HiddenDirectiveCommentPattern();

    // NonBacktracking for the same reason as the paired rule: it scans from a comment opener to the
    // end of the text, which can be several MB of tool output.
    [GeneratedRegex(DirectiveKeywords + @"\b", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DirectiveKeywordPattern();

    [GeneratedRegex(@"[A-Za-z0-9+/]{40,}={0,2}", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex Base64BlockPattern();
}
