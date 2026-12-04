using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Infrastructure.AI.Tests.Skills;

/// <summary>
/// Pins what only agents do: each one is kept or removed with its own skills, and a refused root or
/// agent never stops the others.
/// </summary>
public sealed class AgentDiscoveryRuleTests : ContentDiscoveryTestBase
{
    public AgentDiscoveryRuleTests()
    {
        IsAgents = true;
    }

    private string Outside => InTestFolder("outside");

    [Theory]
    [InlineData("skills/own-kept", "kept()")]
    [InlineData("skills/own-kept/SKILL.md", "")]
    [InlineData("skills", "")]
    public void Refresh_OwnSkillOfAKeptAgentNowLeadsOut_RemovesTheAgent(string place, string onceReadable)
    {
        WriteItem(Second, "kept");
        Start(Second);
        Load().Should().Be("kept", "control: the agent loads with its own skill");
        Block(Second, "kept/AGENT.md");
        Refresh().Should().Be("kept", "control: the agent is kept while nothing is refused");

        Probe.Links[InTestFolder("second/kept/" + place)] = Outside;
        (Refresh(), Refresh()).Should().Be(("", ""));

        Probe.Blocked.Clear();
        Refresh().Should().Be(onceReadable, "only a refused folder is left out of the listing");
    }

    [Fact]
    public void Refresh_SkillsFolderOfAKeptAgentWithNoSkillsNowLeadsOut_RemovesTheAgent()
    {
        Write(Second, "kept", "AGENT.md");
        Directory.CreateDirectory(InTestFolder("second/kept/skills"));
        Start(Second);
        Load().Should().Be("kept()", "control: the agent loads with no skills of its own");
        Block(Second, "kept/AGENT.md");
        Refresh().Should().Be("kept()", "control: the agent is kept while nothing is refused");

        Probe.Links[InTestFolder("second/kept/skills")] = Outside;

        (Refresh(), Refresh()).Should().Be(("", ""));
    }

    [Fact]
    public void Refresh_ScanStopsPartway_LeavesOwnSkillsUnchanged()
    {
        var first = WriteItem(InTestFolder("one"), "first");
        var last = WriteItem(InTestFolder("two"), "last");
        Start(InTestFolder("one"), InTestFolder("two"));
        Load().Should().Be("first last", "control: each agent loads with its own skill");
        Write(Path.Combine(first, "skills"), "new", "SKILL.md");

        Probe.Broken.Add(Path.Combine(last, "AGENT.md"));
        FluentActions.Invoking(Refresh).Should().Throw<InvalidOperationException>();
        OwnSkills("first").Should().Be("own-first", "nothing changes until the whole scan has worked");

        Probe.Broken.Clear();
        Load().Should().Be("first(new,own-first) last", "the next read scans again");
    }

    [Fact]
    public void Load_AgentIdIsOnlySpaces_SkipsOnlyThatAgentWithAWarning()
    {
        Write(Second, "blank", "AGENT.md", id: "'  '");
        WriteItem(Second, "other");
        Start(Second);

        Load().Should().Be("other");
        AgentLog.Logged(LogLevel.Warning, Path.Combine(Second, "blank", "AGENT.md")).Should().BeTrue(
            "an operator must be able to see why the agent is missing");
    }

    [Fact]
    public void Refresh_OuterAgentIsRefusedAndARootInsideItCannotBeChecked_KeepsThatRootsAgents()
    {
        var outer = InTestFolder("outer");
        var inner = InTestFolder("outer/agent/inner");
        WriteItem(outer, "agent");
        WriteItem(inner, "nested");
        Start(outer, inner);
        Load().Should().Be("agent nested", "control: both load before anything changes");

        Probe.Links[InTestFolder("outer/agent/AGENT.md")] = Outside;
        Probe.Blocked.Add(inner);
        (Refresh(), Refresh()).Should().Be(("nested", "nested"));

        ChangeSettings(outer);
        Refresh().Should().Be("", "no root leads to the agent now");
    }

    [Fact]
    public void Refresh_OneOfTwoLinksToAPlaceIsRefused_KeepsItsAgentsThroughTheOther()
    {
        var (one, two) = (InTestFolder("one"), InTestFolder("two"));
        WriteItem(InTestFolder("target"), "shared");
        Probe.Links[one] = InTestFolder("target");
        Probe.Links[two] = InTestFolder("target");
        Start(one, two);
        Load().Should().Be("shared", "control: the agent loads before anything changes");

        Probe.Links[one] = Outside;
        Probe.Blocked.Add(two);
        (Refresh(), Refresh()).Should().Be(("shared", "shared"));

        Probe.Blocked.Clear();
        Probe.Links[two] = Outside;
        Refresh().Should().Be("", "both links are refused now");
    }

    [Fact]
    public void FirstLoad_OwnSkillsCannotBeListed_LeavesTheAgentOut()
    {
        WriteItem(Second, "agent");
        WriteItem(Second, "other");
        Start(Second);
        Probe.Unlistable.Add(InTestFolder("second/agent/skills"));

        Load().Should().Be("other");
    }

    [Fact]
    public void Refresh_OwnSkillsCannotBeListed_NeverMixesOldAndNew()
    {
        WriteItem(Second, "agent");
        Start(Second);
        Load().Should().Be("agent", "control: the agent loads with its own skill");

        Write(Second, "agent", "AGENT.md", id: "renamed");
        Probe.Unlistable.Add(InTestFolder("second/agent/skills"));
        (Refresh(), Refresh()).Should().Be(("agent", "agent"));

        Probe.Unlistable.Clear();
        Refresh().Should().Be("renamed(own-agent)", "the new agent and its skills can be read together");
    }

    [Fact]
    public void Refresh_AnotherAgentTakesOverAnId_NeverGetsTheOldAgentsSkills()
    {
        var old = WriteItem(Second, "same", folder: "a");
        Start(Second);
        Load().Should().Be("same(own-a)", "control: the first agent has its own skill");

        Directory.Delete(old, recursive: true);
        WriteItem(Second, "same", folder: "b");
        Probe.Unlistable.Add(InTestFolder("second/b/skills"));
        (Refresh(), Refresh()).Should().Be(("", ""));

        Probe.Unlistable.Clear();
        Refresh().Should().Be("same(own-b)");
    }

    [Fact]
    public void Load_TwoAgentsHaveOneId_UsesOnlyTheFirstOnesSkills()
    {
        WriteItem(InTestFolder("one"), "same", folder: "a");
        WriteItem(InTestFolder("two"), "same", folder: "b");
        Start(InTestFolder("one"), InTestFolder("two"));

        Load().Should().Be("same(own-a)");
    }
}
