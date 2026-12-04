using Application.AI.Common.Exceptions;
using Application.AI.Common.Interfaces.Skills;
using Domain.Common.Config.AI;
using Microsoft.Extensions.Logging;

namespace Infrastructure.AI.Skills;

/// <summary>
/// Resolves <see cref="SkillsConfig.AllPaths"/> into the absolute, existing directories skill
/// discovery should actually scan.
/// </summary>
/// <remarks>
/// Extracted from <c>SkillMetadataRegistry.Discover</c> (issue #709, mirroring
/// <c>Agents.AgentSearchPathResolver</c> from issue #705) so
/// <see cref="BackgroundServices.SkillManifestWatcherService"/> computes the same set of watch
/// roots the registry scans, rather than two independent implementations of "which folders"
/// silently drifting apart.
/// <para>
/// <b>Deliberately routes existence checks through <see cref="ISkillFileReader"/>, not raw
/// <see cref="Directory.Exists(string)"/>.</b> Skill discovery has always been sandboxed (issue
/// #247): every filesystem check confines the walk to the configured skill roots so it cannot be
/// led outside them. <c>AgentSearchPathResolver</c> asks the same way, but contains a root the
/// sandbox refuses. Here, a refusal propagates and stops discovery.
/// </para>
/// </remarks>
internal static class SkillSearchPathResolver
{
    /// <summary>
    /// Resolves <paramref name="skillsConfig"/>'s configured paths against
    /// <see cref="AppContext.BaseDirectory"/> (via <see cref="SkillContentRoots.Resolve(string)"/> —
    /// this repo's one canonical answer to "resolve a configured path," so this resolver cannot
    /// independently drift from the sandbox or the bundle-overlap guard built on the same roots) and
    /// filters to directories that actually exist, checked through <paramref name="fileReader"/> so
    /// the sandbox boundary is preserved. A configured path that does not exist is logged and
    /// skipped, never treated as an error — a template consumer's unused <c>AdditionalPaths</c> entry
    /// must not break discovery of everything else. Only these directories may be opened or watched. Even
    /// opening another root could contact wherever it leads.
    /// </summary>
    /// <param name="skillsConfig">The configured skill search paths, or <see langword="null"/>.</param>
    /// <param name="fileReader">Sandboxed reader used for the existence check (issue #247).</param>
    /// <param name="logger">Logger for path-resolution diagnostics.</param>
    /// <returns>The absolute, existing directories to scan. Empty when none are configured or none exist.</returns>
    public static IReadOnlyList<string> Resolve(
        SkillsConfig? skillsConfig, ISkillFileReader fileReader, ILogger logger) =>
        ContentRoot.AvailablePaths(ResolveRoots(skillsConfig, fileReader, logger));

    /// <summary>
    /// Returns every root that can be resolved, in order, and whether it may be scanned. A caller that
    /// keeps track of skills needs them all, because what it may keep depends on why a root cannot be
    /// used. A blank entry is skipped, and a malformed one is logged and skipped.
    /// </summary>
    /// <param name="skillsConfig">As for <see cref="Resolve"/>.</param>
    /// <param name="fileReader">As for <see cref="Resolve"/>.</param>
    /// <param name="logger">As for <see cref="Resolve"/>.</param>
    /// <exception cref="SkillPathRefusedException">A root leads outside the sandbox.</exception>
    public static IReadOnlyList<ContentRoot> ResolveRoots(
        SkillsConfig? skillsConfig, ISkillFileReader fileReader, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(fileReader);

        var paths = skillsConfig?.AllPaths.Where(path => !string.IsNullOrWhiteSpace(path)).ToList() ?? [];
        if (paths.Count == 0)
        {
            logger.LogInformation("No skill paths configured in AppConfig.AI.Skills — skipping skill discovery");
            return [];
        }

        var roots = new List<ContentRoot>();
        foreach (var p in paths)
        {
            string abs;
            try
            {
                abs = SkillContentRoots.Resolve(p);
            }
            catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
            {
                // A malformed AdditionalPaths entry must not abort resolution of every other
                // configured path (mirrors the fix already shipped for AgentSearchPathResolver on
                // #705) — the same "skip and log, don't fail the host" contract every other entry in
                // this loop already gets.
                logger.LogWarning(ex, "Skill path is malformed, skipping: {Path}", p);
                continue;
            }

            roots.Add(new ContentRoot(abs, Check(abs, fileReader, logger)));
        }

        if (ContentRoot.AvailablePaths(roots).Count == 0)
            logger.LogWarning("No valid skill paths found — skill discovery produced no results");

        return roots;
    }

    // A SkillPathRefusedException is not caught, so it stops discovery.
    private static ContentRootState Check(string root, ISkillFileReader fileReader, ILogger logger)
    {
        try
        {
            if (fileReader.DirectoryExists(root))
                return ContentRootState.Available;

            logger.LogWarning("Skill path not found, skipping: {Path}", root);
            return ContentRootState.Missing;
        }
        catch (ArgumentException ex)
        {
            // The sandbox's input validation rejects the path (shell metacharacters such as "R;D",
            // or traversal sequences). Skip this root rather than end discovery of the others (#831).
            // An error, not a warning: no skills at all are loaded from a root configured this way.
            // Counts as missing, not unavailable: its skills get one refresh for a bad setting to be
            // fixed. Any longer, and real deletions might never be recorded.
            logger.LogError(ex,
                "Skill root {Path} contains characters the skill sandbox rejects, so no skills are loaded from it",
                root);
            return ContentRootState.Missing;
        }
        catch (SkillPathUnavailableException ex)
        {
            logger.LogError(ex,
                "Skill root {Path} cannot be checked right now, so its skills cannot be loaded or refreshed",
                root);
            return ContentRootState.Unavailable;
        }
    }
}
