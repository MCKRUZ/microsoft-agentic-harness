using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Skills;
using Domain.AI.Agents;
using Domain.Common.Config;
using Infrastructure.AI.Skills;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Infrastructure.AI.Agents;

/// <summary>
/// Discovers and caches <see cref="AgentDefinition"/>s by scanning filesystem directories for
/// <c>AGENT.md</c> files. Search paths are taken from <c>AppConfig.AI.Agents</c> and walked by
/// <see cref="AgentDiscovery"/>, which also decides what to keep when something cannot be checked.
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
    private readonly ILogger<AgentMetadataRegistry> _logger;
    private readonly IOptionsMonitor<AppConfig> _appConfig;
    private readonly ISkillFileReader _skillFileReader;
    private readonly AgentDiscovery _discovery;
    private readonly AgentOwnedSkillStore _ownedSkills;

    private Snapshot? _snapshot;
    private volatile bool _stale;
    private readonly Lock _lock = new();

    /// <summary>
    /// Everything one successful scan decided. Replaced as a whole and never changed, so the agents
    /// always match what the next scan compares with.
    /// </summary>
    /// <param name="Scan">Every manifest found or kept, including those whose id another one has.</param>
    /// <param name="Agents">The one agent chosen for each id.</param>
    /// <param name="SearchedPaths">The roots that were scanned.</param>
    private sealed record Snapshot(
        ContentScan<DiscoveredAgent> Scan,
        Dictionary<string, AgentDefinition> Agents,
        IReadOnlyList<string> SearchedPaths);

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
        _skillFileReader = skillFileReader;
        _discovery = new AgentDiscovery(skillFileReader, parser, skillParser, logger);
        _ownedSkills = ownedSkills;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> SearchedPaths => _snapshot?.SearchedPaths ?? [];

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
    /// <see cref="Invalidate"/> or a failed rebuild. A single local snapshot is captured and returned — every caller reads
    /// through that one reference rather than touching the <c>_snapshot</c> field a second time, so a
    /// concurrent invalidation landing between two field reads can never null-reference a reader. The
    /// returned dictionary is never mutated after <see cref="RebuildAndReconcile"/> builds it — only
    /// replaced wholesale — so a reader holding an older snapshot during a concurrent reload is safe.
    /// </summary>
    private Dictionary<string, AgentDefinition> GetOrLoadCache()
    {
        var snapshot = _snapshot;
        if (snapshot is not null && !_stale)
            return snapshot.Agents;

        lock (_lock)
        {
            snapshot = _snapshot;
            if (snapshot is not null && !_stale)
                return snapshot.Agents;

            try
            {
                RebuildAndReconcile();
            }
            catch (Exception ex) when (_snapshot is not null)
            {
                // A rebuild failure must not strand a previously-successful load (code review on
                // issue #705): before Invalidate() existed, once loaded the set was never
                // touched again, so a bad configured path could never break an already-working
                // registry. Now, ANY exception here would otherwise leave _stale permanently true —
                // every subsequent call re-enters this branch, retries, fails, and re-throws, forever
                // discarding perfectly good data still sitting in _snapshot. Serve the last known set
                // instead; _stale stays true so the next read or Refresh still retries.
                _logger.LogError(ex,
                    "Agent registry rebuild failed — continuing to serve the last known agent set");
                return _snapshot.Agents;
            }

            return _snapshot!.Agents;
        }
    }

    /// <summary>
    /// Rescans the agent roots, and swaps in the result only if the whole scan worked. Both
    /// <see cref="Refresh"/> and the lazy path in <see cref="GetOrLoadCache"/> use it, so cleanup is never
    /// skipped (issue #705). Caller must hold <see cref="_lock"/>.
    /// </summary>
    /// <remarks>
    /// After a failure the list is stale, so the next read tries again. Otherwise an explicit
    /// <see cref="Refresh"/> that failed would leave the old list looking current.
    /// </remarks>
    private AgentRegistryRefreshResult RebuildAndReconcile()
    {
        try
        {
            var roots = AgentSearchPathResolver.Resolve(
                _appConfig.CurrentValue.AI?.Agents, _skillFileReader, _logger);
            var scan = _discovery.Scan(roots.Roots, _snapshot?.Scan ?? ContentScan<DiscoveredAgent>.Empty);
            var chosen = ChooseAgents(scan);

            var previous = _snapshot?.Agents ?? [];
            var next = new Snapshot(
                scan,
                chosen.ToDictionary(
                    pair => pair.Key, pair => pair.Value.Definition, StringComparer.OrdinalIgnoreCase),
                roots.Available);
            var removed = previous.Keys.Where(id => !next.Agents.ContainsKey(id)).ToList();

            // Nothing has changed until here. A full replace, so an own skill that was deleted from
            // disk is removed too (issue #705).
            foreach (var (id, agent) in chosen)
                _ownedSkills.ReplaceAgentSkills(id, agent.OwnSkills);
            foreach (var id in removed)
                _ownedSkills.RemoveAgent(id);

            _snapshot = next;
            _stale = false;
            return Report(previous, next, removed);
        }
        catch
        {
            _stale = true;
            throw;
        }
    }

    private AgentRegistryRefreshResult Report(
        Dictionary<string, AgentDefinition> previous, Snapshot next, IReadOnlyList<string> removed)
    {
        var added = next.Agents.Keys.Where(id => !previous.ContainsKey(id)).ToList();
        var updated = next.Agents.Values
            .Where(agent => previous.TryGetValue(agent.Id, out var old) && !DefinitionsAreEquivalent(old, agent))
            .Select(agent => agent.Id)
            .ToList();

        _logger.LogInformation(
            "Agent discovery complete: {Count} agents found across {PathCount} path(s)",
            next.Agents.Count, next.SearchedPaths.Count);
        _logger.LogInformation(
            "Agent registry rebuilt: {Added} added, {Updated} updated, {Removed} removed, {Total} total",
            added.Count, updated.Count, removed.Count, next.Agents.Count);

        return new AgentRegistryRefreshResult
        {
            Added = added,
            Updated = updated,
            Removed = removed,
            TotalAgentCount = next.Agents.Count,
            SearchedPaths = next.SearchedPaths
        };
    }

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
    /// Chooses the first agent for each id, in the order of the roots. The others are remembered but not
    /// used, and only the chosen agent's own skills are stored, so two agents never share private skills.
    /// </summary>
    private Dictionary<string, DiscoveredAgent> ChooseAgents(ContentScan<DiscoveredAgent> scan)
    {
        var chosen = new Dictionary<string, DiscoveredAgent>(StringComparer.OrdinalIgnoreCase);
        foreach (var agent in scan.Entries.Select(entry => entry.Item))
        {
            var id = agent.Definition.Id;
            if (!chosen.TryAdd(id, agent))
            {
                _logger.LogWarning(
                    "Agent ID collision on '{AgentId}': keeping first from {ExistingPath}; ignoring duplicate from {DuplicatePath}",
                    id, chosen[id].Definition.BaseDirectory, agent.Definition.BaseDirectory);
            }
        }

        return chosen;
    }
}
