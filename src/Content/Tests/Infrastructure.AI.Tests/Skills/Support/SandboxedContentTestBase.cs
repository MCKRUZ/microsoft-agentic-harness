using Application.AI.Common.Interfaces.Skills;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using Infrastructure.AI.Agents;
using Infrastructure.AI.Skills;
using Infrastructure.AI.Tests.Tools;
using Infrastructure.AI.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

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

    private protected static void Write(string root, string name, string file) =>
        File.WriteAllText(
            Path.Combine(Directory.CreateDirectory(Path.Combine(root, name)).FullName, file),
            $"---\nid: {name}\nname: {name}\ndescription: A test entry.\n---\nInstructions.\n");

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
        new(new SandboxedPathGuard(NullLogger.Instance, roots, probe: Probe));

    private protected SkillMetadataRegistry SkillRegistry() => SkillRegistry(First, Second);

    private protected SkillMetadataRegistry SkillRegistry(string basePath, string additionalPath)
    {
        var reader = Reader(basePath, additionalPath);
        var config = new AIConfig { Skills = new SkillsConfig { BasePath = basePath, AdditionalPaths = [additionalPath] } };
        return new SkillMetadataRegistry(
            NullLogger<SkillMetadataRegistry>.Instance, Monitor(config), SkillParser(reader), reader);
    }

    private protected AgentMetadataRegistry AgentRegistry() => AgentRegistry(Second);

    private protected AgentMetadataRegistry AgentRegistry(string additionalPath)
    {
        var reader = Reader(First, additionalPath);
        return new AgentMetadataRegistry(
            NullLogger<AgentMetadataRegistry>.Instance,
            Monitor(new AIConfig { Agents = new AgentsConfig { BasePath = First, AdditionalPaths = [additionalPath] } }),
            new AgentMetadataParser(
                NullLogger<AgentMetadataParser>.Instance,
                reader,
                TestMcpSecurityScanner.AlwaysSafe(),
                TestMcpSecurityScanner.DefaultConfig()),
            SkillParser(reader),
            reader,
            OwnedSkills);
    }

    private protected AgentsConfig AgentSettings(bool watch = false) => new()
    {
        BasePath = First,
        AdditionalPaths = [Second],
        WatchForChanges = watch,
    };

    private protected static SkillMetadataParser SkillParser(ISkillFileReader reader) =>
        new(NullLogger<SkillMetadataParser>.Instance,
            reader,
            TestMcpSecurityScanner.AlwaysSafe(),
            TestMcpSecurityScanner.DefaultConfig(),
            TestMcpSecurityScanner.RealEgressValidator());

    private protected static IOptionsMonitor<AppConfig> Monitor(AIConfig config) =>
        new OptionsMonitorStub(new AppConfig { AI = config });

    private sealed class OptionsMonitorStub(AppConfig value) : IOptionsMonitor<AppConfig>
    {
        public AppConfig CurrentValue => value;

        public AppConfig Get(string? name) => value;

        public IDisposable? OnChange(Action<AppConfig, string?> listener) => null;
    }
}
