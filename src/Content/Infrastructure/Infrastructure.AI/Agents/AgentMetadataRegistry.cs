using Application.AI.Common.Exceptions;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Skills;
using Domain.AI.Agents;
using Domain.Common.Config;
using Domain.Common.Helpers;
using Infrastructure.AI.Skills;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Infrastructure.AI.Agents;

/// <summary>
/// Discovers and caches <see cref="AgentDefinition"/>s by scanning filesystem directories for
/// <c>AGENT.md</c> files. Search paths are taken from <c>AppConfig.AI.Agents</c> and walked up to
/// <see cref="MaxSearchDepth"/> levels deep; a directory containing an <c>AGENT.md</c> is treated
/// as an agent root and is not recursed into further.
/// </summary>
/// <remarks>
/// Mirrors the behaviour of <c>SkillMetadataRegistry</c> so agent and skill discovery share an
/// identical operational model: lazy first-load, dictionary-backed cache keyed by id, and
/// best-effort parsing that logs but does not fail the host when a manifest is malformed.
/// Also implements <see cref="IAgentRegistryRefresher"/> (issue #705): the cache can be invalidated
/// or eagerly rebuilt after the initial load, by <c>AgentManifestWatcherService</c>
/// reacting to filesystem changes or by an operator-triggered refresh command.
/// <para>
/// <b>The walk and the manifest read are sandboxed (#822).</b> The probe, the directory walk and the read all
/// go through <see cref="ISkillFileReader"/>, so a link planted in a root cannot lead discovery to an
/// <c>AGENT.md</c> elsewhere on disk, and a manifest is size-capped. An agent reachable only through a link
/// leaving the roots is therefore not discovered; configure the target as an additional path.
/// </para>
/// <para>
/// <b>A refusal is contained to the one agent</b> (an <c>AGENT.md</c>, or an agent's own <c>skills/</c>
/// directory, that resolves outside the roots): that agent is not registered and the refusal is logged at
/// error level. This deliberately differs from <c>SkillMetadataRegistry</c>, where it propagates and ends
/// discovery for the host; one planted link must not do that to every agent.
/// </para>
/// </remarks>
public sealed class AgentMetadataRegistry : IAgentMetadataRegistry, IAgentRegistryRefresher
{
    private const int MaxSearchDepth = 3;

    private readonly ILogger<AgentMetadataRegistry> _logger;
    private readonly IOptionsMonitor<AppConfig> _appConfig;
    private readonly AgentMetadataParser _parser;
    private readonly SkillMetadataParser _skillParser;
    private readonly ISkillFileReader _skillFileReader;
    private readonly AgentOwnedSkillStore _ownedSkills;

    private Dictionary<string, AgentDefinition>? _cache;
    private volatile bool _stale;
    private IReadOnlyList<string> _searchedPaths = [];

    // The configured root each agent was found under. Its directory may not be under that root, because
    // a root that is a link is walked where it leads.
    private Dictionary<string, string> _rootsByAgentId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _lock = new();

    /// <summary>Initialises the registry with its dependencies.</summary>
    /// <param name="logger">Logger for discovery diagnostics.</param>
    /// <param name="appConfig">Monitor over the live application configuration (agent search paths).</param>
    /// <param name="parser">Parser that reads an <c>AGENT.md</c> file into an <see cref="AgentDefinition"/>.</param>
    /// <param name="skillParser">Parser used to read each agent's own nested <c>SKILL.md</c> files.</param>
    /// <param name="skillFileReader">
    /// Sandboxed, read-only access to skill content, confining the nested-skill scan to the
    /// configured skill and agent roots (issue #247).
    /// </param>
    /// <param name="ownedSkills">
    /// Store populated during discovery with the skills found under each agent's
    /// <c>&lt;agentDir&gt;/skills/</c> directory, so <c>AgentFactory</c> can resolve them ahead of the
    /// global registry without polluting it. Taken as the concrete type — not
    /// <see cref="IAgentOwnedSkillStore"/> — because discovery needs <c>ReplaceAgentSkills</c> and
    /// <c>RemoveAgent</c> for reload reconciliation (issue #705), which are deliberately not on the
    /// interface the per-bundle-run overlay decorator also implements.
    /// </param>
    public AgentMetadataRegistry(
        ILogger<AgentMetadataRegistry> logger,
        IOptionsMonitor<AppConfig> appConfig,
        AgentMetadataParser parser,
        SkillMetadataParser skillParser,
        ISkillFileReader skillFileReader,
        AgentOwnedSkillStore ownedSkills)
    {
        ArgumentNullException.ThrowIfNull(skillFileReader);

        _logger = logger;
        _appConfig = appConfig;
        _parser = parser;
        _skillParser = skillParser;
        _skillFileReader = skillFileReader;
        _ownedSkills = ownedSkills;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> SearchedPaths => _searchedPaths;

    /// <inheritdoc />
    public IReadOnlyList<AgentDefinition> GetAll() => [.. GetOrLoadCache().Values];

    /// <inheritdoc />
    public AgentDefinition? TryGet(string agentId) =>
        GetOrLoadCache().TryGetValue(agentId, out var agent) ? agent : null;

    /// <inheritdoc />
    public IReadOnlyList<AgentDefinition> GetByCategory(string category) =>
        GetOrLoadCache().Values
            .Where(a => string.Equals(a.Category, category, StringComparison.OrdinalIgnoreCase))
            .ToList();

    /// <inheritdoc />
    public IReadOnlyList<AgentDefinition> GetByTags(IEnumerable<string> tags)
    {
        var tagSet = new HashSet<string>(tags, StringComparer.OrdinalIgnoreCase);
        return GetOrLoadCache().Values
            .Where(a => a.Tags.Any(t => tagSet.Contains(t)))
            .ToList();
    }

    /// <summary>
    /// Marks the cache stale WITHOUT discarding it (issue #705 follow-up — see remarks). The next call
    /// to any read method triggers a lazy rebuild via <see cref="GetOrLoadCache"/>, which — like an
    /// explicit <see cref="Refresh"/> — reconciles <see cref="AgentOwnedSkillStore"/> against whatever
    /// changed.
    /// </summary>
    /// <remarks>
    /// The original implementation set <c>_cache = null</c> here, which broke two things once a
    /// filesystem watcher started calling this automatically: (1) it discarded the only record of what
    /// was previously loaded, so a <see cref="Refresh"/> that ran afterward diffed against an empty set
    /// instead of the real prior state — every surviving agent misreported as "added," every removal
    /// silently missed; (2) the automatic (watcher-driven) path never calls <see cref="Refresh"/> at
    /// all — it calls only this method — and the pre-fix <c>Discover</c> performed no reconciliation of
    /// its own, so a deleted agent's owned skills were never cleaned up on the default, no-restart path
    /// this issue exists to support; only an operator explicitly hitting the refresh endpoint reconciled
    /// them. Both are symptoms of the same mistake: reconciliation lived only in <see cref="Refresh"/>,
    /// while invalidation destroyed the baseline that reconciliation needs. Fixed by keeping the last
    /// snapshot in place — <see cref="GetOrLoadCache"/> now rebuilds through the same reconciling path
    /// <see cref="Refresh"/> uses whenever <see cref="_stale"/> is set, so cleanup happens on every
    /// reload, automatic or operator-triggered, and always against an accurate prior snapshot.
    /// </remarks>
    public void Invalidate()
    {
        lock (_lock)
        {
            _stale = true;
        }
    }

    /// <inheritdoc />
    public AgentRegistryRefreshResult Refresh()
    {
        lock (_lock)
        {
            return RebuildAndReconcile();
        }
    }

    /// <summary>
    /// Returns the current cache, rebuilding it if it has never been loaded or has been marked stale by
    /// <see cref="Invalidate"/>. A single local snapshot is captured and returned — every caller reads
    /// through that one reference rather than touching the <c>_cache</c> field a second time, so a
    /// concurrent invalidation landing between two field reads can never null-reference a reader. The
    /// returned dictionary is never mutated after <see cref="Discover"/> builds it — only replaced
    /// wholesale — so a reader holding an older snapshot during a concurrent reload is safe.
    /// </summary>
    private Dictionary<string, AgentDefinition> GetOrLoadCache()
    {
        var cache = _cache;
        if (cache is not null && !_stale)
            return cache;

        lock (_lock)
        {
            cache = _cache;
            if (cache is not null && !_stale)
                return cache;

            try
            {
                RebuildAndReconcile();
            }
            catch (Exception ex) when (_cache is not null)
            {
                // A rebuild failure must not strand a previously-successful load (code review on
                // issue #705): before Invalidate() existed, once _cache was populated it was never
                // touched again, so a bad configured path could never break an already-working
                // registry. Now, ANY exception here would otherwise leave _stale permanently true —
                // every subsequent call re-enters this branch, retries, fails, and re-throws, forever
                // discarding perfectly good data still sitting in _cache. Serve the last known set
                // instead; _stale stays true so the next Invalidate/Refresh still retries.
                _logger.LogError(ex,
                    "Agent registry rebuild failed — continuing to serve the last known agent set");
                return _cache;
            }

            return _cache!;
        }
    }

    /// <summary>
    /// Rediscovers agents from disk, diffs the result against the last known snapshot, reconciles
    /// <see cref="AgentOwnedSkillStore"/> for every agent id that disappeared, and swaps in the new
    /// cache — the single reconciling rebuild both <see cref="Refresh"/> and the lazy path in
    /// <see cref="GetOrLoadCache"/> share, so cleanup is never skipped regardless of which one triggered
    /// it (issue #705). Caller must hold <see cref="_lock"/>.
    /// </summary>
    private AgentRegistryRefreshResult RebuildAndReconcile()
    {
        var previous = _cache ?? new Dictionary<string, AgentDefinition>(StringComparer.OrdinalIgnoreCase);
        var previousSearchedPaths = _searchedPaths;
        var previousRoots = _rootsByAgentId;
        var (next, hadEnumerationErrors, refusedDirectories) = Discover();

        var added = new List<string>();
        var updated = new List<string>();
        foreach (var (id, agent) in next)
        {
            if (!previous.TryGetValue(id, out var previousAgent))
                added.Add(id);
            else if (!DefinitionsAreEquivalent(previousAgent, agent))
                updated.Add(id);
        }

        var removed = previous.Keys.Where(id => !next.ContainsKey(id)).ToList();

        // Two independent ways this scan can be too unreliable to trust for deciding what's GONE:
        //
        // (1) A directory this pass failed to ENUMERATE (permission hiccup, network share stutter, a
        //     mid-rename), or a root or folder that cannot be checked right now — hadEnumerationErrors.
        // (2) A root that resolved and was searched LAST time no longer resolves at all this time
        //     (CI correctness-review finding: a transiently-unreachable network mount, or a
        //     config/disk-readiness race, makes AgentSearchPathResolver.Resolve return fewer paths —
        //     that resolver treats "not found" as an ORDINARY, expected condition, since a template
        //     consumer's unused AdditionalPaths entry must not break discovery of everything else, so
        //     it never sets hadEnumerationErrors on its own. Without this second check, every agent
        //     under a root that just blipped away would be wiped, registry AND owned skills, with
        //     nothing to self-heal from — worse than an active enumeration exception, not better).
        //
        // Either way, an agent missing only because its folder (or the root above it) briefly failed
        // to resolve looks identical to one that was really deleted. Treat the classification as
        // provisional across the board, not just for the owned-skill side effect (an earlier version
        // of this guard only skipped the destructive AgentOwnedSkillStore.RemoveAgent call but still
        // silently dropped the agent from `next` — inconsistent, since a scan too unreliable to trust
        // for deleting a skill is equally too unreliable to trust for removing the agent from the live
        // registry). Carry the previous definition forward into `next` so BOTH the agent and its owned
        // skills stay exactly as they were until a clean, error-free scan actually confirms one way or
        // the other.
        var rootsVanished = previousSearchedPaths.Any(
            p => !_searchedPaths.Contains(p, StringComparer.OrdinalIgnoreCase));
        var scanIsUnreliable = hadEnumerationErrors || rootsVanished;

        // Carry forward only what is merely unseen. An agent whose root or directory the sandbox refuses THIS
        // pass is gone for a known reason; keeping its old definition because an unrelated directory failed
        // to enumerate would leave a path that now escapes the sandbox live.
        var carried = scanIsUnreliable
            ? removed.Where(id => !IsInAny(refusedDirectories, previousRoots[id])
                                  && !IsInAny(refusedDirectories, previous[id].BaseDirectory)).ToList()
            : [];

        if (carried.Count > 0)
        {
            _logger.LogWarning(
                "Agent registry rebuild scan was unreliable ({Reason}) and would have classified " +
                "{RemovedCount} agent(s) as removed — keeping them as-is this cycle since the scan may " +
                "be incomplete rather than those agents actually being gone",
                hadEnumerationErrors && rootsVanished ? "enumeration errors and a vanished root"
                    : hadEnumerationErrors ? "enumeration errors" : "a vanished root",
                carried.Count);

            foreach (var id in carried)
            {
                next[id] = previous[id];
                _rootsByAgentId[id] = previousRoots[id];
            }
        }

        removed = [.. removed.Except(carried)];
        foreach (var id in removed)
            _ownedSkills.RemoveAgent(id);

        _cache = next;
        _stale = false;

        _logger.LogInformation(
            "Agent registry rebuilt: {Added} added, {Updated} updated, {Removed} removed, {Total} total",
            added.Count, updated.Count, removed.Count, next.Count);

        return new AgentRegistryRefreshResult
        {
            Added = added,
            Updated = updated,
            Removed = removed,
            TotalAgentCount = next.Count,
            SearchedPaths = _searchedPaths
        };
    }

    // Compares text only. Both sides come from the configured roots, so they are already absolute.
    private static bool IsInAny(IEnumerable<string> directories, string path) =>
        directories.Any(directory => PathScope.IsSameOrUnderNormalized(
            PathSyntax.TrimSeparators(path), PathSyntax.TrimSeparators(directory)));

    /// <summary>
    /// Compares two definitions for the same agent id for the purpose of the
    /// <see cref="AgentRegistryRefreshResult.Updated"/> classification. Deliberately not record
    /// equality: <see cref="AgentDefinition.LoadedAt"/> is stamped fresh on every parse, so a
    /// byte-for-byte-unchanged manifest would otherwise compare unequal on every single reload.
    /// </summary>
    private static bool DefinitionsAreEquivalent(AgentDefinition a, AgentDefinition b) =>
        a.Id == b.Id
        && a.Name == b.Name
        && a.Description == b.Description
        && a.Category == b.Category
        && a.Domain == b.Domain
        && a.Version == b.Version
        && a.Author == b.Author
        && a.Instructions == b.Instructions
        && a.OrchestrationMode == b.OrchestrationMode
        && a.FilePath == b.FilePath
        && a.BaseDirectory == b.BaseDirectory
        && a.Tags.SequenceEqual(b.Tags)
        && a.Skills.SequenceEqual(b.Skills)
        && a.AllowedTools.SequenceEqual(b.AllowedTools)
        && a.Participants.SequenceEqual(b.Participants)
        && Equals(a.MagenticOptions, b.MagenticOptions);

    /// <summary>
    /// Scans every configured, existing agent path and returns the discovered agents alongside
    /// whether anything along the way failed to enumerate or cannot be checked right now. That second flag exists solely so
    /// <see cref="RebuildAndReconcile"/> can tell "this agent is genuinely gone" apart from "we
    /// failed to see it this pass" (issue #705 code review) — a distinction the result dictionary
    /// alone cannot make.
    /// </summary>
    private (Dictionary<string, AgentDefinition> Agents, bool HadEnumerationErrors, HashSet<string> RefusedDirectories) Discover()
    {
        var searchPaths = AgentSearchPathResolver.Resolve(
            _appConfig.CurrentValue.AI?.Agents, _skillFileReader, _logger);
        _searchedPaths = searchPaths.Available;

        var result = new Dictionary<string, AgentDefinition>(StringComparer.OrdinalIgnoreCase);
        var hadEnumerationErrors = searchPaths.HadUnavailable;
        var refusedDirectories = new HashSet<string>(searchPaths.Refused, StringComparer.OrdinalIgnoreCase);

        var rootsByAgentId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rootPath in searchPaths.Available)
        {
            DiscoverInDirectory(rootPath, depth: 0, result, refusedDirectories, ref hadEnumerationErrors);

            // An agent keeps the first root it was found under, as its definition does.
            foreach (var id in result.Keys)
                rootsByAgentId.TryAdd(id, rootPath);
        }

        _rootsByAgentId = rootsByAgentId;

        _logger.LogInformation(
            "Agent discovery complete: {Count} agents found across {PathCount} path(s)",
            result.Count, searchPaths.Available.Count);

        return (result, hadEnumerationErrors, refusedDirectories);
    }

    private void DiscoverInDirectory(
        string directory,
        int depth,
        Dictionary<string, AgentDefinition> result,
        HashSet<string> refusedDirectories,
        ref bool hadEnumerationErrors)
    {
        if (depth > MaxSearchDepth)
            return;

        var agentFile = Path.Combine(directory, "AGENT.md");

        bool hasManifest;
        try
        {
            hasManifest = _skillFileReader.FileExists(agentFile);
        }
        catch (ArgumentException ex)
        {
            // The sandbox rejects a path with traversal sequences or shell metacharacters ("R;D", "v1..2"):
            // one unusable directory, not a reason to end discovery elsewhere. Deliberately NOT an
            // enumeration error: the rejection is deterministic, and flagging it would leave every later
            // scan "unreliable" and stop deletions elsewhere from ever being reconciled. A configured ROOT
            // rejected this way never gets here; AgentSearchPathResolver reports it as an error.
            _logger.LogWarning(ex, "Skipping agent directory the sandbox cannot validate: {Path}", directory);
            return;
        }
        catch (SkillPathRefusedException ex)
        {
            RecordRefusal(ex, directory, agentFile, refusedDirectories);
            return;
        }
        catch (SkillPathUnavailableException ex)
        {
            RecordUnavailable(ex, directory, ref hadEnumerationErrors);
            return;
        }

        if (hasManifest)
        {
            try
            {
                var definition = _parser.ParseFromFile(agentFile, directory);
                if (!string.IsNullOrEmpty(definition.Id))
                {
                    // Keep the first agent for a given id and warn on collision (mirrors
                    // SkillMetadataRegistry). Critically, the owned-skill scan runs only for the winning
                    // agent, so two agents that collide on id never merge their private skill namespaces.
                    if (result.TryGetValue(definition.Id, out var existing))
                    {
                        _logger.LogWarning(
                            "Agent ID collision on '{AgentId}': keeping first from {ExistingPath}; ignoring duplicate from {DuplicatePath}",
                            definition.Id, existing.BaseDirectory, directory);
                    }
                    else
                    {
                        // Sync BEFORE registering: an agent whose own skills cannot be loaded is absent, not
                        // half-loaded (it would be rebuilt from a same-id GLOBAL skill instead).
                        SyncAgentOwnedSkills(directory, definition.Id);
                        result[definition.Id] = definition;
                        _logger.LogDebug("Discovered agent: {AgentId} from {Path}", definition.Id, directory);
                    }
                }
            }
            catch (SkillPathRefusedException ex)
            {
                // The manifest, or the agent's own skills/ directory, resolves outside the skill content
                // roots. Contained to this agent so one planted link cannot take the registry down.
                RecordRefusal(ex, directory, agentFile, refusedDirectories);
            }
            catch (SkillPathUnavailableException ex)
            {
                RecordUnavailable(ex, directory, ref hadEnumerationErrors);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to parse agent from {Path}", agentFile);
            }

            // A directory with AGENT.md is an agent — don't recurse into it.
            return;
        }

        try
        {
            // Through the reader, which re-validates every subdirectory it returns: a junction planted
            // inside a root enumerates with a legitimate-looking literal path, and walking into it would
            // register whatever AGENT.md it points at. An agent reached only through a link that leaves
            // the roots is therefore not discovered; configure the link's target as an additional path.
            foreach (var subDir in _skillFileReader.EnumerateDirectories(directory))
                DiscoverInDirectory(subDir, depth + 1, result, refusedDirectories, ref hadEnumerationErrors);
        }
        catch (Exception ex) when (ex is ArgumentException or SkillPathRefusedException)
        {
            // Deterministic, like the probe: unlike the generic failure below, not a transient error.
            _logger.LogWarning(ex, "Skipping agent directory the sandbox refuses to enumerate: {Path}", directory);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not enumerate directory: {Path}", directory);
            hadEnumerationErrors = true;
        }
    }

    /// <summary>
    /// Records that the skill sandbox refused a path found during discovery, at error level: a path resolving
    /// outside the content roots is a boundary violation to investigate, not an ordinary malformed entry.
    /// The directory is remembered so a reconcile never carries an agent from it forward.
    /// </summary>
    private void RecordRefusal(
        SkillPathRefusedException ex, string directory, string path, HashSet<string> refusedDirectories)
    {
        refusedDirectories.Add(directory);
        _logger.LogError(ex, "Agent discovery refused a path outside the skill content roots: {Path}", path);
    }

    /// <summary>
    /// Records that an agent, or one of its own skills, cannot be checked right now. Unlike a refusal,
    /// this does not show that anything is wrong with the agent, so a reconcile keeps the last good one.
    /// With no earlier version to keep, the agent is absent.
    /// </summary>
    private void RecordUnavailable(
        SkillPathUnavailableException ex, string directory, ref bool hadEnumerationErrors)
    {
        hadEnumerationErrors = true;
        _logger.LogError(ex, "Agent directory has content that cannot be checked right now: {Path}", directory);
    }

    /// <summary>
    /// Scans an agent's own <c>skills/</c> subdirectory for nested <c>SKILL.md</c> files and replaces
    /// its full set in <see cref="AgentOwnedSkillStore"/> keyed by <paramref name="agentId"/>. These
    /// skills are private to the agent: they are deliberately kept out of the global
    /// <c>SkillMetadataRegistry</c> so they neither leak to other agents nor collide with shared skills.
    /// A missing <c>skills/</c> directory is the common case and is silently skipped; a single malformed
    /// nested skill logs a warning without failing the rest of discovery.
    /// </summary>
    /// <remarks>
    /// A full replace rather than incremental registration (issue #705): on a reload, an agent that
    /// deleted one of its nested <c>SKILL.md</c> files must lose that skill from the store too. Scanning
    /// and re-registering each surviving skill one at a time would leave the deleted one behind forever
    /// — <see cref="AgentOwnedSkillStore.ReplaceAgentSkills"/> swaps in exactly the current set.
    /// <para>
    /// <b>#705: a scan that failed must not replace anything.</b> Before this fix,
    /// a transient failure enumerating <c>skills/</c> (permission hiccup, network stutter, mid-rename)
    /// made <see cref="NestedSkillScanner.Scan"/> return an empty list — indistinguishable from the
    /// agent genuinely owning no skills — and this method would then WIPE the owned-skill store for it.
    /// <see cref="Application.AI.Common.Factories.AgentFactory"/> resolves an unowned skill id from the
    /// GLOBAL <c>SkillMetadataRegistry</c> as a fallback, so the agent would silently rebuild with a
    /// same-id GLOBAL skill instead of its own — different instructions, different tool declarations,
    /// invisible above a log warning. This is the same "a scan too unreliable to trust for removal is
    /// too unreliable to trust for reconciliation" rule <see cref="RebuildAndReconcile"/> applies for
    /// agent-level removal, just one call deeper — a transient failure now keeps the PREVIOUSLY-known
    /// owned skills in place rather than replacing them with a possibly-incomplete (or empty) set.
    /// </para>
    /// </remarks>
    private void SyncAgentOwnedSkills(string agentDirectory, string agentId)
    {
        var skillsRoot = Path.Combine(agentDirectory, "skills");
        var (skills, hadScanErrors) = NestedSkillScanner.Scan(skillsRoot, _skillParser, _skillFileReader, _logger);

        if (hadScanErrors)
        {
            _logger.LogWarning(
                "Nested skill scan for agent {AgentId} hit errors — keeping the previously-registered " +
                "owned skills rather than replacing them with a possibly-incomplete set", agentId);
            return;
        }

        _ownedSkills.ReplaceAgentSkills(agentId, skills);

        foreach (var skill in skills)
        {
            _logger.LogDebug(
                "Discovered agent-owned skill {SkillId} for agent {AgentId}", skill.Id, agentId);
        }
    }
}
