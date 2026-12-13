using Application.AI.Common.Services.Agent;
using FluentAssertions;

namespace Application.AI.Common.Tests.Services.Agent;

/// <summary>Tests for <see cref="DelegationRoster"/>, an orchestrated task's per-request delegation list.</summary>
public class DelegationRosterTests
{
    [Fact]
    public void Restrict_Twice_Throws()
    {
        // A second restriction could widen the first; the handler restricts once, before the run.
        var roster = new DelegationRoster();
        roster.Restrict(["a"]);

        var act = () => roster.Restrict(["a", "b"]);

        act.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Match_BlankTarget_MatchesNothing(string? target)
    {
        // A blank target_agent means "let the supervisor pick by capability", which a restricted run refuses.
        var roster = new DelegationRoster();
        roster.Restrict(["research-agent"]);

        roster.Match(target).Should().BeNull();
    }

    [Fact]
    public void Match_IgnoresCaseAndSpaces_AndReturnsTheListedId()
    {
        var roster = new DelegationRoster();
        roster.Restrict(["research-agent"]);

        roster.Match(" RESEARCH-agent ").Should().Be("research-agent");
    }

    [Fact]
    public void Record_WhileUnrestricted_KeepsNothing()
    {
        var roster = new DelegationRoster();

        roster.Record(new DelegationOutcome("a", "t", "o", true));

        roster.Outcomes.Should().BeEmpty();
    }
}
