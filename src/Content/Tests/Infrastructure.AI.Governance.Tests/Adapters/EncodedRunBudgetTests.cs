using Domain.AI.Governance;
using Infrastructure.AI.Governance.Adapters;
using Xunit;

namespace Infrastructure.AI.Governance.Tests.Adapters;

/// <summary>
/// The judging budget shared by <see cref="ResponseInjectionScrubber"/> and
/// <see cref="McpSecurityScannerAdapter"/>: one response judges at most
/// <see cref="SanitizationBudget.JudgingCharacters"/> characters of path-shaped runs, so the cost of
/// judging a large response is bounded. Runs past the budget fall back to the encoded-block rule unjudged:
/// the scrubber removes them and the scanner flags the content.
/// </summary>
public sealed class EncodedRunBudgetTests
{
    /// <summary>A path run both filters keep when it is judged.</summary>
    private const string PathRun = "AI/Orchestration/Magentic/MagenticHitlBridge";

    private static readonly int RunsWithinBudget = SanitizationBudget.JudgingCharacters / PathRun.Length;

    private readonly ResponseInjectionScrubber _scrubber = new();
    private readonly McpSecurityScannerAdapter _scanner = new();

    [Fact]
    public void Sanitize_PathRunsWithinTheBudget_AreAllKept()
    {
        var text = Lines(RunsWithinBudget);

        var result = _scrubber.Sanitize(text, "file_system");

        Assert.False(result.WasSanitized);
        Assert.Equal(text, result.SanitizedContent);
    }

    [Fact]
    public void Sanitize_PathRunPastTheBudget_IsRemovedAndEarlierRunsAreKept()
    {
        var text = Lines(RunsWithinBudget + 1);

        var result = _scrubber.Sanitize(text, "file_system");

        Assert.True(result.WasSanitized);
        Assert.Single(result.Findings);
        Assert.Equal(RunsWithinBudget, Occurrences(result.SanitizedContent, PathRun));
        Assert.StartsWith(Lines(RunsWithinBudget), result.SanitizedContent);
    }

    [Fact]
    public void Scan_PathRunsWithinTheBudget_AreNotFlagged()
    {
        Assert.True(_scanner.ScanContent("listing", Lines(RunsWithinBudget), includeLengthSensitiveRules: true).IsSafe);
    }

    [Fact]
    public void Scan_PathRunPastTheBudget_IsFlagged()
    {
        Assert.False(_scanner.ScanContent("listing", Lines(RunsWithinBudget + 1), includeLengthSensitiveRules: true).IsSafe);
    }

    [Fact]
    public void IsKept_PathRunExactlyFillingTheBudget_IsJudgedAndUsesItUp()
    {
        var budget = BudgetWithRemaining(PathRun.Length);

        Assert.True(EncodedRuns.IsKept(PathRun, budget));
        Assert.Equal(0, budget.RemainingJudgingCharacters);
    }

    [Fact]
    public void IsKept_PathRunOneCharacterOverTheBudget_IsNotKeptAndLeavesTheBudget()
    {
        var budget = BudgetWithRemaining(PathRun.Length - 1);

        Assert.False(EncodedRuns.IsKept(PathRun, budget));
        Assert.Equal(PathRun.Length - 1, budget.RemainingJudgingCharacters);
    }

    [Fact]
    public void IsKept_RunThatIsNotPathShaped_LeavesTheBudgetUntouched()
    {
        var budget = new SanitizationBudget();

        Assert.False(EncodedRuns.IsKept(new string('A', 60), budget));
        Assert.Equal(SanitizationBudget.JudgingCharacters, budget.RemainingJudgingCharacters);
    }

    private static SanitizationBudget BudgetWithRemaining(int remaining)
    {
        var budget = new SanitizationBudget();
        Assert.True(budget.TrySpendJudging(SanitizationBudget.JudgingCharacters - remaining));
        return budget;
    }

    private static string Lines(int count) => string.Join('\n', Enumerable.Repeat(PathRun, count));

    private static int Occurrences(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }
}
