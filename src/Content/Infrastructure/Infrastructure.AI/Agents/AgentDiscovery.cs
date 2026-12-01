using Application.AI.Common.Exceptions;
using Application.AI.Common.Interfaces.Skills;
using Infrastructure.AI.Skills;
using Microsoft.Extensions.Logging;

namespace Infrastructure.AI.Agents;

/// <summary>
/// Scans the agent roots for <c>AGENT.md</c> files, and reads each agent together with its own skills.
/// </summary>
/// <remarks>
/// A refusal is contained to the one agent. One planted link must not take down every agent.
/// </remarks>
internal sealed class AgentDiscovery : ContentDiscovery<DiscoveredAgent>
{
    private const string OwnSkillsFolder = "skills";

    private readonly AgentMetadataParser _parser;
    private readonly SkillMetadataParser _skillParser;

    /// <summary>Initializes a new instance of the <see cref="AgentDiscovery"/> class.</summary>
    /// <param name="reader">Sandboxed reader that every question about a path goes through.</param>
    /// <param name="parser">Reads each <c>AGENT.md</c>.</param>
    /// <param name="skillParser">Reads each agent's own <c>SKILL.md</c> files.</param>
    /// <param name="logger">Receives everything that is skipped, refused or kept.</param>
    public AgentDiscovery(
        ISkillFileReader reader, AgentMetadataParser parser, SkillMetadataParser skillParser, ILogger logger)
        : base(reader, logger, "AGENT.md")
    {
        _parser = parser;
        _skillParser = skillParser;
    }

    /// <inheritdoc />
    protected override bool StopsAtRefusal => false;

    /// <inheritdoc />
    /// <remarks>
    /// A single malformed own skill is logged and left out. If the own skills cannot be listed, the agent
    /// counts as unavailable. An empty list would look the same as an agent that has none.
    /// </remarks>
    protected override DiscoveredAgent? Read(string manifest, string directory, string spelledDirectory)
    {
        var definition = _parser.ParseFromFile(manifest, directory);
        if (string.IsNullOrWhiteSpace(definition.Id))
        {
            Logger.LogWarning("Skipping an agent whose id is blank: {Path}", manifest);
            return null;
        }

        var ownSkills = Path.Combine(directory, OwnSkillsFolder);
        var (skills, hadScanErrors) = NestedSkillScanner.Scan(ownSkills, _skillParser, Reader, Logger);
        if (hadScanErrors)
            throw new SkillPathUnavailableException($"The agent's own skills cannot be listed right now: {ownSkills}");

        return new DiscoveredAgent(definition, skills);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Includes the <c>skills</c> folder itself. An agent that had no own skills has no other path that
    /// would show that the folder is now refused.
    /// </remarks>
    protected override IEnumerable<string> OtherPathsTo(DiscoveredAgent item, string spelledDirectory)
    {
        yield return Path.Join(spelledDirectory, OwnSkillsFolder);
        yield return Path.Join(item.Definition.BaseDirectory, OwnSkillsFolder);

        foreach (var skill in item.OwnSkills)
        {
            yield return skill.FilePath;
            yield return Path.Join(
                spelledDirectory,
                OwnSkillsFolder,
                Path.GetFileName(skill.BaseDirectory),
                Path.GetFileName(skill.FilePath));
        }
    }
}
