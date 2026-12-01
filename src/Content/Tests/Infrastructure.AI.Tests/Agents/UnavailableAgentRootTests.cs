using Application.AI.Common.Interfaces;
using Domain.Common.Config.AI;
using FluentAssertions;
using Infrastructure.AI.Agents;
using Infrastructure.AI.BackgroundServices;
using Infrastructure.AI.Skills;
using Infrastructure.AI.Tests.Skills;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests.Agents;

/// <summary>
/// Pins what happens to a whole agent root that cannot be checked right now, or that now leads out of
/// the sandbox. Neither may be opened or watched. Only the first keeps the agents it held.
/// </summary>
public sealed class UnavailableAgentRootTests : SandboxedContentTestBase
{
    [Fact]
    public void Resolve_RootIsUnavailable_IsLeftOutAndReported()
    {
        Block(Second, "");

        Resolve().Roots.Should().Equal(Roots(second: ContentRootState.Unavailable));
    }

    [SkippableFact]
    public void Resolve_RootLeadsToAnUnlistedLocation_IsLeftOutAndReportedAsUnavailable()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows restricts which locations may be contacted.");
        Probe.Links[Second] = @"\\unlisted\share";

        Resolve().Roots.Should().Equal(Roots(second: ContentRootState.Unavailable));
    }

    [Fact]
    public void Resolve_RootIsReplacedByALinkOutOfTheRoots_IsReportedAsRefused()
    {
        var reader = Reader(First, Second);
        Probe.Links[Second] = Outside;

        AgentSearchPathResolver.Resolve(AgentSettings(), reader, NullLogger.Instance)
            .Roots.Should().Equal(Roots(second: ContentRootState.Refused));
    }

    [Fact]
    public void Resolve_RootIsRejectedByInputValidation_IsNotReportedAsUnavailable()
    {
        var rejected = Directory.CreateDirectory(Path.Combine(Second, "R;D")).FullName;
        var settings = new AgentsConfig { BasePath = First, AdditionalPaths = [rejected] };

        AgentSearchPathResolver.Resolve(settings, Reader(First, Second), NullLogger.Instance)
            .Roots.Should().Equal(
                [new ContentRoot(First, ContentRootState.Available), new ContentRoot(rejected, ContentRootState.Missing)],
                "it may never be accepted, so its agents get only one refresh before they count as deleted");
    }

    [Fact]
    public void GetAll_RootIsUnavailableOnFirstLoad_LoadsTheOtherRoot()
    {
        WriteAgents(Second);
        Block(Second, "");

        AgentRegistry().GetAll().Select(agent => agent.Id).Should().BeEquivalentTo(["healthy-agent"]);
    }

    [Fact]
    public void Refresh_RootGoesOffline_KeepsItsAgentsAndTheirSkills()
    {
        WriteAgents(Second);
        var registry = AgentRegistry();
        registry.GetAll().Should().HaveCount(2, "control: both load while everything is available");

        // Deleted as well as blocked, because a direct question about an offline folder says it is missing.
        Directory.Delete(Second, recursive: true);
        Block(Second, "");

        // Twice, because the second refresh can compare only with the first, which missed the root.
        registry.Refresh();
        registry.Refresh();

        (registry.GetAll().Count, OwnedSkills.GetForAgent("agent").Count).Should().Be(
            (2, 1), "content that cannot be checked has not been shown to be deleted");
    }

    [Fact]
    public void Refresh_RootIsDeleted_RemovesItsAgentsAndTheirSkills()
    {
        WriteAgents(Second);
        var registry = AgentRegistry();
        registry.GetAll().Should().HaveCount(2, "control: both load while everything is available");
        Directory.Delete(Second, recursive: true);

        // Twice, because a root that has just disappeared is given one refresh to come back.
        registry.Refresh();
        registry.Refresh();

        (registry.GetAll().Count, OwnedSkills.GetForAgent("agent").Count).Should().Be((1, 0));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Refresh_RootNowLeadsOutOfTheRoots_RemovesItsAgentsAtOnce(
        bool rootWasAlreadyALink, bool anotherFolderIsUnavailable)
    {
        WriteAgents(Second);
        var root = Second;
        if (rootWasAlreadyALink)
        {
            // Agents found through a link are recorded where it leads, not under the configured root.
            root = Path.Combine(Path.GetDirectoryName(First)!, "link");
            Probe.Links[root] = Second;
        }

        var registry = AgentRegistry(root);
        registry.GetAll().Should().HaveCount(2, "control: both load before the root leads elsewhere");
        Probe.Links[root] = Outside;
        if (anotherFolderIsUnavailable)
            Block(First, "healthy");

        registry.Refresh();

        var ids = string.Join(',', registry.GetAll().Select(agent => agent.Id));
        (ids, OwnedSkills.GetForAgent("agent").Count).Should().Be(
            ("healthy-agent", 0), "its root can be checked, and it now leads elsewhere");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_RootMayNotBeOpened_WatchesOnlyTheOtherRoot(bool isRefused)
    {
        var reader = Reader(First, Second);
        if (isRefused)
            Probe.Links[Second] = Outside;
        else
            Block(Second, "");
        using var watcher = new AgentManifestWatcherService(
            Monitor(new AIConfig { Agents = AgentSettings(watch: true) }),
            Mock.Of<IAgentRegistryRefresher>(),
            reader,
            new FakeTimeProvider(),
            NullLogger<AgentManifestWatcherService>.Instance);

        await watcher.StartAsync(CancellationToken.None);
        for (var attempt = 0; attempt < 250 && watcher.WatchedPaths.Count == 0; attempt++)
            await Task.Delay(20);

        watcher.WatchedPaths.Should().Equal([First], "a watcher would contact wherever the other root leads");
        await watcher.StopAsync(CancellationToken.None);
    }

    private string Outside => Path.Combine(Path.GetDirectoryName(First)!, "outside");

    private ContentRoot[] Roots(ContentRootState second) =>
        [new(First, ContentRootState.Available), new(Second, second)];

    private AgentSearchPaths Resolve() =>
        AgentSearchPathResolver.Resolve(AgentSettings(), Reader(First, Second), NullLogger.Instance);
}
