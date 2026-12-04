using Domain.Common.Helpers;

namespace Infrastructure.AI.Skills;

/// <summary>A folder that a loaded plugin takes its skills from.</summary>
/// <param name="Path">The folder, normalized, to compare with where a skill really is.</param>
/// <param name="SpelledPath">
/// The folder as text only, to compare with how a skill was reached. Nothing is looked up on disk.
/// </param>
/// <param name="PluginName">The plugin that owns every skill in it.</param>
internal sealed record PluginSkillFolder(string Path, string SpelledPath, string PluginName)
{
    /// <summary>Returns a folder in the form that <see cref="SpelledPath"/> is compared in.</summary>
    /// <param name="folder">The folder, absolute.</param>
    public static string Spell(string folder) =>
        PathSyntax.TrimSeparators(PathSyntax.GetFullPathWithoutLookup(folder));
}
