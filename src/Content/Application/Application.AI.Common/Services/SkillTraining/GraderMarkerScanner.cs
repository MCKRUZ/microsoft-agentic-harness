using System.Text.RegularExpressions;
using Domain.AI.SkillTraining;

namespace Application.AI.Common.Services.SkillTraining;

/// <summary>
/// Keeps the grader's own output away from the patch proposer: finds the shapes our evaluation results
/// serialize to in the text a proposer is about to read (#841).
/// </summary>
/// <remarks>
/// <para>
/// <b>A tripwire, not the defence.</b> The defence is that <see cref="ProposerRolloutView"/> carries no
/// score. This catches the case where a verdict arrives some other way: a runner that serializes its
/// <c>EvalRunReport</c> into a trajectory, or an edit that copies a result into the skill. A hit means a
/// read path is wrong; fix the path rather than editing the lists to make a run go through.
/// </para>
/// <para>
/// <b>Specific on purpose.</b> Trajectories are tool output, so some of it is attacker-influenced, and a
/// refusal triggered by a common string is a lever to abort training runs. The markers are therefore JSON
/// keys distinctive of <c>EvalRunReport</c> (<see cref="VerdictKeys"/>), plus the <c>Hard</c> and <c>Soft</c>
/// pair of <c>RolloutResult</c> only when BOTH appear (<see cref="ScoreKeys"/>): either alone is an
/// ordinary key. Matching tolerates whitespace before the colon and a JSON-escaped quote, written as
/// <c>\"</c> or as <c>\u0022</c> (the .NET default, which recorded tool calls use) under any number of JSON
/// layers, because the likeliest real leak is a report serialized into a JSON trajectory. <c>GraderMarkerScannerTests</c>
/// ties both lists to the real properties, so a rename fails a test instead of silently emptying the
/// tripwire. What it cannot see: a verdict written as prose, YAML, XML (the JUnit report), CSV or a table.
/// </para>
/// <para>
/// <b>Any name style.</b> The lists hold property names, and each serializer picks its own style: the JSON
/// report writes <c>overall_verdict</c>. Case is ignored and one <c>_</c> or <c>-</c> may separate the
/// words. The cost is that <c>failed_count</c> and <c>passed_count</c>, which another tool's JSON may use,
/// count as markers too, as <c>failedCount</c> always has. <c>JsonEvalReporterLeakScanTests</c> checks every
/// field the JSON report really writes: each must be a marker or be listed there as deliberately not one.
/// </para>
/// </remarks>
public static class GraderMarkerScanner
{
    /// <summary>The stable failure code a handler returns when a scan leaves nothing safe to show.</summary>
    public const string EvidenceLeakCode = "skill_training.evidence_leak";

    /// <summary>JSON keys distinctive of <c>EvalRunReport</c>; any one of them is a leak.</summary>
    public static IReadOnlyList<string> VerdictKeys { get; } =
        ["OverallVerdict", "PassedCount", "FailedCount", "WarnedCount", "ErroredCount"];

    /// <summary>
    /// JSON keys of <c>RolloutResult</c>'s two scores; a leak only when both appear in the same text.
    /// </summary>
    public static IReadOnlyList<string> ScoreKeys { get; } = ["Hard", "Soft"];

    private static readonly Regex[] VerdictPatterns = [.. VerdictKeys.Select(KeyPattern)];
    private static readonly Regex[] ScorePatterns = [.. ScoreKeys.Select(KeyPattern)];

    /// <summary>
    /// Scans each labelled text and returns every marker found, in item order. Empty when clean.
    /// </summary>
    /// <param name="items">Labelled texts the proposer is about to read.</param>
    public static IReadOnlyList<GraderLeakFinding> Scan(IEnumerable<(string Source, string? Text)> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        var findings = new List<GraderLeakFinding>();
        foreach (var (source, text) in items)
        {
            if (string.IsNullOrEmpty(text))
                continue;

            for (var i = 0; i < VerdictPatterns.Length; i++)
            {
                var match = VerdictPatterns[i].Match(text);
                if (match.Success)
                    findings.Add(new GraderLeakFinding(source, VerdictKeys[i], match.Index));
            }

            var scoreMatches = ScorePatterns.Select(p => p.Match(text)).ToArray();
            if (scoreMatches.All(m => m.Success))
                findings.Add(new GraderLeakFinding(source, string.Join("+", ScoreKeys), scoreMatches.Min(m => m.Index)));
        }

        return findings;
    }

    /// <summary>
    /// Splits rollouts into the ones safe to show a proposer and the findings for the rest. A rollout
    /// whose trajectory carries a marker is left out of what the proposer reads (the gate still scores
    /// it), so a hostile tool output can remove its own rollout from the proposer's view but cannot
    /// abort the run.
    /// </summary>
    /// <param name="rollouts">The proposer-facing rollouts.</param>
    public static ScreenedRollouts Screen(IReadOnlyList<ProposerRolloutView> rollouts)
    {
        ArgumentNullException.ThrowIfNull(rollouts);

        var clean = new List<ProposerRolloutView>(rollouts.Count);
        var findings = new List<GraderLeakFinding>();
        foreach (var rollout in rollouts)
        {
            var found = Scan([($"rollout:{rollout.ItemId}", rollout.Trajectory)]);
            if (found.Count == 0)
                clean.Add(rollout);
            else
                findings.AddRange(found);
        }

        return new ScreenedRollouts(clean, findings);
    }

    /// <summary>Source and marker for each finding (at most eight), never the scanned text.</summary>
    /// <param name="findings">The findings to describe.</param>
    public static string Describe(IReadOnlyList<GraderLeakFinding> findings) =>
        string.Join("; ", findings.Take(8).Select(f => $"{f.Source} has {f.Marker} at {f.Offset}"));

    private static Regex KeyPattern(string key)
    {
        // One optional separator between the words of the property name: OverallVerdict, overall_verdict, OVERALL-VERDICT.
        var anyStyle = string.Join("[_-]?", Regex.Split(key, "(?<=[a-z])(?=[A-Z])").Select(Regex.Escape));

        // A quote is " or \u0022, with more backslashes for each extra layer of JSON. The opening quote skips those
        // extra ones: matching them there would make a long run of backslashes slow to scan.
        return new(
            $@"(?:""|\\u0022){anyStyle}(?:\\*""|\\+u0022)\s*:",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }
}
