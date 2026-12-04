using Domain.AI.Governance;
using FluentAssertions;
using Xunit;

namespace Domain.AI.Tests.Governance;

/// <summary>
/// Tests for <see cref="SanitizationBudget"/>: it spends only what fits in the allowance, and it can
/// only ever go down.
/// </summary>
public sealed class SanitizationBudgetTests
{
    [Fact]
    public void New_StartsWithTheFullAllowance()
    {
        new SanitizationBudget().RemainingJudgingCharacters.Should().Be(SanitizationBudget.JudgingCharacters);
    }

    [Fact]
    public void TrySpendJudging_AmountThatFits_SpendsIt()
    {
        var budget = new SanitizationBudget();

        budget.TrySpendJudging(100).Should().BeTrue();
        budget.RemainingJudgingCharacters.Should().Be(SanitizationBudget.JudgingCharacters - 100);
    }

    [Fact]
    public void TrySpendJudging_ExactlyTheRemainder_SpendsItAll()
    {
        var budget = new SanitizationBudget();

        budget.TrySpendJudging(SanitizationBudget.JudgingCharacters).Should().BeTrue();
        budget.RemainingJudgingCharacters.Should().Be(0);
    }

    [Fact]
    public void TrySpendJudging_MoreThanTheRemainder_SpendsNothing()
    {
        var budget = new SanitizationBudget();

        budget.TrySpendJudging(SanitizationBudget.JudgingCharacters + 1).Should().BeFalse();
        budget.RemainingJudgingCharacters.Should().Be(SanitizationBudget.JudgingCharacters);
    }

    [Fact]
    public void TrySpendJudging_NegativeAmount_Throws()
    {
        var budget = new SanitizationBudget();

        var act = () => budget.TrySpendJudging(-1);

        act.Should().Throw<ArgumentOutOfRangeException>();
        budget.RemainingJudgingCharacters.Should().Be(SanitizationBudget.JudgingCharacters);
    }
}
