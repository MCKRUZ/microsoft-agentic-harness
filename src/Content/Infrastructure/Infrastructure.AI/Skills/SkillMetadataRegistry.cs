using Application.AI.Common.Exceptions;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Plugins;
using Application.AI.Common.Interfaces.Skills;
using Domain.AI.Skills;
using Domain.Common.Config;
using Domain.Common.Helpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Infrastructure.AI.Skills;

/// <summary>
/// Discovers and caches skill metadata by scanning filesystem directories for SKILL.md files.
/// </summary>
/// <remarks>
/// <para>
/// Walks the filesystem itself (through <see cref="SkillDiscovery"/>, which also decides what to keep
/// when something cannot be checked) rather than using the
/// framework's <c>AgentFileSkillsSource</c>, which drops the <c>category</c>, <c>tags</c>, and
/// <c>skill_type</c> keys this registry indexes on — see <see cref="SkillMetadataParser"/>.
/// </para>
/// <para>
/// Runtime skill content disclosure is a separate concern, handled by the framework's
/// <see cref="Microsoft.Agents.AI.AgentSkillsProvider"/> wired into
/// <c>ChatClientAgentOptions.AIContextProviders</c>.
/// </para>
/// <para>
/// Also implements <see cref="ISkillRegistryRefresher"/> (issue #709, mirroring
/// <c>Agents.AgentMetadataRegistry</c> from issue #705): the cache can be invalidated or eagerly
/// rebuilt after the initial load, by <c>SkillManifestWatcherService</c> reacting to filesystem
/// changes or by an operator-triggered refresh command.
/// </para>
/// <para>
/// <b><see cref="Version"/> exists for consumers with their own derived cache (security-review
/// finding on #709).</b> Two production components previously assumed this registry's data never
/// changed after startup: <c>SkillManifestEgressPolicyResolver</c> cached a per-skill egress policy
/// forever, so narrowing or revoking a skill's allowed outbound hosts would keep being enforced as
/// the old, broader policy until process restart — actively dangerous once this class made
/// hot-reload the advertised way to apply that kind of change. <c>PluginPermissionRuleProvider</c>
/// cached its plugin-tool rules keyed only on the plugin registry's own version, with its own doc
/// comment explicitly relying on this registry being "one-shot with no invalidation" — a statement
/// this class now makes false. Both now key their cache on <see cref="Version"/> too.
/// </para>
/// </remarks>
public sealed class SkillMetadataRegistry : ISkillMetadataRegistry, ISkillRegistryRefresher
{
    private readonly ILogger<SkillMetadataRegistry> _logger;
    private readonly IOptionsMonitor<AppConfig> _appConfig;
    private readonly SkillMetadataParser _parser;
    private readonly ISkillFileReader _fileReader;
    private readonly IPluginRegistry? _pluginRegistry;

    private Snapshot? _snapshot;
    private volatile bool _stale;
    private long _version;
    private readonly Lock _lock = new();

    /// <summary>
    /// Everything one successful scan decided. Replaced as a whole and never changed, so the skills
    /// always match what the next scan compares with.
    /// </summary>
    /// <param name="Scan">Every manifest found or kept, including those whose id another one has.</param>
    /// <param name="Skills">The one skill chosen for each id.</param>
    /// <param name="SearchedPaths">The roots that were scanned.</param>
    private sealed record Snapshot(
        ContentScan<DiscoveredSkill> Scan,
        Dictionary<string, SkillDefinition> Skills,
        IReadOnlyList<string> SearchedPaths);

    /// <summary>
    /// Initializes a new instance of the <see cref="SkillMetadataRegistry"/> class.
    /// </summary>
    /// <param name="logger">Logger for discovery diagnostics.</param>
    /// <param name="appConfig">Monitor over the live application configuration (skill search paths).</param>
    /// <param name="parser">Parser that reads a SKILL.md file into a <see cref="SkillDefinition"/>.</param>
    /// <param name="fileReader">
    /// Sandboxed, read-only access to skill content. The discovery walk probes and enumerates
    /// through it so it cannot be led outside the configured skill roots (issue #247).
    /// </param>
    /// <param name="pluginRegistry">
    /// Optional registry of loaded plugins. When supplied, each discovered skill whose directory
    /// falls under a loaded plugin's <c>SkillPaths</c> is attributed to that plugin via
    /// <see cref="SkillDefinition.PluginSource"/>, which activates plugin boundary governance
    /// (AllowedTools/DeniedTools and Injected tool-resolution mode). Null in hosts that do not load
    /// plugins (for example the standalone MCP server), where all skills are treated as built-in.
    /// </param>
    public SkillMetadataRegistry(
        ILogger<SkillMetadataRegistry> logger,
        IOptionsMonitor<AppConfig> appConfig,
        SkillMetadataParser parser,
        ISkillFileReader fileReader,
        IPluginRegistry? pluginRegistry = null)
    {
        ArgumentNullException.ThrowIfNull(fileReader);

        _logger = logger;
        _appConfig = appConfig;
        _parser = parser;
        _fileReader = fileReader;
        _pluginRegistry = pluginRegistry;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> SearchedPaths => _snapshot?.SearchedPaths ?? [];

    /// <inheritdoc />
    public long Version => Interlocked.Read(ref _version);

    /// <inheritdoc />
    public IReadOnlyList<SkillDefinition> GetAll() => [.. GetOrLoadCache().Values];

    /// <inheritdoc />
    public SkillDefinition? TryGet(string skillId) =>
        GetOrLoadCache().TryGetValue(skillId, out var skill) ? skill : null;

    /// <inheritdoc />
    public IReadOnlyList<SkillDefinition> GetByCategory(string category) =>
        GetOrLoadCache().Values
            .Where(s => string.Equals(s.Category, category, StringComparison.OrdinalIgnoreCase))
            .ToList();

    /// <inheritdoc />
    public IReadOnlyList<SkillDefinition> GetByTags(IEnumerable<string> tags)
    {
        var tagSet = new HashSet<string>(tags, StringComparer.OrdinalIgnoreCase);
        return GetOrLoadCache().Values
            .Where(s => s.Tags.Any(t => tagSet.Contains(t)))
            .ToList();
    }

    /// <inheritdoc />
    public IReadOnlyList<SkillDefinition> GetBySkillType(string skillType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(skillType);
        return GetOrLoadCache().Values
            .Where(s => string.Equals(s.SkillType, skillType, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// Marks the cache stale WITHOUT discarding it (issue #709, mirroring
    /// <c>Agents.AgentMetadataRegistry.Invalidate</c> from issue #705 — see that method's remarks
    /// for the full history of why nulling the cache here is wrong). The next call to any read
    /// method triggers a lazy rebuild via <see cref="GetOrLoadCache"/>, which — like an explicit
    /// <see cref="Refresh"/> — reconciles against the last known snapshot rather than an empty one.
    /// </summary>
    public void Invalidate()
    {
        lock (_lock)
        {
            _stale = true;

            // Advances Version here too, not only inside RebuildAndReconcile (CI correctness-review
            // finding on #709's own security fix): a consumer like SkillManifestEgressPolicyResolver
            // checks Version on every call but only calls back into THIS registry (TryGet/GetAll/…)
            // on a cache MISS — the whole point of caching. Before this fix, an automatic
            // watcher-driven Invalidate() left Version unchanged, so such a consumer's cache stayed a
            // hit forever and the registry itself was never asked to rebuild — Version was stuck,
            // waiting for a read that caching was specifically designed to avoid. Bumping it here
            // means "the data may be stale" propagates to a Version-checking consumer immediately,
            // not only after some unrelated caller happens to read this registry first.
            Interlocked.Increment(ref _version);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// When a skill is refused, <see cref="Version"/> advances too. Otherwise a consumer with its own
    /// cache would keep using a skill that this registry no longer serves.
    /// </remarks>
    public SkillRegistryRefreshResult Refresh()
    {
        lock (_lock)
        {
            try
            {
                return RebuildAndReconcile();
            }
            catch (SkillPathRefusedException)
            {
                Interlocked.Increment(ref _version);
                throw;
            }
        }
    }

    /// <summary>
    /// Returns the current cache, rebuilding it if it has never been loaded or has been marked stale
    /// by <see cref="Invalidate"/>. A single local snapshot is captured and returned — every caller
    /// reads through that one reference rather than touching the <c>_snapshot</c> field a second time,
    /// so a concurrent invalidation landing between two field reads can never null-reference a
    /// reader. The returned dictionary is never mutated after <see cref="RebuildAndReconcile"/> builds
    /// it — only replaced wholesale — so a reader holding an older snapshot during a concurrent reload
    /// is safe.
    /// </summary>
    private Dictionary<string, SkillDefinition> GetOrLoadCache()
    {
        var snapshot = _snapshot;
        if (snapshot is not null && !_stale)
            return snapshot.Skills;

        lock (_lock)
        {
            snapshot = _snapshot;
            if (snapshot is not null && !_stale)
                return snapshot.Skills;

            try
            {
                RebuildAndReconcile();
            }
            catch (Exception ex) when (ex is not SkillPathRefusedException && _snapshot is not null)
            {
                // A rebuild failure must not strand a previously-successful load (mirrors the fix
                // already shipped for AgentMetadataRegistry on #705): once a set has loaded it
                // must not become permanently unreachable just because ONE later rebuild attempt
                // failed. Serve the last known set instead; _stale stays true so the next
                // Invalidate/Refresh still retries.
                //
                // SkillPathRefusedException is deliberately EXCLUDED from this tolerance — a
                // departure from copying AgentMetadataRegistry's catch verbatim, since agents have
                // no equivalent exception type. A sandbox refusal is a security-relevant
                // misconfiguration (a configured root resolved outside the allowed skill content
                // roots): every other catch in this class already lets it propagate rather than
                // silently tolerating it, and "quietly keep serving stale data" would be the wrong
                // failure mode for a boundary violation — it should be loud, not absorbed.
                _logger.LogError(ex,
                    "Skill registry rebuild failed — continuing to serve the last known skill set");
                return _snapshot.Skills;
            }

            return _snapshot!.Skills;
        }
    }

    /// <summary>
    /// Rescans the skill roots, and swaps in the result only if the whole scan worked. Both
    /// <see cref="Refresh"/> and the lazy path in <see cref="GetOrLoadCache"/> use it (issue #709).
    /// Caller must hold <see cref="_lock"/>.
    /// </summary>
    /// <remarks>
    /// After a failure the list is stale, so the next read tries again. Otherwise an explicit
    /// <see cref="Refresh"/> that was refused would leave the refused skills looking current.
    /// </remarks>
    private SkillRegistryRefreshResult RebuildAndReconcile()
    {
        try
        {
            GuardPluginRegistryPresent();

            var roots = SkillSearchPathResolver.ResolveRoots(
                _appConfig.CurrentValue.AI?.Skills, _fileReader, _logger);
            var discovery = new SkillDiscovery(_fileReader, _parser, ResolvePluginSkillFolders(), _logger);
            var scan = discovery.Scan(roots, _snapshot?.Scan ?? ContentScan<DiscoveredSkill>.Empty);

            var previous = _snapshot?.Skills ?? [];
            var next = new Snapshot(scan, ChooseSkills(scan), ContentRoot.AvailablePaths(roots));

            _snapshot = next;
            _stale = false;
            Interlocked.Increment(ref _version);
            return Report(previous, next);
        }
        catch
        {
            _stale = true;
            throw;
        }
    }

    private SkillRegistryRefreshResult Report(Dictionary<string, SkillDefinition> previous, Snapshot next)
    {
        var added = next.Skills.Keys.Where(id => !previous.ContainsKey(id)).ToList();
        var updated = next.Skills.Values
            .Where(skill => previous.TryGetValue(skill.Id, out var old) && !DefinitionsAreEquivalent(old, skill))
            .Select(skill => skill.Id)
            .ToList();
        var removed = previous.Keys.Where(id => !next.Skills.ContainsKey(id)).ToList();

        _logger.LogInformation(
            "Skill discovery complete: {Count} skills found across {PathCount} path(s)",
            next.Skills.Count, next.SearchedPaths.Count);
        _logger.LogInformation(
            "Skill registry rebuilt: {Added} added, {Updated} updated, {Removed} removed, {Total} total",
            added.Count, updated.Count, removed.Count, next.Skills.Count);

        return new SkillRegistryRefreshResult
        {
            Added = added,
            Updated = updated,
            Removed = removed,
            TotalSkillCount = next.Skills.Count,
            SearchedPaths = next.SearchedPaths
        };
    }

    /// <summary>
    /// Compares two definitions for the same skill id for the purpose of the
    /// <see cref="SkillRegistryRefreshResult.Updated"/> classification. Deliberately not full-object
    /// equality: <see cref="SkillDefinition.LoadedAt"/> is stamped fresh on every parse, so a
    /// byte-for-byte-unchanged manifest would otherwise compare unequal on every single reload.
    /// Compares the identity and behaviour-affecting fields a change to SKILL.md would actually touch
    /// — not the derived resource lists (Templates/References/Scripts/Assets), whose deep comparison
    /// would be expensive and whose presence is already implied by a change to the fields compared.
    /// </summary>
    /// <remarks>
    /// Includes <see cref="SkillDefinition.Egress"/>'s allowlist (security-review finding on #709): an
    /// edit that narrows or revokes a skill's egress allowlist is exactly the case where "reported as
    /// unchanged" would be actively misleading to an operator relying on the refresh summary to
    /// confirm their edit took effect — <see cref="ISkillMetadataRegistry.Version"/> is what actually
    /// keeps <c>SkillManifestEgressPolicyResolver</c> safe regardless of this comparison's accuracy,
    /// but the reported summary should still be honest about what changed.
    /// </remarks>
    private static bool DefinitionsAreEquivalent(SkillDefinition a, SkillDefinition b) =>
        a.Id == b.Id
        && a.Name == b.Name
        && a.Description == b.Description
        && a.Instructions == b.Instructions
        && a.Objectives == b.Objectives
        && a.TraceFormat == b.TraceFormat
        && a.Version == b.Version
        && a.Author == b.Author
        && a.PluginSource == b.PluginSource
        && a.Category == b.Category
        && a.SkillType == b.SkillType
        && a.ModelOverride == b.ModelOverride
        && a.CompletionTool == b.CompletionTool
        && a.FilePath == b.FilePath
        && a.BaseDirectory == b.BaseDirectory
        && a.Tags.SequenceEqual(b.Tags)
        && (a.AllowedTools ?? []).SequenceEqual(b.AllowedTools ?? [])
        && a.Prerequisites.SequenceEqual(b.Prerequisites)
        && (a.Egress?.Allowlist ?? []).SequenceEqual(b.Egress?.Allowlist ?? []);

    /// <summary>
    /// Chooses the first skill for each id, in the order of the roots. The others are remembered but not
    /// used.
    /// </summary>
    /// <remarks>
    /// Config and built-in paths are scanned before plugin paths (see
    /// <see cref="Domain.Common.Config.AI.SkillsConfig.AllPaths"/>), so a plugin cannot use an id
    /// collision to replace a built-in skill's system prompt.
    /// </remarks>
    private Dictionary<string, SkillDefinition> ChooseSkills(ContentScan<DiscoveredSkill> scan)
    {
        var chosen = new Dictionary<string, SkillDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var skill in scan.Entries.Select(entry => entry.Item.Definition))
        {
            if (!chosen.TryAdd(skill.Id, skill))
            {
                var existing = chosen[skill.Id];
                _logger.LogWarning(
                    "Skill ID collision on '{SkillId}': keeping first from {ExistingPath} (source: {ExistingSource}); " +
                    "ignoring duplicate from {DuplicatePath} (source: {DuplicateSource})",
                    skill.Id,
                    existing.BaseDirectory, existing.PluginSource ?? "built-in",
                    skill.BaseDirectory, skill.PluginSource ?? "built-in");
            }
        }

        return chosen;
    }

    /// <summary>
    /// Fails fast when the host declares plugins but no <see cref="IPluginRegistry"/> was registered.
    /// Without the registry, discovered skills can never be attributed to their owning plugin, so
    /// plugin boundary governance (AllowedTools/DeniedTools and AutonomyLevel) would silently no-op —
    /// a security-relevant misconfiguration. A clear exception is preferable to ungoverned plugin
    /// tools. Hosts that declare no plugins (for example the standalone MCP server) are unaffected:
    /// the registry stays legitimately optional there.
    /// </summary>
    /// <remarks>
    /// Runs on every <see cref="RebuildAndReconcile"/> pass, not just the first (issue #709): a reload must
    /// re-check this the same way it re-checks everything else. In practice the declared-plugins
    /// configuration is static for the process lifetime, so a passing check stays passing — but
    /// should this guard ever fail on a later pass, <see cref="GetOrLoadCache"/>'s failure-tolerance
    /// catch serves the last known good set rather than stranding the registry.
    /// </remarks>
    private void GuardPluginRegistryPresent()
    {
        var declaredPlugins = _appConfig.CurrentValue.AI?.Plugins?.Packages?.Count ?? 0;
        if (declaredPlugins > 0 && _pluginRegistry is null)
        {
            throw new InvalidOperationException(
                $"{declaredPlugins} plugin(s) are declared under AppConfig.AI.Plugins.Packages, but no " +
                $"{nameof(IPluginRegistry)} is registered. Plugin boundary governance " +
                "(AllowedTools/DeniedTools/AutonomyLevel) cannot be enforced without it. Register the " +
                "plugin services (which include IPluginRegistry) or remove the plugin declarations.");
        }
    }

    /// <summary>
    /// Snapshots the skill directories of every successfully-loaded plugin, paired with the
    /// plugin name. Used to attribute each discovered skill to its owning plugin so boundary
    /// governance can apply. Empty when no plugin registry is available or no plugins are loaded.
    /// Re-read on every <see cref="RebuildAndReconcile"/> pass, so a plugin loaded or unloaded after startup is
    /// correctly reflected on the next reload.
    /// </summary>
    private IReadOnlyList<PluginSkillFolder> ResolvePluginSkillFolders()
    {
        if (_pluginRegistry is null)
            return [];

        var folders = new List<PluginSkillFolder>();
        foreach (var plugin in _pluginRegistry.GetLoadedPlugins())
        {
            if (plugin.Status != PluginLoadStatus.Loaded)
                continue;

            foreach (var skillPath in plugin.SkillPaths)
            {
                if (string.IsNullOrWhiteSpace(skillPath))
                    continue;
                folders.Add(new PluginSkillFolder(
                    PathScope.Normalize(skillPath), PluginSkillFolder.Spell(skillPath), plugin.Name));
            }
        }

        return folders;
    }
}
