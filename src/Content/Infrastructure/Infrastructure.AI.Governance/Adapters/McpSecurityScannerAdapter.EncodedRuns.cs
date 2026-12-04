using System.Text.RegularExpressions;
using Domain.AI.Governance;
using Domain.Common.Config.AI;

namespace Infrastructure.AI.Governance.Adapters;

internal sealed partial class McpSecurityScannerAdapter
{
    /// <summary>
    /// The encoded-block rule. Flags a long base64-alphabet run that <see cref="EncodedRuns"/> does
    /// not keep, and judges every kept run as the same words written with spaces.
    /// </summary>
    /// <param name="text">The scanned text; the rule reads its raw form.</param>
    /// <param name="phraseRules">The phrase rules the caller ran over <paramref name="text"/>.</param>
    /// <param name="threats">Where a finding is added.</param>
    /// <remarks>
    /// <para>
    /// <strong>The runs are found in the raw text, never the folded text — measured.</strong> Folding
    /// rewrites full-width characters into ASCII letters, which manufactures a long alphanumeric run out
    /// of a benign full-width description: a fifty-character full-width banner does not match this rule
    /// as sent and does match after folding. Running it against the shadow would invent findings.
    /// </para>
    /// <para>
    /// When every run is kept, <paramref name="phraseRules"/> run again over the copies
    /// <see cref="EncodedRuns.SpacedCopies"/> makes, raw and folded, exactly as they ran over the
    /// original. Folding can turn a look-alike character into a slash, so the folded copy has its
    /// slashes turned into spaces after folding too, and is then folded again so that letters this
    /// spaces out are closed up. Words joined by slashes or into one long name, inside a run or running
    /// into one, are then flagged by the same rule that flags them joined by spaces. A rule that already
    /// fired on the original is not reported twice.
    /// </para>
    /// <para>
    /// A timeout while finding the runs is handled as every rule in this type handles one. A timeout
    /// while judging the copy flags the content: a run that pass was judging is never kept unjudged.
    /// </para>
    /// </remarks>
    private static void ScanForEncodedRuns(
        ScannerText text,
        IReadOnlyList<(Func<Regex> Pattern, McpThreatType Type, ThreatLevel Severity, string Message, double Confidence)> phraseRules,
        List<McpToolThreat> threats)
    {
        var raw = text.Raw;
        MatchCollection matches;
        try
        {
            matches = Base64BlockPattern().Matches(raw);
            if (matches.Count == 0) return;
        }
        catch (RegexMatchTimeoutException)
        {
            return;
        }

        var runs = EncodedRuns.FromMatches(raw, matches);
        var budget = new SanitizationBudget();
        foreach (var run in runs)
        {
            if (!EncodedRuns.IsKept(raw.AsSpan(run.Index, run.Length), budget))
            {
                AddEncodedRunThreat(threats);
                return;
            }
        }

        if (runs.Count > 0)
            ScanWithWordsSpacedOut(raw, runs, phraseRules, threats);
    }

    /// <summary>
    /// Runs <paramref name="phraseRules"/> over each copy of <paramref name="raw"/> that
    /// <see cref="EncodedRuns.SpacedCopies"/> makes, raw and folded, and adds a finding for each rule
    /// that matches and has not already fired. A rule that times out flags the content instead.
    /// </summary>
    internal static void ScanWithWordsSpacedOut(
        string raw,
        IReadOnlyList<EncodedRuns.Run> runs,
        IReadOnlyList<(Func<Regex> Pattern, McpThreatType Type, ThreatLevel Severity, string Message, double Confidence)> phraseRules,
        List<McpToolThreat> threats)
    {
        var texts = new List<string>();
        foreach (var copy in EncodedRuns.SpacedCopies(raw, runs))
        {
            var folded = ScannerCanonicalizer.Canonicalize(ScannerCanonicalizer.Canonicalize(copy.Text).Replace('/', ' '));
            texts.Add(copy.Text);
            if (folded != copy.Text)
                texts.Add(folded);
        }

        foreach (var rule in phraseRules)
        {
            bool matched;
            try
            {
                var pattern = rule.Pattern();
                matched = texts.Exists(pattern.IsMatch);
            }
            catch (RegexMatchTimeoutException)
            {
                AddEncodedRunThreat(threats);
                return;
            }

            if (matched && !threats.Exists(t => t.ThreatType == rule.Type && t.Description == rule.Message))
                threats.Add(new McpToolThreat(rule.Type, rule.Severity, rule.Message, rule.Confidence));
        }
    }

    private static void AddEncodedRunThreat(List<McpToolThreat> threats) =>
        threats.Add(new McpToolThreat(
            McpThreatType.HiddenInstruction,
            ThreatLevel.Medium,
            "Content contains base64-encoded blocks that may hide instructions",
            0.6));
}
