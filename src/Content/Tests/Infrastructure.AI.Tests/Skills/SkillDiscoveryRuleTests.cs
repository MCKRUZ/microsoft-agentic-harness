using Application.AI.Common.Exceptions;
using Application.AI.Common.Interfaces.Plugins;
using Domain.Common.Config.AI.Plugins;
using FluentAssertions;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests.Skills;

/// <summary>
/// Pins what only skills do: a refused skill stops discovery, and each skill keeps the limits of the
/// plugin it came from.
/// </summary>
public sealed class SkillDiscoveryRuleTests : ContentDiscoveryTestBase
{
    private const string NoPlugin = "none";

    private readonly List<LoadedPlugin> _plugins = [];

    [Fact]
    public void Refresh_SkillIsRefused_ReadsAreRefusedUntilItIsFixed()
    {
        var item = WriteItem(Second, "item");
        Start(Second);
        Load().Should().Be("item other", "control: both load before anything changes");
        var version = Skills.Version;

        Probe.Links[Path.Combine(item, "SKILL.md")] = InTestFolder("outside");
        (Refresh(), Load()).Should().Be((Stopped, Stopped));
        Skills.Invoking(skills => skills.TryGet("item")).Should().Throw<SkillPathRefusedException>();

        Probe.Links.Clear();
        Load().Should().Be("item other", "the next read tries again");
        Skills.Version.Should().BeGreaterThan(version);
    }

    [Fact]
    public void Refresh_SkillIsRefused_AdvancesTheVersion()
    {
        var item = WriteItem(Second, "item");
        Start(Second);
        Load();
        var version = Skills.Version;

        Probe.Links[Path.Combine(item, "SKILL.md")] = InTestFolder("outside");
        Refresh().Should().Be(Stopped);

        Skills.Version.Should().BeGreaterThan(version, "other caches must ask again and be refused too");
    }

    [Fact]
    public void Refresh_ScanStopsPartway_LeavesTheSearchedPathsUnchanged()
    {
        var item = WriteItem(Second, "item");
        Start(First, Second);
        Load();
        Skills.SearchedPaths.Should().Equal([First, Second], "control: both were searched");

        ChangeSettings(Second);
        Probe.Links[Path.Combine(item, "SKILL.md")] = InTestFolder("outside");
        Refresh().Should().Be(Stopped);

        Skills.SearchedPaths.Should().Equal(First, Second);
    }

    [Theory]
    [InlineData("link", "link")]
    [InlineData("link", "link/plugin")]
    public void Load_PluginIsReachedThroughALink_HasThePluginsLimits(string link, string plugin)
    {
        Probe.Links[InTestFolder(link)] = InTestFolder("real");
        WriteItem(InTestFolder(plugin.Replace("link", "real")), "item");
        AddPlugin("one", InTestFolder(plugin));
        Start(Plugins(), [InTestFolder(plugin), Second]);

        (PluginOf("item"), PluginOf("other")).Should().Be(("one", NoPlugin));
    }

    // The reader resolves the folder it lists, but not the names in it. So a link to a folder of skills
    // gives their real paths, while a link to one skill is still inside the first plugin.
    [Theory]
    [InlineData("skills", "two")]
    [InlineData("skills/item", "one")]
    public void Load_PluginLeadsIntoAnotherPlugin_KeepsTheLimitsItHadBefore(string target, string expected)
    {
        var (one, two) = (InTestFolder("one"), InTestFolder("two"));
        WriteItem(Path.Combine(two, "skills"), "item");
        Probe.Links[Directory.CreateDirectory(Path.Combine(one, "into")).FullName] = Path.Combine(two, target);
        AddPlugin("one", one);
        AddPlugin("two", two);
        Start(Plugins(), [one, two]);

        PluginOf("item").Should().Be(expected);
    }

    [Theory]
    [InlineData("", "one")]
    [InlineData("one", "")]
    [InlineData("one", "two")]
    public void Refresh_KeptSkillWouldNowBelongToAnotherPlugin_RemovesIt(string before, string after)
    {
        var item = WriteItem(Second, "item");
        SetOnlyPlugin(before, Second);
        Start(Plugins(), [Second]);
        Load().Should().Be("item other", "control: both load before anything changes");

        Probe.Blocked.Add(item);
        Refresh().Should().Be("item other", "control: the skill is kept while its plugin is the same");

        SetOnlyPlugin(after, Second);
        (Refresh(), Refresh()).Should().Be(("other", "other"));
    }

    [Fact]
    public void Refresh_KeptSkillHasAPluginSkillsId_IsNotReplacedByIt()
    {
        var item = WriteItem(Second, "same", folder: "built-in");
        WriteItem(InTestFolder("plugin"), "same", folder: "item");
        AddPlugin("one", InTestFolder("plugin"));
        Start(Plugins(), [Second, InTestFolder("plugin")]);
        Load();
        PluginOf("same").Should().Be(NoPlugin, "control: the built-in one wins");

        Probe.Blocked.Add(item);
        Refresh();
        Refresh();

        (FolderOf("same"), PluginOf("same")).Should().Be((item, NoPlugin));
    }

    private string PluginOf(string id) => Skills.TryGet(id)!.PluginSource ?? NoPlugin;

    private IPluginRegistry Plugins()
    {
        var registry = new Mock<IPluginRegistry>();
        registry.Setup(r => r.GetLoadedPlugins()).Returns(() => [.. _plugins]);
        return registry.Object;
    }

    private void SetOnlyPlugin(string name, string folder)
    {
        _plugins.Clear();
        if (name != "")
            AddPlugin(name, folder);
    }

    private void AddPlugin(string name, string folder) =>
        _plugins.Add(new LoadedPlugin(
            name,
            "1.0",
            folder,
            new PluginManifest(),
            PluginLoadStatus.Loaded,
            [folder],
            [],
            new PluginDeclaration { Name = name }));
}
