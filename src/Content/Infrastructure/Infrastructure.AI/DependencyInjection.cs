using Application.AI.Common.Evaluation.Interfaces;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Agent;
using Application.AI.Common.Interfaces.Compression;
using Application.AI.Common.Interfaces.Agents;
using Application.AI.Common.Interfaces.Bundles;
using Application.AI.Common.Interfaces.Compaction;
using Application.AI.Common.Interfaces.Config;
using Application.AI.Common.Interfaces.Context;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Interfaces.Hooks;
using Application.AI.Common.Interfaces.MetaHarness;
using Application.AI.Common.Interfaces.Plugins;
using Application.AI.Common.Interfaces.Skills;
using Application.AI.Common.Services.Bundles;
using Application.AI.Common.Services.Plugins;
using Application.AI.Common.Interfaces.Prompts;
using Application.AI.Common.Interfaces.Routing;
using Application.AI.Common.Interfaces.Tools;
using Application.AI.Common.Interfaces.Traces;
using Application.Common.Factories;
using Application.Common.Interfaces.Common;
using Microsoft.Extensions.Caching.Memory;
using Domain.Common.Config;
using Domain.Common.Helpers;
using Domain.Common.Workflow;
using Infrastructure.AI.Agents;
using Infrastructure.AI.Audit;
using Infrastructure.AI.BackgroundServices;
using Infrastructure.AI.Bundles;
using Infrastructure.AI.Compaction;
using Infrastructure.AI.Compaction.Strategies;
using Infrastructure.AI.Tools.GitOps;
using Infrastructure.AI.Tools.Iac;
using Infrastructure.AI.Tools.Workspace;
using Infrastructure.AI.Compression;
using Infrastructure.AI.Compression.Strategies;
using Infrastructure.AI.Config;
using Infrastructure.AI.ContentSafety;
using Infrastructure.AI.Factories;
using Infrastructure.AI.Generators;
using Infrastructure.AI.Governance;
using Infrastructure.AI.Routing.Evaluation;
using Infrastructure.AI.Hooks;
using Infrastructure.AI.MetaHarness;
using Infrastructure.AI.Plugins;
using Infrastructure.AI.Prompts;
using Infrastructure.AI.Prompts.Sections;
using Infrastructure.AI.Security;
using Infrastructure.AI.Skills;
using Infrastructure.AI.StateManagement;
using Infrastructure.AI.Routing;
using Infrastructure.AI.Tools;
using Infrastructure.AI.Traces;
using Domain.Common.Config.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Application.AI.Common.Extensions;

namespace Infrastructure.AI;

/// <summary>
/// Dependency injection configuration for the Infrastructure.AI layer.
/// Registers tool implementations, service wrappers, AI infrastructure services,
/// and optional Azure AI Foundry persistent agents support.
/// </summary>
/// <remarks>
/// <para>
/// This is a partial class split across multiple files by concern:
/// <list type="bullet">
///   <item><description><c>DependencyInjection.cs</c> — entry point and core services</description></item>
///   <item><description><c>DependencyInjection.Tools.cs</c> — tool registrations and AI client setup</description></item>
///   <item><description><c>DependencyInjection.Governance.cs</c> — permissions, escalation, resilience</description></item>
///   <item><description><c>DependencyInjection.Planner.cs</c> — planner DB, step executors, sandbox</description></item>
///   <item><description><c>DependencyInjection.Quality.cs</c> — drift detection and learnings</description></item>
///   <item><description><c>DependencyInjection.Egress.cs</c> — per-skill egress policy + AntiSSRF</description></item>
///   <item><description><c>DependencyInjection.IncidentResponse.cs</c> — incident-response plan registry + ambient context</description></item>
/// </list>
/// </para>
/// Called from the Presentation composition root after Application dependencies:
/// <code>
/// services.AddApplicationCommonDependencies(appConfig);
/// services.AddApplicationAIDependencies();
/// services.AddInfrastructureAIDependencies(appConfig);
/// </code>
/// </remarks>
public static partial class DependencyInjection
{
    /// <summary>
    /// Registers all Infrastructure.AI dependencies into the service collection.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="appConfig">
    /// The fully bound application configuration. Used to extract allowed base paths
    /// for the file system service and to configure Azure AI Foundry persistent agents.
    /// </param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddInfrastructureAIDependencies(
        this IServiceCollection services,
        AppConfig appConfig)
    {
        // --- Core cross-cutting services ---

        // Owner-only directory creation — the internal OwnerOnlyDirectoryHelper's public DI-facing
        // seam for callers outside this assembly (Application.Core, Application.Common,
        // Infrastructure.AI.RAG, Infrastructure.Observability), which cannot see it directly (#671,
        // #672, #673, #738). No constructor dependencies (see the interface's own remarks on why), so
        // this can never participate in an ILoggerFactory construction cycle regardless of what
        // resolves it. TryAdd, not Add: Infrastructure.Observability's own DI module also registers
        // this interface (also via TryAdd) so either module can be wired first — a code review on #738
        // found a plain Add here made that safety one-directional rather than order-independent, since
        // whichever module ran second would add a redundant second descriptor instead of no-op'ing.
        services.TryAddSingleton<IOwnerOnlyDirectoryCreator, Helpers.OwnerOnlyDirectoryCreator>();

        // Secret redaction — applied at all persistence boundaries (traces, snapshots, manifests)
        services.AddSingleton<ISecretRedactor, PatternSecretRedactor>();

        // Snapshot builder — captures live harness config into a redacted, hashed snapshot
        services.AddSingleton<ISnapshotBuilder, ActiveConfigSnapshotBuilder>();

        // Candidate repository — filesystem-backed persistence with atomic writes and JSONL index
        services.AddSingleton<IHarnessCandidateRepository, FileSystemHarnessCandidateRepository>();

        // Execution trace store — filesystem-backed per-run trace artifact persistence
        services.AddSingleton<IExecutionTraceStore, FileSystemExecutionTraceStore>();
        services.AddRetainedPersonalData<IExecutionTraceStore>("execution traces");

        // Trace runs idle past MetaHarness:TraceRetention, and observability sessions idle past Observability:Retention,
        // are deleted (#901). Both resolve their store and do nothing when it keeps nothing.
        services.AddHostedService<Traces.ExecutionTraceRetentionService>();
        services.AddHostedService<BackgroundServices.ObservabilityRetentionService>();
        services.AddHostedService<BackgroundServices.LogRunRetentionService>();

        // Security-review finding (#574): the page-fetch cache below must NOT be the ambient app-wide
        // IMemoryCache (AgentConversationCache and any future consumer also share that instance) — a
        // dedicated, size-bounded cache confines the blast radius of a pathological fetch pattern to
        // this one store instead of competing for an unbounded shared pool. SizeLimit is in CHARACTERS
        // (the same unit RetrievePageAsync sets as each entry's Size), not bytes; sized to comfortably
        // hold several concurrent full-size spills (MaxSpillChars defaults to 5,000,000) without
        // letting a model-driven fetch loop across many distinct (scopeId, resultId) pairs pin an
        // unbounded amount of managed memory for the cache's 5-minute sliding window.
        services.AddKeyedSingleton<IMemoryCache>(
            "tool-result-page-cache",
            (_, _) => new MemoryCache(new MemoryCacheOptions { SizeLimit = 50_000_000 }));

        // Tool result store — used by ToolCallAdmissionPipeline and ToolOutputCompressionBehavior to
        // off-load large tool results so they don't dominate the context window. Filesystem-backed by
        // default; consumers can override with a different IToolResultStore after this call.
        services.AddSingleton<IToolResultStore, Context.FileSystemToolResultStore>();
        services.AddPersonalDataEraser<IToolResultStore>();
        services.AddPersonalDataExporter<IToolResultStore>();

        // Retention sweep for the store above (#559) — unconditional registration, Enabled read live
        // per tick, matching ConversationBudgetRetentionService's own registration convention. A
        // consumer that overrides IToolResultStore above still gets a sweeper; it simply prunes
        // whatever that implementation considers expired.
        services.AddHostedService<Context.ToolResultRetentionService>();

        // --- Tools and AI clients ---

        RegisterAIClients(services, appConfig);
        RegisterAIFoundryAgents(services, appConfig);

        // Resolve relative paths from the exe directory (AppContext.BaseDirectory), not CWD.
        // This ensures appsettings entries like "../../../../../../.." navigate correctly
        // from bin/Debug/net10.0/ up to the repository root regardless of launch CWD.
        // Done as text only, because nothing has checked yet where these paths lead.
        var exeDir = AppContext.BaseDirectory;
        var resolvedSandboxBasePaths = appConfig.Infrastructure.FileSystem.AllowedBasePaths
            .Select(p => Path.IsPathRooted(p) ? p : PathSyntax.GetFullPathWithoutLookup(p, exeDir))
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct()
            .ToArray();
        var resolvedLogsBasePath = appConfig.Logging.LogsBasePath is { Length: > 0 } lp
            ? PathSyntax.GetFullPathWithoutLookup(lp, exeDir)
            : string.Empty;
        var allowedBasePaths = resolvedSandboxBasePaths
            .Append(resolvedLogsBasePath)
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct()
            .ToArray();

        // Ensure each configured sandbox base path exists so the file-system tool can read/list an
        // out-of-box 'workspace' directory instead of failing on a missing folder. Idempotent for
        // pre-existing paths (repo root, logs). A genuinely uncreatable path is a misconfiguration
        // and surfaces loudly at startup rather than being silently masked.
        //
        // Every path is checked before anything is created, because creating a directory follows the
        // links in its path and so could contact a network place nobody listed. A path that cannot be
        // inspected, or that leads to such a place, is skipped here and logged when the host starts.
        //
        // LogsBasePath is deliberately NOT created via the plain loop below (#672): unlike
        // AllowedBasePaths, which are genuinely agent-directed file-system-tool roots, this is
        // harness-internal structured/file log output — the same sensitivity argument #527/#640/#660
        // make for receipts and audit logs applies directly. Kept as two SEPARATE source lists
        // (resolvedSandboxBasePaths vs. resolvedLogsBasePath) rather than one merged list filtered by
        // string comparison (/code-review finding: an OrdinalIgnoreCase skip-check against a
        // Distinct()-deduplicated list, which defaults to ordinal/case-sensitive, could silently skip
        // creating an unrelated AllowedBasePaths entry that merely resembled LogsBasePath in case on a
        // case-sensitive filesystem) — LogsBasePath still ends up IN allowedBasePaths below (and
        // therefore in the tool's own allow-list passed to RegisterToolServices) so the agent can still
        // read its own logs through the file-system tool; only which API creates the directory changes.
        //
        // Created BEFORE the sandbox loop, not after (/code-review finding). OwnerOnlyDirectoryHelper.Create
        // now retroactively reasserts owner-only mode even on a path that already exists (#670), so the
        // original risk this ordering guarded against — a misconfiguration making LogsBasePath resolve to
        // the same path as an AllowedBasePaths entry, with the plain loop creating it first at the BCL's
        // loose default and the owner-only call afterward silently doing nothing — no longer applies
        // either order. Kept first anyway: it means the security-sensitive path is never momentarily
        // world-readable even between the two calls, and it's free to keep once #670's fix already exists.
        var rootDirectories = new SandboxRootDirectories(allowedBasePaths);
        if (!string.IsNullOrEmpty(resolvedLogsBasePath)
            && rootDirectories.TryLocate(resolvedLogsBasePath, out var logsDirectory))
        {
            // Off Windows, the helper refuses a path that ends in a link. It can only do that if it is
            // given the path as configured, not the place the link leads to.
            Helpers.OwnerOnlyDirectoryHelper.Create(
                OperatingSystem.IsWindows() ? logsDirectory : resolvedLogsBasePath);
        }

        foreach (var basePath in resolvedSandboxBasePaths)
        {
            if (rootDirectories.TryLocate(basePath, out var directory))
                Directory.CreateDirectory(directory);
        }

        RegisterToolServices(services, appConfig, allowedBasePaths);

        // Governed skill-training proposer and its read-only evidence tool (#843).
        RegisterSkillTrainingServices(services, appConfig);

        // Workspace skill pack — read_file, write_file (submits ChangeProposal), list_files,
        // run_tests, run_lint. Ambient IWorkspaceContextAccessor flows the sandbox-injected
        // working-copy path. Registered unconditionally so any consumer that enables the
        // workspace-skill plugin sees the keyed-DI tool entries available.
        services.AddWorkspaceSkillTools();

        // GitOps skill pack — detect_drift, cluster_health, propose_remediation (submits
        // ChangeProposal), k8sgpt_analyze. Flux + Argo CD controllers behind IGitOpsController;
        // the active one is selected by AppConfig.AI.GitOps.ActiveController. Registered
        // unconditionally; GitOpsStartupValidator fails the host loud when Enabled with bad config.
        services.AddGitOpsSkillTools();

        // IaC skill pack — iac_generate (scaffold), iac_plan (validate+plan), iac_scan (Checkov/tfsec/ARM-TTK).
        // Terraform + Bicep generators behind IIacGenerator, keyed by backend. All CLI work runs inside the
        // PR-3 sandbox; the skill never deploys. Registered unconditionally; IacStartupValidator fails the host
        // loud when Enabled with bad config. The IaC validator swap happens after RegisterChangesServices below.
        services.AddIacSkillTools();

        // Chat client factory — creates IChatClient from Azure OpenAI / OpenAI / AI Inference / Persistent Agents
        services.AddSingleton<IChatClientFactory, ChatClientFactory>();

        // --- Content safety and audit ---

        RegisterContentSafety(services);
        services.AddHostedService<DataAtRest.DataAtRestStartupCheck>();
        services.AddSingleton<IAuditSink, StructuredLogAuditSink>();

        // The durable proof of every erasure, data export and document removal (#969). The log sink above keeps its line
        // for operators' log tooling; that line is deleted with the logs, this record is kept with the other audit trails.
        // RegisterAuditChainVerification adds it to scheduled verification.
        services.TryAddSingleton(TimeProvider.System); // picks the trail's day-file
        services.AddSingleton<Application.Core.Compliance.IComplianceAuditTrail, JsonlComplianceAuditTrail>();
        services.AddRetainedPersonalData<Application.Core.Compliance.IComplianceAuditTrail>("compliance audit trail");
        // The compliance report reads the same trail back (#1000); the existing singleton, not a second writer of the chain.
        // A replacement trail that cannot be read back makes the report say so, rather than fail it.
        services.AddSingleton<Application.Core.Compliance.IComplianceAuditRecords>(sp =>
            sp.GetRequiredService<Application.Core.Compliance.IComplianceAuditTrail>() as Application.Core.Compliance.IComplianceAuditRecords
            ?? new UnreadableComplianceAuditRecords());
        // A record any audit trail could not append is held beside it; this writes it in on start and every minute
        // (#995, #1001). It replays every registered IVerifiableAuditChain that holds records, governance's included.
        services.AddHostedService<AuditRecordReplayService>();

        // --- Skills and agents ---

        // Reader + parser + registry as one unit — see AddSkillDiscovery for why they must not be
        // registered piecemeal, and why the reader is a separate sandbox from IFileSystemService.
        services.AddSkillDiscovery();

        // Reload seam (#709, mirrors #705's IAgentRegistryRefresher) — same singleton instance
        // ISkillMetadataRegistry resolves to (skills have no per-bundle-run overlay decorator the
        // way agents do, so this is a direct forward, not routed around one), so an
        // invalidate/refresh is immediately visible to every reader. Registered unconditionally:
        // resolving it costs nothing until something actually calls Invalidate/Refresh — the
        // watcher below is what does that automatically, and the operator refresh command does it
        // on demand.
        services.AddSingleton<ISkillRegistryRefresher>(sp => sp.GetRequiredService<SkillMetadataRegistry>());

        // Automatic half of #709: watches the configured skill paths and invalidates the registry
        // on change. Self-disables from AI:Skills:WatchForChanges (default true) — see
        // SkillManifestWatcherService's own remarks for why it is safe to register unconditionally
        // (no filesystem work happens before ExecuteAsync runs).
        services.AddHostedService<SkillManifestWatcherService>();

        // The owned-skill store and agent registry are decorated so a bundle run can resolve its
        // ephemeral agent and owned skills from an ambient overlay ahead of the persistent registries,
        // without those definitions ever being written into them. The decorators are behaviour-neutral
        // pass-throughs whenever no overlay is active — i.e. on every non-bundle code path.
        services.AddSingleton<AgentOwnedSkillStore>();
        services.AddSingleton<IAgentOwnedSkillStore>(sp =>
            new OverlayAwareAgentOwnedSkillStore(sp.GetRequiredService<AgentOwnedSkillStore>()));

        services.AddSingleton<AgentMetadataParser>();
        services.AddSingleton<AgentMetadataRegistry>();
        services.AddSingleton<IAgentMetadataRegistry>(sp =>
            new OverlayAwareAgentMetadataRegistry(sp.GetRequiredService<AgentMetadataRegistry>()));

        // Reload seam (#705) — same singleton instance IAgentMetadataRegistry resolves to (NOT the
        // overlay decorator above: a reload is a host-level lifecycle operation, not something a
        // per-bundle-run overlay participates in), so an invalidate/refresh is immediately visible
        // to every reader. Registered unconditionally: resolving it costs nothing until something
        // actually calls Invalidate/Refresh — the watcher below is what does that automatically, and
        // the operator refresh command does it on demand.
        services.AddSingleton<IAgentRegistryRefresher>(sp => sp.GetRequiredService<AgentMetadataRegistry>());

        // Automatic half of #705: watches the configured agent paths and invalidates the registry on
        // change. Self-disables from AI:Agents:WatchForChanges (default true) — see
        // AgentManifestWatcherService's own remarks for why it is safe to register unconditionally
        // (no filesystem work happens before ExecuteAsync runs).
        services.AddHostedService<AgentManifestWatcherService>();

        // --- Bundle execution (staging) ---
        // Off by default (AI:BundleExecution:Enabled). The staging service is passive — it does nothing
        // until an ingest call reaches it — so it is registered unconditionally; the run/API surface that
        // invokes it is gated in a later layer. Wired to the SAME IBundleOwnedMcpServerRegistry instance
        // McpConnectionManager (Infrastructure.AI.MCP) reads — deliberately NOT the trusted, AIConfig-bound
        // McpServersConfig PluginLoader (below) writes into; see IBundleOwnedMcpServerRegistry's own doc
        // comment for why.
        // TryAddSingleton<TService, TImplementation> (not AddSingleton) — also registered by
        // AddMcpClientDependencies, so call order between the two extension methods is irrelevant, and
        // BOTH sites must register against the SAME service type (the interface) or they silently produce
        // two separate singleton instances, defeating the isolation guarantee this registry exists for
        // (#374).
        services.TryAddSingleton<IBundleOwnedMcpServerRegistry, BundleOwnedMcpServerRegistry>();
        services.AddSingleton<IBundleStagingService>(sp => new BundleStagingService(
            sp.GetRequiredService<IOptionsMonitor<AppConfig>>(),
            sp.GetRequiredService<AgentMetadataParser>(),
            sp.GetRequiredService<SkillMetadataParser>(),
            sp.GetRequiredService<ISkillFileReader>(),
            sp.GetRequiredService<IPluginManifestReader>(),
            sp.GetRequiredService<IBundleOwnedMcpServerRegistry>(),
            sp.GetRequiredService<ILogger<BundleStagingService>>()));

        // Capability-envelope resolver — maps the calling credential to its configured per-caller grant.
        // Passive like staging: it only reads config when asked, so it is registered unconditionally and
        // the run/API surface that consults it is gated in a later layer.
        services.AddSingleton<ICapabilityEnvelopeResolver, CapabilityEnvelopeResolver>();

        // --- Bundle execution (async job + handle lifecycle) ---
        // In-memory, TTL'd stores + the FIFO dispatch queue. The handle store owns the on-disk lifetime of
        // every staged bundle and is IDisposable, so it is registered by its concrete type and exposed
        // through the interface via the same singleton — one instance both holds handles and is disposed
        // (deleting remaining staging directories) on host shutdown.
        services.AddSingleton<InMemoryBundleHandleStore>();
        services.AddSingleton<IBundleHandleStore>(sp => sp.GetRequiredService<InMemoryBundleHandleStore>());
        services.AddSingleton<IBundleRunJobStore, InMemoryBundleRunJobStore>();

        // Both name the caller, so erasure removes the person's (keeping what a run in flight uses, which the receipt
        // lists) and their copy includes them (#990).
        services.AddPersonalDataEraser<IBundleRunJobStore>();
        services.AddPersonalDataExporter<IBundleRunJobStore>();
        services.AddSingleton<Application.AI.Common.Interfaces.Compliance.IKeptRunSource>(sp => sp.GetRequiredService<IBundleRunJobStore>());
        services.AddPersonalDataEraser<IBundleHandleStore>();
        services.AddPersonalDataExporter<IBundleHandleStore>();
        services.AddSingleton<Application.AI.Common.Interfaces.Compliance.IKeptRunSource>(sp => sp.GetRequiredService<IBundleHandleStore>());
        services.AddSingleton<IBundleRunDispatchQueue, InMemoryBundleRunDispatchQueue>();

        // The shared engine that drives a run to terminal under its envelope + overlay. Both the background
        // dispatcher and the streaming endpoint resolve it, so the security-critical ambient arming lives in
        // exactly one place. Stateless singleton — it opens a fresh DI scope per run.
        services.AddSingleton<IBundleRunExecutor, BundleRunExecutor>();

        // Background workers. Both are passive when no bundle is registered/run: the dispatcher awaits an
        // empty channel and the sweeper sweeps empty stores, so — like the staging service — they are
        // registered unconditionally and cost nothing until the (config-gated) run surface feeds them.
        services.AddHostedService<BundleRunBackgroundService>();
        services.AddHostedService<BundleWorkspaceCleanupService>();

        // --- Plugins ---

        services.AddSingleton<IPluginManifestReader, PluginManifestReader>();
        services.AddSingleton<IPluginRegistry, PluginRegistry>();

        // PluginLoader mutates the SkillsConfig / McpServersConfig it is given. To make those
        // mutations observable, it must be handed the SAME instances the downstream consumers
        // read at runtime:
        //   - SkillMetadataRegistry reads IOptionsMonitor<AppConfig>.CurrentValue.AI.Skills
        //   - McpConnectionManager is built from IOptionsMonitor<AIConfig>.CurrentValue.McpServers
        // These two monitors bind independent object graphs (AppConfig vs the AppConfig:AI section
        // bound as AIConfig), so the loader is wired to the live instance behind each monitor.
        // OptionsMonitor caches CurrentValue per name until a config reload, so in-place mutation
        // of the cached instance is seen by every later reader of the same monitor.
        services.AddSingleton<IPluginLoader>(sp => new PluginLoader(
            sp.GetRequiredService<IOptionsMonitor<AppConfig>>().CurrentValue.AI.Skills,
            sp.GetRequiredService<IOptionsMonitor<Domain.Common.Config.AI.AIConfig>>().CurrentValue.McpServers,
            sp.GetRequiredService<ILogger<PluginLoader>>()));

        // Startup driver: resolves every declared plugin into the live config + registry before
        // the first (lazy) skill/MCP discovery. Empty Packages list is a clean no-op.
        services.AddHostedService<PluginStartupLoader>();

        // #824: refuse to boot when the file-system tool may write into a directory the skill or agent
        // registry scans, since a model-written AGENT.md/SKILL.md there would be registered live. Placed
        // AFTER PluginStartupLoader on purpose: hosted services start in registration order, and plugins
        // append their skill directories to the live configuration there, so the discovery roots are read
        // at StartAsync (not captured here) and only complete once the loader has run. The allowed paths
        // are handed over by value so the assertion covers exactly what FileSystemService enforces.
        services.AddHostedService(sp =>
        {
            var liveConfig = sp.GetRequiredService<IOptionsMonitor<AppConfig>>();
            return new FileSystemDiscoveryOverlapStartupValidator(
                allowedBasePaths,
                () => Skills.SkillContentRoots.ConfiguredAll(liveConfig.CurrentValue),
                sp.GetRequiredService<ILogger<FileSystemDiscoveryOverlapStartupValidator>>());
        });

        // #524: a plugin's AllowedTools/DeniedTools entry that matches no real tool is a silent
        // no-op today — worst for DeniedTools, documented as bypass-immune. The tracker resolves
        // MCP-sourced entries lazily as servers are organically discovered (McpToolProvider);
        // the startup validator below only needs to run AFTER PluginStartupLoader (registration
        // order = StartAsync order in the Generic Host) so IPluginRegistry is already populated.
        services.AddSingleton<IPluginToolBoundaryTracker, PluginToolBoundaryTracker>();
        services.AddHostedService(sp =>
        {
            // Reuses the same bounded key set FirstPartyToolLookup already built (/simplify finding:
            // re-scanning `services` here duplicated that scan and needlessly kept the whole
            // IServiceCollection reachable through this factory's closure for the process lifetime).
            // Copied into a fresh OrdinalIgnoreCase set rather than used directly: FirstPartyToolLookup's
            // own set is Ordinal (case-sensitive, by design — see its registration), and this existence
            // check has always matched a boundary entry case-insensitively.
            var firstPartyToolNames = new HashSet<string>(
                sp.GetRequiredService<Application.AI.Common.Services.Tools.FirstPartyToolLookup>()
                    .RegisteredFirstPartyToolKeys,
                StringComparer.OrdinalIgnoreCase);

            return new PluginToolBoundaryStartupValidator(
                sp.GetRequiredService<IPluginRegistry>(),
                sp.GetRequiredService<IPluginToolBoundaryTracker>(),
                firstPartyToolNames.Contains,
                sp.GetRequiredService<IOptionsMonitor<Domain.Common.Config.AI.AIConfig>>(),
                sp.GetRequiredService<Application.AI.Common.Interfaces.IMcpToolProvider>(),
                sp.GetRequiredService<ILogger<PluginToolBoundaryStartupValidator>>());
        });

        // --- Tool execution ---

        services.AddSingleton<IToolConcurrencyClassifier, ToolConcurrencyClassifier>();
        services.AddTransient<IToolExecutionStrategy, BatchedToolExecutionStrategy>();

        // --- State management ---

        services.AddSingleton<IStateMarkdownGenerator, StateMarkdownGenerator>();
        // Use the self-contained 3-parameter constructor explicitly. CompositeStateManager also has
        // a 4-parameter constructor that takes an IStateManager 'inner' (for manual decoration); the
        // container's greedy selection would otherwise pick it and — because IStateManager is bound to
        // CompositeStateManager below — recurse into itself, deadlocking the singleton on first resolve.
        services.AddSingleton<CompositeStateManager>(sp => new CompositeStateManager(
            sp.GetRequiredService<ILogger<CompositeStateManager>>(),
            sp.GetRequiredService<IStateMarkdownGenerator>(),
            sp.GetRequiredService<IOptionsMonitor<InfrastructureConfig>>()));
        services.AddSingleton<IStateManager>(sp => sp.GetRequiredService<CompositeStateManager>());

        // The two stores the composite writes through, resolvable on their own so the erasure receipt lists them with
        // their live period and the retention sweep reaches them (#901). Either is null when the composite runs without it,
        // and both are when a host replaces IStateManager, so the receipt does not list a store nothing writes.
        services.AddSingleton(sp => (sp.GetRequiredService<IStateManager>() as CompositeStateManager)?.Checkpoints!);
        services.AddSingleton(sp => (sp.GetRequiredService<IStateManager>() as CompositeStateManager)?.Markdown!);
        services.AddRetainedPersonalData<StateManagement.Checkpoints.JsonCheckpointStateManager>("workflow state");
        services.AddRetainedPersonalData<MarkdownCheckpointDecorator>("workflow state documents");
        services.AddHostedService<StateManagement.WorkflowStateRetentionService>();

        // --- Hooks ---

        services.AddSingleton<IHookRegistry, InMemoryHookRegistry>();
        services.AddTransient<IHookExecutor, CompositeHookExecutor>();

        // --- System prompt composition ---

        services.AddSystemPromptComposition();

        // --- Context compaction ---

        services.AddSingleton<IAutoCompactStateMachine, AutoCompactStateMachine>();
        services.AddSingleton<IContextCompactionService, ContextCompactionService>();
        services.AddTransient<ICompactionStrategyExecutor, FullCompactionStrategy>();
        services.AddTransient<ICompactionStrategyExecutor, PartialCompactionStrategy>();
        services.AddTransient<ICompactionStrategyExecutor, MicroCompactionStrategy>();

        // --- Subagent orchestration ---

        services.AddSingleton<ISubagentToolResolver, SubagentToolResolver>();
        services.AddSingleton<IAgentMailbox, InMemoryAgentMailbox>();
        services.AddSingleton<ISubagentProfileRegistry, BuiltInSubagentProfiles>();

        // --- Delegation and supervision ---

        // Concrete with the interface forwarding to it, so the retention sweep and every caller share one instance and one
        // set of file locks. Session files idle past Subagent:DelegationRetention are deleted (#901).
        services.AddSingleton<JsonlDelegationStore>();
        services.AddSingleton<IDelegationStore>(sp => sp.GetRequiredService<JsonlDelegationStore>());
        services.AddRetainedPersonalData<IDelegationStore>("agent delegation records");
        services.AddHostedService<DelegationRetentionService>();

        // Cross-session memories unused past Rag:CrossSessionMemory:Retention are deleted (#901). Registered whether or not
        // the memory store is: it sweeps only the built-in store, and only when one is registered.
        services.AddHostedService<Memory.CrossSessionMemoryRetentionService>();
        services.AddKeyedSingleton<ISupervisorStrategy>("capability-match", (sp, _) =>
            new CapabilityMatchStrategy(sp.GetRequiredService<IOptionsMonitor<AppConfig>>()));
        services.AddSingleton<ISupervisor, CapabilityMatchSupervisor>();

        // Second ISupervisorStrategy implementation, keyed separately — scores a cold, un-owned
        // request by AGENT.md description/tag overlap instead of tool coverage. Consumed by
        // IAgentRouter (front-door agent routing), registered below with the rest of routing.
        services.AddKeyedSingleton<ISupervisorStrategy, AgentMatchStrategy>("agent-match");

        // --- Config discovery ---

        services.AddTransient<IConfigDiscoveryService, DirectoryWalkConfigDiscovery>();

        // --- Meta-harness services ---

        services.AddScoped<IHarnessProposer, OrchestratedHarnessProposer>();
        services.AddScoped<IEvaluationService, AgentEvaluationService>();
        services.AddScoped<IRegressionSuiteService, FileSystemRegressionSuiteService>();

        // --- Agent identity (credential providers, resolver, RBAC validator) ---

        RegisterIdentityServices(services);

        // --- ChangeProposal pipeline (orchestrator, audit, evidence, 4 gates,
        //     NotConfigured defaults). Inert until AppConfig.AI.Changes.Enabled. ---

        RegisterChangesServices(services);

        // --- Swap the IaC NotConfiguredValidator placeholder (registered inside
        //     RegisterChangesServices, keyed by ChangeTargetKind.IacDeployment) for
        //     the real IacChangeProposalValidator. Must run AFTER RegisterChangesServices
        //     so the placeholder exists to remove. See RegisterIacValidator. ---

        RegisterIacValidator(services);

        // --- Egress layer (per-skill allowlist policy + AntiSSRF terminal
        //     handler + JSONL audit + named HttpClient "egress"). Inert until
        //     AppConfig.AI.Egress.Enabled. ---

        RegisterEgressServices(services);

        // --- Incident-response plan registry (PR-5). Inert until a consumer
        //     declares plans under AppConfig.AI.IncidentResponse. ---

        RegisterIncidentResponseServices(services);

        // --- Content capture (PR-11). Per-attribute capture policy, default
        //     regex redaction filter, startup validator. Inert until the
        //     consumer flips AppConfig.AI.Telemetry.ContentCapture.Enabled. ---

        RegisterContentCaptureServices(services);

        // --- Magentic orchestration (PR-6). Span emitter + HITL bridge +
        //     change-proposal router. Inert until IMagenticOrchestrator.RunAsync
        //     is invoked. ---

        RegisterMagenticServices(services);

        // --- A2A surface (PR-7). Caller + callee dispatch, identity
        //     propagation, OTel span linking, and pluggable auth
        //     (in-process vs cross-process mTLS+JWT). Transport selected by
        //     AppConfig.AI.A2A.Surface.Transport. ---

        RegisterA2AServices(services);

        // --- Governance (permissions, escalation, resilience) ---

        RegisterGovernanceServices(services);

        // --- Durable governance state (SQLite store for pending escalations and
        //     change proposals). Passive until AppConfig.AI.Governance.DurableState
        //     opts in; the escalation service and IChangeProposalStore selection
        //     resolve its stores at first use. ---

        RegisterGovernanceStateServices(services, appConfig);
        RegisterEscalationServices(services);
        RegisterResilienceServices(services, appConfig);

        // --- Quality loop (drift detection, learnings) ---

        RegisterDriftDetectionServices(services);
        RegisterLearningsServices(services, appConfig);
        RegisterWorkMemorySynthesisServices(services, appConfig);

        // --- Audit-chain verification (scheduled tamper-evidence check over all
        //     hash-chained JSONL audit logs). Must run after the four audit writers
        //     above are registered. Hosted service gated on AppConfig.AI.Audit. ---

        RegisterAuditChainVerification(services, appConfig);

        // --- Conversation transcripts (shared by every host that runs a conversation) ---

        RegisterConversationStore(services, appConfig);

        // --- Planner and sandbox ---

        RegisterPlannerDbContext(services, appConfig);
        RegisterScheduleDbContext(services, appConfig);
        RegisterPlannerServices(services);

        // --- Loaded documents: when each was last loaded, and the optional age limit (#901) ---

        RegisterDocumentRetention(services, appConfig);

        // --- Erasure journal: what an unfinished erasure request read, so it can be retried (#907) ---

        RegisterErasureJournal(services, appConfig);
        RegisterSandboxServices(services);

        services.AddOptions<Planner.PlannerOptions>()
            .Configure<IOptionsMonitor<AppConfig>>((opts, app) =>
            {
                var cfg = app.CurrentValue.AI.AgentFramework;
                if (!string.IsNullOrEmpty(cfg.DefaultDeployment))
                    opts.GenerationModel = cfg.DefaultDeployment;
                opts.ClientType = cfg.ClientType;
            });

        // --- Unified model routing ---

        // ModelRouter falls back to this when AppConfig:AI:ModelRouting:Tiers has no entries
        // (#599) — routing every call to the primary AgentFramework client instead of throwing
        // "Sequence contains no elements" at the first routed call.
        services.AddSingleton(Options.Create(appConfig.AI.AgentFramework));
        services.AddSingleton(Options.Create(appConfig.AI.ModelRouting));
        services.AddSingleton(Options.Create(appConfig.AI.KnowledgeBridge));
        services.AddSingleton<ITaskComplexityHeuristic, TaskComplexityHeuristic>();
        services.AddSingleton<IEscalationTracker, EscalationTracker>();
        services.AddSingleton<ITaskComplexityClassifier, TaskComplexityClassifier>();
        services.AddSingleton<IModelRouter, ModelRouter>();

        // Eval probe exposing the task-complexity router to the routing-accuracy scorecard.
        services.AddSingleton<IRouterEvalProbe, TaskComplexityRouterProbe>();

        // Request-intent classifier + front-door agent router. Sibling to the complexity
        // classifier above — classifies WHAT KIND of request this is, consumed by
        // IAgentRouter to help decide WHICH AGENT should own an incoming conversation.
        services.AddSingleton<IRequestIntentClassifier, RequestIntentClassifier>();
        services.AddSingleton<IAgentRouter, AgentRouter>();

        // Eval probe exposing the request-intent classifier to the routing-accuracy scorecard.
        services.AddSingleton<IRouterEvalProbe, RequestIntentRouterProbe>();

        // --- Tool output compression ---

        services.AddSingleton(Options.Create(appConfig.AI.ToolOutputCompression));
        services.AddTransient<ICompressionStrategy, JsonCompressionStrategy>();
        services.AddTransient<ICompressionStrategy, StructuredTextCompressionStrategy>();
        services.AddTransient<ICompressionStrategy, FreeTextCompressionStrategy>();
        services.AddTransient<IToolOutputCompressor, ToolOutputCompressor>();

        return services;
    }
}
