using Application.AI.Common.Interfaces.Skills;
using Domain.Common.Helpers;
using Microsoft.Extensions.Logging;

namespace Infrastructure.AI.Skills;

/// <summary>
/// Scans the skill roots for <c>SKILL.md</c> files, and works out which plugin owns each skill.
/// </summary>
/// <remarks>
/// <para>
/// A refusal stops the whole scan. Reporting "no skills here" instead would look the same as an empty
/// folder, so a misconfigured host would start agents without their skills.
/// </para>
/// <para>
/// A plugin's limits come from its label. So a skill that cannot be checked right now is kept only if it
/// would still get the same label, even if that is none. Use one instance for each scan, so that every
/// label comes from the same list of plugins.
/// </para>
/// </remarks>
internal sealed class SkillDiscovery : ContentDiscovery<DiscoveredSkill>
{
    private readonly SkillMetadataParser _parser;
    private readonly IReadOnlyList<PluginSkillFolder> _pluginFolders;

    /// <summary>Initializes a new instance of the <see cref="SkillDiscovery"/> class.</summary>
    /// <param name="reader">Sandboxed reader that every question about a path goes through.</param>
    /// <param name="parser">Reads each <c>SKILL.md</c>.</param>
    /// <param name="pluginFolders">The skill folders of every loaded plugin.</param>
    /// <param name="logger">Receives everything that is skipped, refused or kept.</param>
    public SkillDiscovery(
        ISkillFileReader reader,
        SkillMetadataParser parser,
        IReadOnlyList<PluginSkillFolder> pluginFolders,
        ILogger logger)
        : base(reader, logger, "SKILL.md")
    {
        _parser = parser;
        _pluginFolders = pluginFolders;
    }

    /// <inheritdoc />
    protected override bool StopsAtRefusal => true;

    /// <inheritdoc />
    protected override DiscoveredSkill? Read(string manifest, string directory, string spelledDirectory)
    {
        var realFolder = PathScope.Normalize(directory);
        var definition = _parser.ParseFromFile(
            manifest, directory, FindOwningPlugin(realFolder, spelledDirectory));
        return string.IsNullOrEmpty(definition.Id) ? null : new DiscoveredSkill(definition, realFolder);
    }

    /// <inheritdoc />
    protected override IEnumerable<string> PathsTo(DiscoveredSkill item, string spelledDirectory) =>
        [item.Definition.FilePath];

    /// <inheritdoc />
    protected override bool IsCurrent(DiscoveredSkill item, string spelledDirectory) =>
        FindOwningPlugin(item.RealFolder, spelledDirectory) == item.Definition.PluginSource;

    /// <summary>
    /// Returns the name of the loaded plugin that owns a skill, or <see langword="null"/> when the skill
    /// is built-in. Where the skill really is decides. How it was reached is tried only when that finds
    /// no plugin: a plugin reached through a link has its real folder somewhere else, and its skills must
    /// still get its limits. So this can add a missing label, but never replace one.
    /// </summary>
    private string? FindOwningPlugin(string realFolder, string spelledFolder) =>
        FindLongestMatch(realFolder, plugin => plugin.Path)
        ?? FindLongestMatch(PluginSkillFolder.Spell(spelledFolder), plugin => plugin.SpelledPath);

    // A plugin owns a folder that is one of its skill folders, or is inside one. The longest match wins,
    // so nested plugin folders are attributed correctly.
    private string? FindLongestMatch(string folder, Func<PluginSkillFolder, string> pathOf) =>
        _pluginFolders
            .Where(plugin => PathScope.IsSameOrUnderNormalized(folder, pathOf(plugin)))
            .MaxBy(plugin => pathOf(plugin).Length)
            ?.PluginName;
}
