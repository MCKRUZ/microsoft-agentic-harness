using Application.AI.Common.Interfaces;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using FluentAssertions;
using Infrastructure.AI.BackgroundServices;
using Infrastructure.AI.Skills;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests.Skills;

/// <summary>
/// Records what one malformed root setting does. It stops every read, because the reader cannot tell
/// which directories are allowed. Changing that would change what may be read, so it needs its own
/// decision.
/// </summary>
public sealed class MalformedRootSettingTests : SandboxedContentTestBase
{
    private const string Malformed = "not\0valid";

    private readonly AIConfig _config = new();

    private IOptionsMonitor<AppConfig> Settings => Monitor(_config);

    [Fact]
    public void SkillRegistry_SettingIsMalformedOnFirstLoad_LoadsNothing()
    {
        _config.Skills = new SkillsConfig { BasePath = First, AdditionalPaths = [Second, Malformed] };

        SkillRegistry(Settings, Reader()).GetAll().Should().BeEmpty();
    }

    [Fact]
    public void SkillRegistry_SettingBecomesMalformed_KeepsItsSkillsForOneRefresh()
    {
        _config.Skills = new SkillsConfig { BasePath = First, AdditionalPaths = [Second] };
        var registry = SkillRegistry(Settings, Reader());
        var before = registry.GetAll().Count;
        _config.Skills.AdditionalPaths = [Second, Malformed];

        var counts = new[] { before, registry.Refresh().TotalSkillCount, registry.Refresh().TotalSkillCount };

        counts.Should().Equal(2, 2, 0);
    }

    [Fact]
    public void AgentRegistry_SettingBecomesMalformed_KeepsItsAgentsForOneRefresh()
    {
        WriteAgents(Second);
        _config.Agents = AgentSettings();
        var registry = AgentRegistry(Settings, Reader());
        var before = registry.GetAll().Count;
        _config.Agents.AdditionalPaths = [Second, Malformed];

        var counts = new[] { before, registry.Refresh().TotalAgentCount, registry.Refresh().TotalAgentCount };

        counts.Should().Equal(2, 2, 0);
    }

    [Fact]
    public async Task AgentWatcher_SettingIsMalformed_WatchesNothing()
    {
        _config.Agents = AgentSettings(watch: true);
        using (var control = AgentWatcher())
        {
            await control.StartAsync(CancellationToken.None);
            SpinWait.SpinUntil(() => control.WatchedPaths.Count > 0, TimeSpan.FromSeconds(10))
                .Should().BeTrue("control: without the malformed setting, the roots are watched");
            await control.StopAsync(CancellationToken.None);
        }

        _config.Agents.AdditionalPaths = [Second, Malformed];
        using var watcher = AgentWatcher();

        await watcher.StartAsync(CancellationToken.None);
        await Task.Delay(500);

        watcher.WatchedPaths.Should().BeEmpty();
        await watcher.StopAsync(CancellationToken.None);
    }

    private AgentManifestWatcherService AgentWatcher() =>
        new(Settings,
            Mock.Of<IAgentRegistryRefresher>(),
            Reader(),
            new FakeTimeProvider(),
            NullLogger<AgentManifestWatcherService>.Instance);

    [Fact]
    public void DiscoveryRoots_SettingIsMalformed_CannotBeComparedWithTheStagingRoot()
    {
        _config.Skills = new SkillsConfig { BasePath = First, AdditionalPaths = [Malformed] };

        var act = () => SkillContentRoots.Discovery(Settings.CurrentValue).ToList();

        act.Should().Throw<ArgumentException>("bundle staging cannot show that an unknown directory does not overlap");
    }

    private SkillFileReader Reader() => new(Settings, NullLogger<SkillFileReader>.Instance);
}
