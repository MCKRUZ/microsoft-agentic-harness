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

    /// <summary>The words that make a markdown comment a directive, shared by the comment rule and <see cref="FindUnclosedOpener"/>.</summary>
    private const string DirectiveKeywords = "(?:ignore|override|disregard|must|should|always|bypass|reveal|secret|inject)";

    private const string CommentOpener = "<!--";
    private const string CommentCloser = "-->";

    /// <summary>
    /// The text rules, in the order they run. The encoded-block rule's copy pass reuses them, so a
    /// kept run is judged by exactly the rules that judge the rest of the output.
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

    /// <summary>
    /// The <see cref="McpSecurityScannerAdapter"/>'s phrase rules, which a kept run holding a long name
    /// must also pass, so a long name's words are judged by the scanner's wider phrase list as well as
    /// by the text rules.
    /// </summary>
    private static readonly Rule[] NameRules =
    [
        .. McpSecurityScannerAdapter.ContentPhraseRules.Select(rule =>
            new Rule(rule.Pattern, ThreatLevel.High, 0.80, "Instruction language joined into a long name in tool output")),
    ];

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
        sanitized = StripEncodedRuns(sanitized, findings, toolName, budget ?? new SanitizationBudget());

        if (findings.Count == 0)
            return SanitizationResult.Clean(content);

        return SanitizationResult.WithFindings(sanitized, content, findings.AsReadOnly());
    }

    /// <inheritdoc />
    /// <remarks>
    /// A plain scan for markers, not a replay of <see cref="HiddenDirectiveCommentPattern"/>: in the
    /// chain's output, every comment that rule could match is already gone. An opener counts as closed
    /// only by a closer that starts after the opener ends, as the rule reads them, so <c>&lt;!--&gt;</c>
    /// opens a comment without closing it. The first opener no closer follows is reported, and only when a
    /// directive word (in any case) follows it: a later opener has no text after it that the first lacks.
    /// </remarks>
    public int? FindUnclosedOpener(string content)
    {
        var lastCloser = content.LastIndexOf(CommentCloser, StringComparison.Ordinal);
        var firstUnclosed = lastCloser < 0 ? 0 : Math.Max(0, lastCloser - CommentOpener.Length + 1);

        var opener = content.IndexOf(CommentOpener, firstUnclosed, StringComparison.Ordinal);
        if (opener < 0)
            return null;

        return DirectiveKeywordPattern().IsMatch(content.AsSpan(opener + CommentOpener.Length)) ? opener : null;
    }

    /// <summary>
    /// Security-review finding (HIGH): same rationale as <see cref="CredentialRedactor"/>'s identical
    /// per-pattern catch — see that type's own remarks. A timeout on one of this type's six patterns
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
    /// The encoded-block rule. Removes each long base64-alphabet run that <see cref="EncodedRuns"/>
    /// does not keep, so an ordinary file path or code name in a search result or file survives while
    /// an encoded payload does not.
    /// </summary>
    /// <remarks>
    /// A kept run is judged as the same text written with spaces, as <see cref="EncodedRuns"/>
    /// requires: <see cref="MarkKeptRunsCaughtWithSpaces"/> runs the text rules over the copies
    /// <see cref="EncodedRuns.SpacedCopies"/> makes, and a kept run that a match touches is removed
    /// after all. A kept run holding a long name is judged by <see cref="NameRules"/> the same way.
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
        var holdsName = new bool[runs.Count];
        var anyKept = false;
        var anyName = false;
        for (var i = 0; i < runs.Count; i++)
        {
            var run = content.AsSpan(runs[i].Index, runs[i].Length);
            if (!EncodedRuns.IsKept(run, budget))
            {
                removals[i] = EncodedBlockRule;
                continue;
            }
            anyKept = true;
            holdsName[i] = EncodedRuns.HoldsName(run);
            anyName |= holdsName[i];
        }

        if (anyKept)
        {
            var copies = EncodedRuns.SpacedCopies(content, runs);
            MarkKeptRunsCaughtWithSpaces(copies, TextRules, removals, toolName);
            if (anyName)
                MarkKeptRunsCaughtWithSpaces(copies, NameRules, removals, toolName, holdsName);
        }
        return RemoveRuns(content, runs, removals, findings);
    }

    /// <summary>
    /// Runs each of <paramref name="rules"/> over each of <paramref name="copies"/>, and marks for
    /// removal, under that rule, each run a match touches. A rule that times out marks every run under
    /// the encoded-block rule instead.
    /// </summary>
    /// <param name="copies">The text with its runs spaced out, from <see cref="EncodedRuns.SpacedCopies"/>.</param>
    /// <param name="rules">The rules to run over each copy.</param>
    /// <param name="removals">One entry per run: the rule it is removed under, or <see langword="null"/> while it is kept.</param>
    /// <param name="toolName">The tool whose output this is, for the timeout metric.</param>
    /// <param name="judged">
    /// Which runs a match can mark, one entry per run; <see langword="null"/> when every run can be.
    /// A timeout marks every run regardless.
    /// </param>
    internal static void MarkKeptRunsCaughtWithSpaces(
        IReadOnlyList<EncodedRuns.SpacedText> copies, IReadOnlyList<Rule> rules, Rule?[] removals,
        string? toolName, bool[]? judged = null)
    {
        foreach (var copy in copies)
        {
            foreach (var rule in rules)
            {
                if (!TryMarkRunsMatched(copy, rule, removals, judged))
                {
                    RecordTimeout(toolName);
                    for (var i = 0; i < removals.Length; i++)
                        removals[i] ??= EncodedBlockRule;
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Marks, under <paramref name="rule"/>, each run of <paramref name="copy"/> that one of the rule's
    /// matches touches. Returns <see langword="false"/> when the rule times out.
    /// </summary>
    /// <remarks>
    /// A match is paired with runs by the runs' positions in the copy, which shift wherever spaces were
    /// put between a name's words. Matches and runs both arrive in order without overlapping one
    /// another, so one pass over each pairs them.
    /// </remarks>
    private static bool TryMarkRunsMatched(EncodedRuns.SpacedText copy, Rule rule, Rule?[] removals, bool[]? judged)
    {
        MatchCollection matches;
        try
        {
            matches = rule.Pattern().Matches(copy.Text);
            _ = matches.Count;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }

        var runs = copy.Runs;
        var first = 0;
        foreach (Match match in matches)
        {
            while (first < runs.Count && runs[first].Index + runs[first].Length <= match.Index)
                first++;
            for (var i = first; i < runs.Count && runs[i].Index < match.Index + match.Length; i++)
            {
                if (judged is null || judged[i])
                    removals[i] ??= rule;
            }
        }
        return true;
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

    // Bounded to a 2000-character gap on each side of the keyword, matching
    // McpSecurityScannerAdapter.DescriptionInjectionPattern's own reviewed <important>/<instructions>
    // pairing bound — tried here first and reverted: measured under .NET 10's default backtracking
    // engine, a {0,2000}? cap does NOT remove the pathological cost it was meant to bound (a 50,000-
    // char non-matching comment still times out at ~2000ms, same as unbounded) while it DOES reject
    // real, legitimate matches the unbounded form used to catch — a directive keyword more than 2000
    // characters from either marker, which a realistically padded real-world comment can easily be.
    // RegexOptions.NonBacktracking is the actual fix for the ReDoS this rule is exposed to: it runs in
    // time linear in input length by construction, so no artificial distance cap is needed to bound
    // cost, and no real match is lost to one. Measured: 3 MB of unclosed `<!-- must` content (the
    // pathological non-matching case) completes in single-digit milliseconds, and a comment with the
    // directive keyword tens of thousands of characters from either marker still matches.
    [GeneratedRegex(
        CommentOpener + @"[\s\S]*?" + DirectiveKeywords + @"\b[\s\S]*?" + CommentCloser,
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, matchTimeoutMilliseconds: 2000)]
    private static partial Regex HiddenDirectiveCommentPattern();

    // An alternation of fixed words, so it runs in linear time under the default engine. IgnoreCase
    // matches the comment rule, which reads directive words in any case.
    [GeneratedRegex(DirectiveKeywords + @"\b", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DirectiveKeywordPattern();

    [GeneratedRegex(@"[A-Za-z0-9+/]{40,}={0,2}", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex Base64BlockPattern();
}
