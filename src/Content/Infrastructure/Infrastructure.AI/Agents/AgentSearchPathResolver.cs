using Application.AI.Common.Exceptions;
using Application.AI.Common.Interfaces.Skills;
using Domain.Common.Config.AI;
using Infrastructure.AI.Skills;
using Microsoft.Extensions.Logging;

namespace Infrastructure.AI.Agents;

/// <summary>
/// Resolves <see cref="AgentsConfig.AllPaths"/> into the absolute, existing directories agent
/// discovery should actually scan.
/// </summary>
/// <remarks>
/// Extracted from <c>AgentMetadataRegistry.Discover</c> (issue #705) so
/// <see cref="BackgroundServices.AgentManifestWatcherService"/> computes the same set of
/// watch roots the registry scans, rather than two independent implementations of "which
/// folders" silently drifting apart.
/// <para>
/// <b>Asks the sandboxed <see cref="ISkillFileReader"/>, never <see cref="Directory.Exists(string?)"/>
/// directly.</b> A direct question contacts wherever the root leads before that place is known to be
/// allowed, and it says an offline root is missing, which makes the root's agents look deleted.
/// </para>
/// <para>
/// Unlike <c>SkillSearchPathResolver</c>, this contains a root the sandbox refuses. A refusal affects
/// only the agents involved, and the watcher calls this where an exception could end the process.
/// </para>
/// </remarks>
internal static class AgentSearchPathResolver
{
    /// <summary>
    /// Resolves <paramref name="agentsConfig"/>'s configured paths against
    /// <see cref="AppContext.BaseDirectory"/> (relative paths are resolved from the bin folder so
    /// they match where csproj Content Include copies agents at build time, rather than coupling to
    /// the process CWD, which differs between <c>dotnet run</c> and a published deployment) and
    /// says what <paramref name="fileReader"/> knows about each one. A configured path that
    /// does not exist is logged, never treated as an error — a template consumer's unused
    /// <c>AdditionalPaths</c> entry must not break discovery of everything else. A blank entry is
    /// skipped, and a malformed one is logged and skipped.
    /// </summary>
    /// <param name="agentsConfig">The configured agent search paths, or <see langword="null"/>.</param>
    /// <param name="fileReader">Sandboxed reader that decides whether each root may be used.</param>
    /// <param name="logger">Logger for path-resolution diagnostics.</param>
    /// <returns>Every root that can be resolved, in order, and whether it may be scanned.</returns>
    public static AgentSearchPaths Resolve(
        AgentsConfig? agentsConfig, ISkillFileReader fileReader, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(fileReader);

        var paths = agentsConfig?.AllPaths.Where(path => !string.IsNullOrWhiteSpace(path)).ToList() ?? [];
        if (paths.Count == 0)
        {
            logger.LogInformation("No agent paths configured in AppConfig.AI.Agents — skipping agent discovery");
            return new AgentSearchPaths([]);
        }

        var roots = new List<ContentRoot>();
        foreach (var p in paths)
        {
            string abs;
            try
            {
                // SkillContentRoots.Resolve is this repo's one canonical answer to "resolve a
                // configured path" — its own doc comment warns that a second, independently-drifting
                // implementation is exactly the kind of defect that lets a skill/agent discovery root
                // disagree with the sandbox or the bundle-overlap guard built on the same roots
                // (/simplify finding on #705; was duplicated inline here before this fix).
                abs = SkillContentRoots.Resolve(p);
            }
            catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
            {
                // A malformed AdditionalPaths entry must not abort resolution of every other
                // configured path (issue #705 code review) — the same "skip and log, don't fail
                // the host" contract every other entry in this loop already gets.
                logger.LogWarning(ex, "Agent path is malformed, skipping: {Path}", p);
                continue;
            }

            roots.Add(new ContentRoot(abs, Check(abs, fileReader, logger)));
        }

        var searchPaths = new AgentSearchPaths(roots);
        if (searchPaths.Available.Count == 0)
            logger.LogWarning("No valid agent paths found — agent discovery produced no results");

        return searchPaths;
    }

    private static ContentRootState Check(string root, ISkillFileReader fileReader, ILogger logger)
    {
        try
        {
            if (fileReader.DirectoryExists(root))
                return ContentRootState.Available;

            logger.LogWarning("Agent path not found, skipping: {Path}", root);
            return ContentRootState.Missing;
        }
        catch (ArgumentException ex)
        {
            // Counts as missing, not unavailable: its agents get one refresh for a bad setting to be
            // fixed. Any longer, and real deletions might never be recorded.
            logger.LogError(ex,
                "Agent root {Path} contains characters the skill sandbox rejects, so no agents are loaded from it",
                root);
            return ContentRootState.Missing;
        }
        catch (SkillPathRefusedException ex)
        {
            logger.LogError(ex,
                "Agent root {Path} leads outside the skill content roots, so no agents are loaded from it", root);
            return ContentRootState.Refused;
        }
        catch (SkillPathUnavailableException ex)
        {
            logger.LogError(ex,
                "Agent root {Path} cannot be checked right now, so its agents cannot be loaded or refreshed", root);
            return ContentRootState.Unavailable;
        }
    }
}
