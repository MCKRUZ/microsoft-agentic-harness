using Application.AI.Common.Exceptions;
using Application.AI.Common.Interfaces.Plugins;
using Domain.Common.Config.AI;
using Infrastructure.AI.Agents;
using Infrastructure.AI.Skills;

namespace Infrastructure.AI.Tests.Skills;

/// <summary>
/// Asks the skill registry or the agent registry the same questions, so one test can prove a rule for
/// both. Each agent it writes has one skill of its own, which must come and go with it.
/// </summary>
public abstract class ContentDiscoveryTestBase : SandboxedContentTestBase
{
    /// <summary>What a question returns when a refused skill stops discovery.</summary>
    private protected const string Stopped = "stopped";

    private readonly HashSet<string> _written = [];
    private SkillMetadataRegistry? _skills;
    private AgentMetadataRegistry? _agents;

    private protected ContentDiscoveryTestBase()
    {
    }

    private protected bool IsAgents { get; set; }

    private protected AIConfig Settings { get; } = new();

    private protected SkillMetadataRegistry Skills =>
        _skills ?? throw new InvalidOperationException("The test started the agent registry.");

    private protected string Manifest => IsAgents ? "AGENT.md" : "SKILL.md";

    private protected string InTestFolder(string relativePath) =>
        Path.TrimEndingDirectorySeparator(
            Path.Combine(Path.GetDirectoryName(First)!, relativePath.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>
    /// Writes a skill, or an agent with one skill of its own, and returns its folder. The folder has
    /// the same name unless <paramref name="folder"/> says otherwise.
    /// </summary>
    private protected string WriteItem(string parent, string id, string? folder = null)
    {
        folder ??= id;
        _written.Add(id);
        Write(parent, folder, Manifest, id);
        if (IsAgents)
            Write(Path.Combine(parent, folder, "skills"), "own-" + folder, "SKILL.md");

        return Path.Combine(parent, folder);
    }

    /// <summary>Starts a registry over the roots, which its reader also allows.</summary>
    private protected GuardedReader Start(params string[] roots) => Start(null, roots);

    private protected GuardedReader Start(IPluginRegistry? plugins, string[] roots)
    {
        var reader = Reader(roots);
        ChangeSettings(roots);
        if (IsAgents)
            _agents = AgentRegistry(Monitor(Settings), reader);
        else
            _skills = SkillRegistry(Monitor(Settings), reader, plugins);

        return reader;
    }

    /// <summary>Changes which roots the registry scans, but not what its reader allows.</summary>
    private protected void ChangeSettings(params string[] roots)
    {
        if (IsAgents)
            Settings.Agents = new AgentsConfig { AdditionalPaths = roots };
        else
            Settings.Skills = new SkillsConfig { AdditionalPaths = roots };
    }

    /// <summary>
    /// Returns the ids in order, separated by spaces. Marks an agent without its own skill, and any
    /// skill left behind by an agent that is gone.
    /// </summary>
    private protected string Load()
    {
        try
        {
            return IsAgents
                ? Describe(_agents!.GetAll().Select(agent => agent.Id))
                : string.Join(' ', Skills.GetAll().Select(skill => skill.Id).Order());
        }
        catch (SkillPathRefusedException)
        {
            return Stopped;
        }
    }

    /// <summary>Returns the folder the registry loaded an item from.</summary>
    private protected string? FolderOf(string id) =>
        IsAgents ? _agents!.TryGet(id)?.BaseDirectory : Skills.TryGet(id)?.BaseDirectory;

    /// <summary>Refreshes the registry, then returns what it holds.</summary>
    private protected string Refresh()
    {
        try
        {
            if (IsAgents)
                _agents!.Refresh();
            else
                Skills.Refresh();
        }
        catch (SkillPathRefusedException)
        {
            return Stopped;
        }

        return Load();
    }

    private string Describe(IEnumerable<string> agentIds)
    {
        var ids = agentIds.ToHashSet();
        var agents = ids.Select(id => OwnSkills(id) == "own-" + id ? id : $"{id}({OwnSkills(id)})");
        var leftBehind = _written.Except(ids).Where(id => OwnSkills(id) != "").Select(id => "left behind:" + id);
        return string.Join(' ', agents.Concat(leftBehind).Order());
    }

    private protected string OwnSkills(string agentId) =>
        string.Join(',', OwnedSkills.GetForAgent(agentId).Select(skill => skill.Id).Order());
}
