using Application.AI.Common.Exceptions;
using Application.AI.Common.Interfaces.Skills;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using Domain.Common.Helpers;
using FluentAssertions;
using Infrastructure.AI.Agents;
using Infrastructure.AI.Skills;
using Infrastructure.AI.Tests.Tools;
using Infrastructure.AI.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Infrastructure.AI.Tests.Skills;

/// <summary>
/// Pins the difference between skill content the sandbox cannot check right now and content it knows
/// to be outside its roots. The first affects only itself. The second stops skill discovery.
/// </summary>
/// <remarks>
/// The files are real, and so are the guard and every walker. Only the answers about the paths under
/// test are replaced, so each case behaves the same on every platform and for every account.
/// </remarks>
public sealed class UnavailableSkillContentTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly BlockingProbe _probe = new();
    private readonly AgentOwnedSkillStore _ownedSkills = new();
    private readonly string _first;
    private readonly string _second;

    public UnavailableSkillContentTests()
    {
        var root = new SandboxPathCanonicalizer([_temp.Path]).Roots[0].Location!;
        _first = Path.Combine(root, "first");
        _second = Path.Combine(root, "second");
        Write(_first, "healthy", "SKILL.md");
        Write(_second, "other", "SKILL.md");
    }

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData("")]
    [InlineData("other")]
    [InlineData("other/SKILL.md")]
    public void SkillRegistry_FirstLoadWithAnUnavailablePath_LoadsTheRest(string blocked)
    {
        Block(_second, blocked);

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
        Block(_second, blocked);

        // Twice, because the second refresh can compare only with the first, which missed the content.
        registry.Refresh();
        registry.Refresh();

        registry.GetAll().Select(skill => skill.Id).Should().BeEquivalentTo(
            ["healthy", "other"], "content that cannot be checked has not been shown to be deleted");
    }

    [Fact]
    public void SkillRegistry_LinkToARootBecomesUnavailable_KeepsItsSkills()
    {
        var link = Path.Combine(Path.GetDirectoryName(_first)!, "link");
        _probe.Links[link] = _second;
        var registry = SkillRegistry(_first, link);
        registry.GetAll().Should().HaveCount(2, "control: both load while everything is available");
        _probe.Blocked.Add(link);

        registry.Refresh();

        registry.GetAll().Select(skill => skill.Id).Should().BeEquivalentTo(["healthy", "other"]);
    }

    [Fact]
    public void SkillRegistry_RootIsReplacedByALinkOutOfTheRoots_StopsDiscovery()
    {
        var registry = SkillRegistry();
        registry.GetAll().Should().HaveCount(2, "control: both load before the root is replaced");
        _probe.Links[_second] = Path.Combine(Path.GetDirectoryName(_first)!, "outside");

        var act = () => registry.Refresh();

        act.Should().Throw<SkillPathRefusedException>("the root can be checked, and it now leads elsewhere");
    }

    [SkippableFact]
    public void SkillRegistry_RootIsReplacedByALinkToAnUnlistedLocation_KeepsItsSkills()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows restricts which locations may be contacted.");
        var registry = SkillRegistry();
        registry.GetAll().Should().HaveCount(2, "control: both load before the root is replaced");
        _probe.Links[_second] = @"\\unlisted\share";

        registry.Refresh();
        registry.Refresh();

        registry.GetAll().Select(skill => skill.Id).Should().BeEquivalentTo(
            ["healthy", "other"], "a root that may not be contacted affects only its own skills");
    }

    [Fact]
    public void Resolve_RootIsUnavailable_IsLeftOutOfWhatTheWatcherOpens()
    {
        Block(_second, "");
        var skills = new SkillsConfig { BasePath = _first, AdditionalPaths = [_second] };

        var resolved = SkillSearchPathResolver.Resolve(skills, Reader(_first, _second), NullLogger.Instance);

        resolved.Should().Equal([_first], "a watcher would contact wherever an unchecked path leads");
    }

    [Fact]
    public void SkillRegistry_SkillIsDeleted_IsStillRemoved()
    {
        var registry = SkillRegistry();
        registry.GetAll();
        Directory.Delete(Path.Combine(_second, "other"), recursive: true);

        registry.Refresh();

        registry.GetAll().Select(skill => skill.Id).Should().BeEquivalentTo(["healthy"]);
    }

    [SkippableFact]
    public void SkillRegistry_RootBehindAnUnlistedLocation_LoadsTheOtherRoot()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows restricts which locations may be contacted.");
        _probe.Links[_second] = @"\\unlisted\share";

        SkillRegistry().GetAll().Select(skill => skill.Id).Should().BeEquivalentTo(["healthy"]);
    }

    [SkippableFact]
    public void SkillRegistry_RootThatIsNotAUsablePath_LoadsTheOtherRoot()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows gives one entry several names.");

        SkillRegistry(_first, _second + ":stream").GetAll()
            .Select(skill => skill.Id).Should().BeEquivalentTo(["healthy"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SkillRegistry_LinkOutOfTheRoots_StopsDiscovery(bool targetIsUnavailable)
    {
        var outside = Path.Combine(Path.GetDirectoryName(_first)!, "outside.md");
        _probe.Links[Path.Combine(_second, "other", "SKILL.md")] = outside;
        if (targetIsUnavailable)
            _probe.Blocked.Add(outside);

        var act = () => SkillRegistry().GetAll();

        act.Should().Throw<SkillPathRefusedException>("it is known to lead outside the roots");
    }

    [SkippableFact]
    public void SkillRegistry_LinkToAnUnlistedLocation_StopsDiscovery()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows restricts which locations may be contacted.");
        _probe.Links[Path.Combine(_second, "other", "SKILL.md")] = @"\\unlisted\share\SKILL.md";

        var act = () => SkillRegistry().GetAll();

        act.Should().Throw<SkillPathRefusedException>();
    }

    [SkippableFact]
    public void SkillRegistry_LinkWithAnUnsupportedTarget_StopsDiscovery()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows link targets are read this way.");
        _probe.UnsupportedLinks.Add(Path.Combine(_second, "other", "SKILL.md"));

        var act = () => SkillRegistry().GetAll();

        act.Should().Throw<SkillPathRefusedException>("trying again later cannot make the target safe to follow");
    }

    [Fact]
    public void SkillParser_ManifestIsUnavailable_DoesNotLoadTheSkillWithoutItsLimits()
    {
        Block(_second, "other/SKILL.md");

        var act = () => SkillParser(Reader(_first, _second)).Parse(
            "other", "description", "body", Path.Combine(_second, "other"));

        act.Should().Throw<SkillPathUnavailableException>("the manifest holds the skill's tool limits");
    }

    [Theory]
    [InlineData("agent/skills")]
    [InlineData("agent/skills/own")]
    [InlineData("agent/skills/own/SKILL.md")]
    public void AgentRegistry_FirstLoadWithUnavailableOwnSkills_LeavesOnlyThatAgentOut(string blocked)
    {
        WriteAgents();
        Block(_first, blocked);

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
        WriteAgents();
        var registry = AgentRegistry();
        registry.GetAll().Should().HaveCount(2, "control: both load while everything is available");
        Block(_first, blocked);

        registry.Refresh();
        registry.Refresh();

        (registry.GetAll().Count, _ownedSkills.GetForAgent("agent").Count).Should().Be(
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

    private static void Write(string root, string name, string file) =>
        File.WriteAllText(
            Path.Combine(Directory.CreateDirectory(Path.Combine(root, name)).FullName, file),
            $"---\nid: {name}\nname: {name}\ndescription: A test entry.\n---\nInstructions.\n");

    private void WriteAgents()
    {
        Write(_first, "agent", "AGENT.md");
        Write(_first, "healthy-agent", "AGENT.md");
        Write(Path.Combine(_first, "agent", "skills"), "own", "SKILL.md");
    }

    private void Block(string root, string relativePath) =>
        _probe.Blocked.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(relativePath, root)));

    private GuardedReader Reader(params string[] roots) =>
        new(new SandboxedPathGuard(NullLogger.Instance, roots, probe: _probe));

    private SkillMetadataRegistry SkillRegistry() => SkillRegistry(_first, _second);

    private SkillMetadataRegistry SkillRegistry(string basePath, string additionalPath)
    {
        var reader = Reader(basePath, additionalPath);
        var config = new AIConfig { Skills = new SkillsConfig { BasePath = basePath, AdditionalPaths = [additionalPath] } };
        return new SkillMetadataRegistry(
            NullLogger<SkillMetadataRegistry>.Instance, Monitor(config), SkillParser(reader), reader);
    }

    private AgentMetadataRegistry AgentRegistry()
    {
        var reader = Reader(_first);
        return new AgentMetadataRegistry(
            NullLogger<AgentMetadataRegistry>.Instance,
            Monitor(new AIConfig { Agents = new AgentsConfig { BasePath = _first } }),
            new AgentMetadataParser(
                NullLogger<AgentMetadataParser>.Instance,
                reader,
                TestMcpSecurityScanner.AlwaysSafe(),
                TestMcpSecurityScanner.DefaultConfig()),
            SkillParser(reader),
            reader,
            _ownedSkills);
    }

    private static SkillMetadataParser SkillParser(ISkillFileReader reader) =>
        new(NullLogger<SkillMetadataParser>.Instance,
            reader,
            TestMcpSecurityScanner.AlwaysSafe(),
            TestMcpSecurityScanner.DefaultConfig(),
            TestMcpSecurityScanner.RealEgressValidator());

    private static OptionsMonitorStub Monitor(AIConfig config) => new(new AppConfig { AI = config });

    /// <summary>The real reading rules over a guard whose probe the test controls.</summary>
    private sealed class GuardedReader(SandboxedPathGuard guard) : SandboxedSkillFileReaderBase
    {
        private protected override SandboxedPathGuard CurrentGuard() => guard;

        protected override string OutsideSandboxMessage(string path) => $"Outside the sandbox: {path}";

        protected override void LogSkippedSubdirectory(string subdirectory)
        {
        }
    }

    /// <summary>
    /// Answers from the real disk, except about the paths a test blocks or makes links. Fails rather than
    /// ask the real disk about a network path, so no test can contact a host, even if a check is broken.
    /// </summary>
    private sealed class BlockingProbe : SandboxFileProbe
    {
        public HashSet<string> Blocked { get; } = [];

        public Dictionary<string, string> Links { get; } = [];

        public HashSet<string> UnsupportedLinks { get; } = [];

        protected override FileAttributes ReadAttributes(string path)
        {
            if (Blocked.Contains(path))
                throw new UnauthorizedAccessException();

            if (PathSyntax.IsNetwork(path))
                throw new InvalidOperationException("A network path reached the disk.");

            return Links.ContainsKey(path) || UnsupportedLinks.Contains(path)
                ? FileAttributes.ReparsePoint
                : base.ReadAttributes(path);
        }

        protected override string? ReadLinkTarget(string path)
        {
            if (UnsupportedLinks.Contains(path))
                throw WindowsLinkReader.Unsupported();

            return Links.TryGetValue(path, out var target) ? target : base.ReadLinkTarget(path);
        }
    }

    private sealed class OptionsMonitorStub(AppConfig value) : IOptionsMonitor<AppConfig>
    {
        public AppConfig CurrentValue => value;

        public AppConfig Get(string? name) => value;

        public IDisposable? OnChange(Action<AppConfig, string?> listener) => null;
    }
}
