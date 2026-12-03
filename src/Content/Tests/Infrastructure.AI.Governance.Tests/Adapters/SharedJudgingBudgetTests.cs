using Application.AI.Common.Interfaces.Governance;
using Domain.AI.Governance;
using Infrastructure.AI.Governance.Adapters;
using Xunit;

namespace Infrastructure.AI.Governance.Tests.Adapters;

/// <summary>
/// The pieces of one response share one <see cref="SanitizationBudget"/>: the scrubber spends the
/// budget it is handed rather than starting its own, and the composite hands every sanitizer in its
/// chain the same budget it received.
/// </summary>
public sealed class SharedJudgingBudgetTests
{
    /// <summary>A path run the scrubber keeps when it is judged.</summary>
    private const string PathRun = "AI/Orchestration/Magentic/MagenticHitlBridge";

    private static readonly int RunsWithinBudget = SanitizationBudget.JudgingCharacters / PathRun.Length;

    private readonly ResponseInjectionScrubber _scrubber = new();

    [Fact]
    public void Sanitize_WithABudget_SpendsThatBudget()
    {
        var budget = new SanitizationBudget();

        _scrubber.Sanitize(PathRun, "file_system", budget);

        Assert.Equal(SanitizationBudget.JudgingCharacters - PathRun.Length, budget.RemainingJudgingCharacters);
    }

    [Fact]
    public void Sanitize_PiecesSharingABudget_RemovesTheRunPastIt()
    {
        var budget = new SanitizationBudget();
        var firstPiece = Lines(RunsWithinBudget);

        var first = _scrubber.Sanitize(firstPiece, "file_system", budget);
        var second = _scrubber.Sanitize(PathRun, "file_system", budget);

        Assert.Equal(firstPiece, first.SanitizedContent);
        Assert.True(second.WasSanitized);
        Assert.DoesNotContain(PathRun, second.SanitizedContent);
    }

    [Fact]
    public void Sanitize_PiecesWithoutABudget_EachGetAFreshOne()
    {
        var first = _scrubber.Sanitize(Lines(RunsWithinBudget), "file_system");
        var second = _scrubber.Sanitize(PathRun, "file_system");

        Assert.False(first.WasSanitized);
        Assert.False(second.WasSanitized);
    }

    [Fact]
    public void Composite_PiecesSharingABudget_RemovesTheRunPastIt()
    {
        var composite = new CompositeResponseSanitizer(new IResponseSanitizer[]
        {
            new CredentialRedactor(),
            new ResponseInjectionScrubber(),
        });
        var budget = new SanitizationBudget();

        var first = composite.Sanitize(Lines(RunsWithinBudget), "file_system", budget);
        var second = composite.Sanitize(PathRun, "file_system", budget);

        Assert.False(first.WasSanitized);
        Assert.True(second.WasSanitized);
        Assert.DoesNotContain(PathRun, second.SanitizedContent);
    }

    private static string Lines(int count) => string.Join('\n', Enumerable.Repeat(PathRun, count));
}
