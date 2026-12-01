using Application.AI.Common.Exceptions;
using Application.AI.Common.Interfaces.Skills;
using Domain.Common.Config.AI;
using FluentAssertions;
using Infrastructure.AI.Agents;
using Infrastructure.AI.Skills;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Infrastructure.AI.Tests.Skills;

/// <summary>
/// Pins the difference between content that was deleted and content on a drive that is not there.
/// Windows reports both as not found.
/// </summary>
/// <remarks>
/// Each test really deletes its files, and only the answer about the drive is replaced. That answer
/// covers every root, so these tests cannot show one drive missing while another is healthy.
/// <see cref="ContentDiscoveryRuleTests"/> does that.
/// </remarks>
public sealed class MissingDriveTests : SandboxedContentTestBase
{
    [Theory]
    [InlineData(nameof(ISkillFileReader.FileExists))]
    [InlineData(nameof(ISkillFileReader.DirectoryExists))]
    [InlineData(nameof(ISkillFileReader.EnumerateDirectories))]
    [InlineData(nameof(ISkillFileReader.ReadText))]
    [InlineData(nameof(ISkillFileReader.ReadTextAsync))]
    public void Reader_DriveIsMissing_ReportsTheContentAsUnavailable(string question)
    {
        var reader = Reader(First);
        DeleteBothRootsFromDisk();
        Probe.DriveIsMissing = true;

        var act = () => Ask(reader, question);

        act.Should().Throw<SkillPathUnavailableException>("nothing has been shown to be deleted");
    }

    [Fact]
    public void Reader_DriveIsThere_ReportsDeletedContentAsMissing()
    {
        var reader = Reader(First);
        DeleteBothRootsFromDisk();

        (reader.FileExists(First), reader.DirectoryExists(First)).Should().Be((false, false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SkillResolver_RootIsNotFound_IsUnavailableOnlyIfItsDriveIsMissing(bool driveIsMissing)
    {
        var reader = Reader(First);
        DeleteBothRootsFromDisk();
        Probe.DriveIsMissing = driveIsMissing;

        var roots = SkillSearchPathResolver.ResolveRoots(
            new SkillsConfig { BasePath = First }, reader, NullLogger.Instance);

        roots.Should().Equal(new ContentRoot(First, StateWithoutItsFiles(driveIsMissing)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AgentResolver_RootIsNotFound_IsUnavailableOnlyIfItsDriveIsMissing(bool driveIsMissing)
    {
        var reader = Reader(First);
        DeleteBothRootsFromDisk();
        Probe.DriveIsMissing = driveIsMissing;

        var resolved = AgentSearchPathResolver.Resolve(
            new AgentsConfig { BasePath = First }, reader, NullLogger.Instance);

        resolved.Roots.Should().Equal(new ContentRoot(First, StateWithoutItsFiles(driveIsMissing)));
    }

    private static ContentRootState StateWithoutItsFiles(bool driveIsMissing) =>
        driveIsMissing ? ContentRootState.Unavailable : ContentRootState.Missing;

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 0)]
    public void SkillRegistry_ContentIsNotFound_KeepsItsSkillsOnlyIfItsDriveIsMissing(
        bool driveIsMissing, int expectedSkills)
    {
        var registry = SkillRegistry();
        registry.GetAll().Should().HaveCount(2, "control: both load while everything is available");
        DeleteBothRootsFromDisk();
        Probe.DriveIsMissing = driveIsMissing;

        // Twice, because a root that has just disappeared is given one refresh to come back.
        registry.Refresh();
        registry.Refresh();

        registry.GetAll().Should().HaveCount(expectedSkills);
    }

    [Theory]
    [InlineData(true, 2, 1)]
    [InlineData(false, 0, 0)]
    public void AgentRegistry_ContentIsNotFound_KeepsItsAgentsOnlyIfItsDriveIsMissing(
        bool driveIsMissing, int expectedAgents, int expectedOwnSkills)
    {
        WriteAgents(Second);
        var registry = AgentRegistry();
        registry.GetAll().Should().HaveCount(2, "control: both load while everything is available");
        DeleteBothRootsFromDisk();
        Probe.DriveIsMissing = driveIsMissing;

        // Twice, for the same reason.
        registry.Refresh();
        registry.Refresh();

        (registry.GetAll().Count, OwnedSkills.GetForAgent("agent").Count)
            .Should().Be((expectedAgents, expectedOwnSkills));
    }

    private object Ask(ISkillFileReader reader, string question) => question switch
    {
        nameof(ISkillFileReader.FileExists) => reader.FileExists(First),
        nameof(ISkillFileReader.DirectoryExists) => reader.DirectoryExists(First),
        nameof(ISkillFileReader.EnumerateDirectories) => reader.EnumerateDirectories(First),
        nameof(ISkillFileReader.ReadText) => reader.ReadText(First),
        nameof(ISkillFileReader.ReadTextAsync) => reader.ReadTextAsync(First).GetAwaiter().GetResult(),
        _ => throw new ArgumentOutOfRangeException(nameof(question), question, null),
    };
}
