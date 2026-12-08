using Application.AI.Common.Exceptions;
using Domain.Common.Config.AI;
using FluentAssertions;
using Infrastructure.AI.Skills;
using Infrastructure.AI.Tests.Tools;
using Infrastructure.AI.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Infrastructure.AI.Tests.Skills;

/// <summary>
/// Pins the difference between skill content the sandbox cannot check right now and content it knows
/// to be outside its roots. The first affects only itself. The second stops skill discovery.
/// </summary>
public sealed class UnavailableSkillContentTests : SandboxedContentTestBase
{
    [Theory]
    [InlineData("")]
    [InlineData("other")]
    [InlineData("other/SKILL.md")]
    public void SkillRegistry_FirstLoadWithAnUnavailablePath_LoadsTheRest(string blocked)
    {
        Block(Second, blocked);

        SkillRegistry().GetAll().Select(skill => skill.Id).Should().BeEquivalentTo(["healthy"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("other")]
    [InlineData("other/SKILL.md")]
    public void SkillRegistry_PathBecomesUnavailable_KeepsItsSkills(string blocked)
    {
        var registry = SkillRegistry();
        registry.GetAll().Should().HaveCount(2, "control: both load while everything is available");
        Block(Second, blocked);

        // Twice, because the second refresh can compare only with the first, which missed the content.
        registry.Refresh();
        registry.Refresh();

        registry.GetAll().Select(skill => skill.Id).Should().BeEquivalentTo(
            ["healthy", "other"], "content that cannot be checked has not been shown to be deleted");
    }

    [Fact]
    public void SkillRegistry_LinkToARootBecomesUnavailable_KeepsItsSkills()
    {
        var link = Path.Combine(Path.GetDirectoryName(First)!, "link");
        Probe.Links[link] = Second;
        var registry = SkillRegistry(First, link);
        registry.GetAll().Should().HaveCount(2, "control: both load while everything is available");
        Probe.Blocked.Add(link);

        registry.Refresh();

        registry.GetAll().Select(skill => skill.Id).Should().BeEquivalentTo(["healthy", "other"]);
    }

    [Fact]
    public void SkillRegistry_RootIsReplacedByALinkOutOfTheRoots_StopsDiscovery()
    {
        var registry = SkillRegistry();
        registry.GetAll().Should().HaveCount(2, "control: both load before the root is replaced");
        Probe.Links[Second] = Path.Combine(Path.GetDirectoryName(First)!, "outside");

        var act = () => registry.Refresh();

        act.Should().Throw<SkillPathRefusedException>("the root can be checked, and it now leads elsewhere");
    }

    [SkippableFact]
    public void SkillRegistry_RootIsReplacedByALinkToAnUnlistedLocation_KeepsItsSkills()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows restricts which locations may be contacted.");
        var registry = SkillRegistry();
        registry.GetAll().Should().HaveCount(2, "control: both load before the root is replaced");
        Probe.Links[Second] = @"\\unlisted\share";

        registry.Refresh();
        registry.Refresh();

        registry.GetAll().Select(skill => skill.Id).Should().BeEquivalentTo(
            ["healthy", "other"], "a root that may not be contacted affects only its own skills");
    }

    [Fact]
    public void Resolve_RootIsUnavailable_IsLeftOutOfWhatTheWatcherOpens()
    {
        Block(Second, "");
        var skills = new SkillsConfig { BasePath = First, AdditionalPaths = [Second] };

        var resolved = SkillSearchPathResolver.Resolve(skills, Reader(First, Second), NullLogger.Instance);

        resolved.Should().Equal([First], "a watcher would contact wherever an unchecked path leads");
    }

    [Fact]
    public void SkillRegistry_SkillIsDeleted_IsStillRemoved()
    {
        var registry = SkillRegistry();
        registry.GetAll();
        Directory.Delete(Path.Combine(Second, "other"), recursive: true);

        registry.Refresh();

        registry.GetAll().Select(skill => skill.Id).Should().BeEquivalentTo(["healthy"]);
    }

    [SkippableFact]
    public void SkillRegistry_RootBehindAnUnlistedLocation_LoadsTheOtherRoot()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows restricts which locations may be contacted.");
        Probe.Links[Second] = @"\\unlisted\share";

        SkillRegistry().GetAll().Select(skill => skill.Id).Should().BeEquivalentTo(["healthy"]);
    }

    [SkippableFact]
    public void SkillRegistry_RootThatIsNotAUsablePath_LoadsTheOtherRoot()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows gives one entry several names.");

        SkillRegistry(First, Second + ":stream").GetAll()
            .Select(skill => skill.Id).Should().BeEquivalentTo(["healthy"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SkillRegistry_LinkOutOfTheRoots_StopsDiscovery(bool targetIsUnavailable)
    {
        var outside = Path.Combine(Path.GetDirectoryName(First)!, "outside.md");
        Probe.Links[Path.Combine(Second, "other", "SKILL.md")] = outside;
        if (targetIsUnavailable)
            Probe.Blocked.Add(outside);

        var act = () => SkillRegistry().GetAll();

        act.Should().Throw<SkillPathRefusedException>("it is known to lead outside the roots");
    }

    [SkippableFact]
    public void SkillRegistry_LinkToAnUnlistedLocation_StopsDiscovery()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows restricts which locations may be contacted.");
        Probe.Links[Path.Combine(Second, "other", "SKILL.md")] = @"\\unlisted\share\SKILL.md";

        var act = () => SkillRegistry().GetAll();

        act.Should().Throw<SkillPathRefusedException>();
    }

    [SkippableFact]
    public void SkillRegistry_LinkWithAnUnsupportedTarget_StopsDiscovery()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows link targets are read this way.");
        Probe.UnsupportedLinks.Add(Path.Combine(Second, "other", "SKILL.md"));

        var act = () => SkillRegistry().GetAll();

        act.Should().Throw<SkillPathRefusedException>("trying again later cannot make the target safe to follow");
    }

    [Fact]
    public void SkillParser_ManifestIsUnavailable_DoesNotLoadTheSkillWithoutItsLimits()
    {
        Block(Second, "other/SKILL.md");

        var act = () => SkillParser(Reader(First, Second)).Parse(
            "other", "description", "body", Path.Combine(Second, "other"));

        act.Should().Throw<SkillPathUnavailableException>("the manifest holds the skill's tool limits");
    }

    [Theory]
    [InlineData("agent/skills")]
    [InlineData("agent/skills/own")]
    [InlineData("agent/skills/own/SKILL.md")]
    public void AgentRegistry_FirstLoadWithUnavailableOwnSkills_LeavesOnlyThatAgentOut(string blocked)
    {
        WriteAgents(First);
        Block(First, blocked);

        AgentRegistry().GetAll().Select(agent => agent.Id).Should().BeEquivalentTo(
            ["healthy-agent"], "without its own skill, the agent would use a global one with the same id");
    }

    [Theory]
    [InlineData("agent")]
    [InlineData("agent/AGENT.md")]
    [InlineData("agent/skills")]
    [InlineData("agent/skills/own")]
    [InlineData("agent/skills/own/SKILL.md")]
    public void AgentRegistry_PathBecomesUnavailable_KeepsTheAgentAndItsSkills(string blocked)
    {
        WriteAgents(First);
        var registry = AgentRegistry();
        registry.GetAll().Should().HaveCount(2, "control: both load while everything is available");
        Block(First, blocked);

        registry.Refresh();
        registry.Refresh();

        (registry.GetAll().Count, OwnedSkills.GetForAgent("agent").Count).Should().Be(
            (2, 1), "content that cannot be checked has not been shown to be deleted");
    }

    [SkippableFact]
    public void Reader_RootWasOfflineAndResolvesElsewhereOnceBack_IsUnavailableRatherThanRefused()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has short names.");
        var disk = new RecordingProbe();
        disk.Offline.Add(@"C:\sandbox\SKILLS~1");
        var reader = new GuardedReader(new SandboxedPathGuard(
            NullLogger.Instance, [@"C:\sandbox\SKILLS~1"], probe: disk));
        disk.Offline.Clear();
        disk.LongNames[@"C:\sandbox\SKILLS~1"] = @"C:\sandbox\Skills folder";

        var act = () => reader.FileExists(@"C:\sandbox\SKILLS~1\SKILL.md");

        act.Should().Throw<SkillPathUnavailableException>(
            "the guard has to be rebuilt before it knows this location");
    }

    [SkippableFact]
    public void Reader_RootWasOfflineAndIsBack_StillRefusesALinkOutOfIt()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The fake disk uses Windows paths.");
        var disk = new RecordingProbe();
        disk.Offline.Add(@"C:\sandbox\skills");
        var reader = new GuardedReader(new SandboxedPathGuard(
            NullLogger.Instance, [@"C:\sandbox\skills"], probe: disk));
        disk.Offline.Clear();
        disk.Links[@"C:\sandbox\skills\SKILL.md"] = @"C:\outside.md";

        var act = () => reader.FileExists(@"C:\sandbox\skills\SKILL.md");

        act.Should().Throw<SkillPathRefusedException>();
    }
}
