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
    public void Sanitize_ChainPiecesSharingABudget_RemovesTheRunPastIt()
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

    [Fact]
    public void Sanitize_ChainWithABudget_HandsThatBudgetToEverySanitizer()
    {
        var first = new RecordingSanitizer(SanitizationCategory.CredentialLeak);
        var second = new RecordingSanitizer(SanitizationCategory.PromptInjection);
        var budget = new SanitizationBudget();

        new CompositeResponseSanitizer(new IResponseSanitizer[] { first, second }).Sanitize("text", "tool", budget);

        Assert.Same(budget, first.Received);
        Assert.Same(budget, second.Received);
    }

    [Fact]
    public void Sanitize_ChainWithoutABudget_HandsEverySanitizerTheSameFreshOne()
    {
        var first = new RecordingSanitizer(SanitizationCategory.CredentialLeak);
        var second = new RecordingSanitizer(SanitizationCategory.PromptInjection);

        new CompositeResponseSanitizer(new IResponseSanitizer[] { first, second }).Sanitize("text", "tool");

        Assert.NotNull(first.Received);
        Assert.Same(first.Received, second.Received);
    }

    private static string Lines(int count) => string.Join('\n', Enumerable.Repeat(PathRun, count));

    /// <summary>Records the budget it receives and changes nothing.</summary>
    private sealed class RecordingSanitizer(SanitizationCategory category) : IResponseSanitizer
    {
        public SanitizationBudget? Received { get; private set; }

        public SanitizationCategory Category => category;

        public SanitizationResult Sanitize(string content, string? toolName = null, SanitizationBudget? budget = null)
        {
            Received = budget;
            return SanitizationResult.Clean(content);
        }
    }
}
