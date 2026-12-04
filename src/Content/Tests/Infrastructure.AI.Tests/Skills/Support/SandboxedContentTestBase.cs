using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Interfaces.Plugins;
using Application.AI.Common.Interfaces.Skills;
using Domain.AI.Governance;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using Infrastructure.AI.Agents;
using Infrastructure.AI.Skills;
using Infrastructure.AI.Tests.A2A;
using Infrastructure.AI.Tests.Tools;
using Infrastructure.AI.Tools;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Infrastructure.AI.Tests.Skills;

/// <summary>
/// Two roots of skills and agents, for tests about content the sandbox cannot check or refuses.
/// </summary>
/// <remarks>
/// The files are real, and so are the guard and every walker. Only the answers about the paths under
/// test are replaced, so each case behaves the same on every platform and for every account.
/// </remarks>
public abstract class SandboxedContentTestBase : IDisposable
{
    /// <summary>Text that makes the content scan reject a manifest.</summary>
    private protected const string RejectedText = "REJECTED-BY-THE-SCAN";

    private readonly TempDirectory _temp = new();

    private protected SandboxedContentTestBase()
    {
        var root = new SandboxPathCanonicalizer([_temp.Path]).Roots[0].Location!;
        First = Path.Combine(root, "first");
        Second = Path.Combine(root, "second");
        Write(First, "healthy", "SKILL.md");
        Write(Second, "other", "SKILL.md");
    }

    private protected BlockingProbe Probe { get; } = new();

    private protected AgentOwnedSkillStore OwnedSkills { get; } = new();

    private protected string First { get; }

    private protected string Second { get; }

    /// <summary>Deletes the test's files.</summary>
    public void Dispose() => _temp.Dispose();

    private protected string InTestFolder(string relativePath) =>
        Path.TrimEndingDirectorySeparator(
            Path.Combine(Path.GetDirectoryName(First)!, relativePath.Replace('/', Path.DirectorySeparatorChar)));

    private protected static void Write(string root, string name, string file, string? id = null) =>
        File.WriteAllText(
            Path.Combine(Directory.CreateDirectory(Path.Combine(root, name)).FullName, file),
            $"---\nid: {id ?? name}\nname: {id ?? name}\ndescription: A test entry.\n---\nInstructions.\n");

    /// <summary>
    /// Writes an agent with one skill of its own under <paramref name="root"/>, and one with none
    /// under the first root.
    /// </summary>
    private protected void WriteAgents(string root)
    {
        Write(root, "agent", "AGENT.md");
        Write(Path.Combine(root, "agent", "skills"), "own", "SKILL.md");
        Write(First, "healthy-agent", "AGENT.md");
    }

    private protected void Block(string root, string relativePath) =>
        Probe.Blocked.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(relativePath, root)));

    private protected void DeleteBothRootsFromDisk()
    {
        Directory.Delete(First, recursive: true);
        Directory.Delete(Second, recursive: true);
    }

    private protected GuardedReader Reader(params string[] roots) =>
        new(new SandboxedPathGuard(NullLogger.Instance, roots, probe: Probe), Probe);

    private protected SkillMetadataRegistry SkillRegistry() => SkillRegistry(First, Second);

    private protected SkillMetadataRegistry SkillRegistry(string basePath, string additionalPath)
    {
        var config = new AIConfig { Skills = new SkillsConfig { BasePath = basePath, AdditionalPaths = [additionalPath] } };
        return SkillRegistry(Monitor(config), Reader(basePath, additionalPath));
    }

    private protected static SkillMetadataRegistry SkillRegistry(
        IOptionsMonitor<AppConfig> settings, ISkillFileReader reader, IPluginRegistry? plugins = null) =>
        new(NullLogger<SkillMetadataRegistry>.Instance, settings, SkillParser(reader), reader, plugins);

    private protected AgentMetadataRegistry AgentRegistry() => AgentRegistry(Second);

    private protected AgentMetadataRegistry AgentRegistry(string additionalPath)
    {
        var config = new AIConfig { Agents = new AgentsConfig { BasePath = First, AdditionalPaths = [additionalPath] } };
        return AgentRegistry(Monitor(config), Reader(First, additionalPath));
    }

    private protected AgentMetadataRegistry AgentRegistry(
        IOptionsMonitor<AppConfig> settings,
        ISkillFileReader reader,
        ILogger<AgentMetadataRegistry>? logger = null) =>
        new(logger ?? NullLogger<AgentMetadataRegistry>.Instance,
            settings,
            new AgentMetadataParser(
                NullLogger<AgentMetadataParser>.Instance,
                reader,
                Scanner(),
                ScanSettings()),
            SkillParser(reader),
            reader,
            OwnedSkills);

    private protected AgentsConfig AgentSettings(bool watch = false) => new()
    {
        BasePath = First,
        AdditionalPaths = [Second],
        WatchForChanges = watch,
    };

    private protected static SkillMetadataParser SkillParser(ISkillFileReader reader) =>
        new(NullLogger<SkillMetadataParser>.Instance,
            reader,
            Scanner(),
            ScanSettings(),
            TestMcpSecurityScanner.RealEgressValidator());

    private protected static IOptionsMonitor<AppConfig> Monitor(AIConfig config) =>
        new TestOptionsMonitor<AppConfig>(new AppConfig { AI = config });

    private static IMcpSecurityScanner Scanner()
    {
        var scanner = new Mock<IMcpSecurityScanner>();
        scanner.Setup(s => s.ScanContent(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Returns((string name, string content, bool _) => content.Contains(RejectedText)
                ? new McpToolScanResult(
                    name, false, [new McpToolThreat(McpThreatType.InstructionPoisoning, ThreatLevel.High, "test", 0.9)])
                : McpToolScanResult.Safe(name));
        return scanner.Object;
    }

    private static TestOptionsMonitor<AIConfig> ScanSettings() =>
        new(new AIConfig { Governance = new GovernanceConfig { EnableMcpSecurity = true } });
}
