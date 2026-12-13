using Application.AI.Common.Services.Agent;
using FluentAssertions;

namespace Application.AI.Common.Tests.Services.Agent;

/// <summary>
/// Tests for <see cref="DelegationRoster"/> and the <see cref="DelegationRun"/> it opens: an orchestrated
/// run's delegation list, which lasts for that run only.
/// </summary>
public class DelegationRosterTests
{
    [Fact]
    public void Begin_WhileARunIsOpen_Throws()
    {
        // A second run would replace the first one's list, so an inner run could widen what the outer allowed.
        using var outer = DelegationRoster.Begin(["a"]);

        var act = () => DelegationRoster.Begin(["a", "b"]);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Dispose_EndsTheRestriction()
    {
        // The harness optimizer runs one orchestrated task per iteration in one request: the restriction
        // must not outlive its run, or the next run could not open and later work would stay restricted.
        var run = DelegationRoster.Begin(["a"]);

        run.Dispose();

        DelegationRoster.Current.Should().BeNull();
    }

    [Fact]
    public void Begin_AfterThePreviousRunEnded_OpensAFreshRun()
    {
        using (var first = DelegationRoster.Begin(["a"]))
            first.Record(new DelegationOutcome("a", "t", "o", true));

        using var second = DelegationRoster.Begin(["b"]);

        second.Outcomes.Should().BeEmpty();
    }

    [Fact]
    public async Task Current_InsideAwaitedWork_IsTheOpenRun()
    {
        // The tool and the supervisor run deep inside the orchestrator's awaited call; the run must reach them.
        using var run = DelegationRoster.Begin(["a"]);

        var seen = await Task.Run(() => DelegationRoster.Current);

        seen.Should().BeSameAs(run);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Match_BlankTarget_MatchesNothing(string? target)
    {
        // A blank target_agent means "let the supervisor pick by capability", which a restricted run refuses.
        using var run = DelegationRoster.Begin(["research-agent"]);

        run.Match(target).Should().BeNull();
    }

    [Fact]
    public void Match_DifferentCaseAndSpaces_ReturnsTheListedId()
    {
        using var run = DelegationRoster.Begin(["research-agent"]);

        run.Match(" RESEARCH-agent ").Should().Be("research-agent");
    }

    [Fact]
    public void Match_EmptyList_MatchesNothing()
    {
        using var run = DelegationRoster.Begin([]);

        run.Match("research-agent").Should().BeNull();
    }
}
