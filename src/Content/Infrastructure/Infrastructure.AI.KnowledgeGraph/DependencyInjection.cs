using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Interfaces.KnowledgeGraph;
using Application.AI.Common.Interfaces.Learnings;
using Application.AI.Common.Interfaces.RAG;
using Application.AI.Common.Interfaces.SkillEvidence;
using Application.AI.Common.Interfaces.Skills;
using Application.AI.Common.Interfaces.WorkMemory;
using Application.AI.Common.Extensions;
using Domain.Common.Config;
using Domain.Common.Config.AI.SkillEvidence;
using Infrastructure.AI.KnowledgeGraph.Audit;
using Infrastructure.AI.KnowledgeGraph.Compliance;
using Infrastructure.AI.KnowledgeGraph.InMemory;
using Infrastructure.AI.KnowledgeGraph.Neo4j;
using Infrastructure.AI.KnowledgeGraph.PostgreSql;
using Infrastructure.AI.KnowledgeGraph.Feedback;
using Infrastructure.AI.KnowledgeGraph.Memory;
using Infrastructure.AI.KnowledgeGraph.Provenance;
using Infrastructure.AI.KnowledgeGraph.Scoping;
using Infrastructure.AI.KnowledgeGraph.Skills;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Application.AI.Common.Interfaces.Compliance;
using Application.AI.Common.Services.Compliance;

namespace Infrastructure.AI.KnowledgeGraph;

/// <summary>
/// Dependency injection extensions for the knowledge graph infrastructure.
/// Registers graph store backends with keyed DI for provider selection.
/// </summary>
public static partial class DependencyInjection
{
    /// <summary>
    /// Adds knowledge graph infrastructure services to the service collection.
    /// Registers <see cref="IKnowledgeGraphStore"/> implementations keyed by provider
    /// name (<c>"in_memory"</c>, <c>"postgresql"</c>, <c>"neo4j"</c>) and resolves
    /// the default from <c>AppConfig.AI.Rag.GraphRag.GraphProvider</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="appConfig">The application configuration.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddKnowledgeGraphDependencies(
        this IServiceCollection services,
        AppConfig appConfig)
    {
        services.AddKeyedSingleton<IKnowledgeGraphStore>("in_memory", (sp, _) =>
            new InMemoryGraphStore(
                sp.GetRequiredService<ILogger<InMemoryGraphStore>>()));

        services.AddKeyedSingleton<IKnowledgeGraphStore>("postgresql", (sp, _) =>
            new PostgreSqlGraphStore(
                sp.GetRequiredService<IOptionsMonitor<AppConfig>>(),
                sp.GetRequiredService<ILogger<PostgreSqlGraphStore>>()));

        services.AddKeyedSingleton<IKnowledgeGraphStore>("neo4j", (sp, _) =>
            new Neo4jGraphStore(
                sp.GetRequiredService<IOptionsMonitor<AppConfig>>(),
                sp.GetRequiredService<ILogger<Neo4jGraphStore>>()));

        // Backward compat: "managed_code" maps to "in_memory"
        services.AddKeyedSingleton<IKnowledgeGraphStore>("managed_code", (sp, _) =>
            sp.GetRequiredKeyedService<IKnowledgeGraphStore>("in_memory"));

        // The decorator chain below resolves the caller's scope per-op via IAmbientRequestScope.
        // The composition root registers it from Application.AI.Common; TryAdd keeps this layer's
        // graph store self-sufficient when wired in isolation (e.g. infra-only DI tests), deferring
        // to the canonical registration when both run.
        services.TryAddSingleton<
            Application.AI.Common.Interfaces.IAmbientRequestScope,
            Application.AI.Common.Services.AmbientRequestScope>();

        // Default resolution from config, wrapped in the tenant-isolation + compliance decorator
        // chain: backend -> TenantIsolatedGraphStore (per-record owner filtering) ->
        // ComplianceAwareGraphStore (temporal stamping, expiry filtering, audit), i.e. Compliance is
        // outermost. This order is deliberate: Tenant sits closest to the backend so it (a) reads a
        // node's owner directly without triggering Compliance's Recall audit, (b) sees the owner
        // already stamped by Compliance on writes so write-side enforcement is meaningful, and
        // (c) lets Compliance emit Recall audits only for nodes the caller is actually allowed to see.
        // Both decorators are singletons that resolve the caller's scope per-op via
        // IAmbientRequestScope, so they neither capture a scoped dependency nor force the store to
        // become scoped (GraphLearningsStore and RetentionEnforcementService are singletons that
        // inject IKnowledgeGraphStore).
        services.AddSingleton<IKnowledgeGraphStore>(sp =>
        {
            var config = sp.GetRequiredService<IOptionsMonitor<AppConfig>>().CurrentValue;
            var provider = config.AI.Rag.GraphRag.GraphProvider;
            IKnowledgeGraphStore store = sp.GetRequiredKeyedService<IKnowledgeGraphStore>(provider);

            if (config.AI.Rag.GraphRag.MultiTenantIsolation)
            {
                // Coupling guard: TenantIsolatedGraphStore only *filters* reads/writes — it never
                // stamps TenantId on write (by design it defers stamping to the inner
                // ComplianceAwareGraphStore; see TenantIsolatedGraphStore.AddNodesAsync). When
                // compliance is disabled, nothing stamps tenant on ingested corpus/learnings/skill
                // writes, so those nodes persist with TenantId == null (= global) and become
                // cross-tenant-visible (CanAccess treats null tenant as visible to everyone) even
                // though isolation is nominally "on". Surface this misconfiguration loudly at
                // composition time rather than failing silent, matching the read-side guard in
                // TenantIsolatedGraphStore.CanAccess. Per-user memory stays isolated regardless
                // (KnowledgeMemoryService self-stamps owner+tenant), so this is a corpus-side
                // exposure, not a startup-blocking error.
                if (!config.AI.Rag.GraphRag.ComplianceEnabled)
                {
                    sp.GetRequiredService<ILogger<TenantIsolatedGraphStore>>().LogWarning(
                        "Multi-tenant isolation is enabled but ComplianceEnabled is false: " +
                        "write-side TenantId stamping is performed only by ComplianceAwareGraphStore, " +
                        "which is not registered. Ingested corpus/learnings/skill nodes will be written " +
                        "with TenantId == null (global) and become cross-tenant-visible. Enable " +
                        "AppConfig.AI.Rag.GraphRag.ComplianceEnabled to restore tenant write-side stamping.");
                }

                store = new TenantIsolatedGraphStore(
                    store,
                    sp.GetRequiredService<Application.AI.Common.Interfaces.IAmbientRequestScope>(),
                    sp.GetRequiredService<IKnowledgeScopeValidator>(),
                    sp.GetRequiredService<ILogger<TenantIsolatedGraphStore>>());
            }

            if (config.AI.Rag.GraphRag.ComplianceEnabled)
            {
                store = new ComplianceAwareGraphStore(
                    store,
                    sp.GetRequiredService<IMemoryAuditSink>(),
                    sp.GetRequiredService<Application.AI.Common.Interfaces.IAmbientRequestScope>(),
                    sp.GetRequiredService<IRetentionPolicyProvider>(),
                    sp.GetService<TimeProvider>() ?? TimeProvider.System,
                    sp.GetRequiredService<ILogger<ComplianceAwareGraphStore>>());
            }

            return store;
        });

        // Off by default; said at startup so a shared deployment does not run with it unnoticed (#904). The
        // warning reads the same setting as the store above, at startup; the store reads it once when first
        // resolved, so a configuration reload in between can make them differ.
        services.AddHostedService<KnowledgeIsolationOffStartupWarning>();

        // Provenance stamping
        services.AddSingleton<IProvenanceStamper>(sp =>
            new DefaultProvenanceStamper(
                sp.GetRequiredService<IOptionsMonitor<AppConfig>>(),
                sp.GetService<TimeProvider>() ?? TimeProvider.System));

        // Feedback services
        services.AddSingleton<IFeedbackStore>(sp =>
            new GraphFeedbackStore(
                sp.GetRequiredService<ILogger<GraphFeedbackStore>>(),
                sp.GetService<TimeProvider>() ?? TimeProvider.System));

        services.AddSingleton<IFeedbackDetector>(sp =>
            new LlmFeedbackDetector(
                sp.GetRequiredService<Application.AI.Common.Interfaces.Routing.IModelRouter>(),
                sp.GetRequiredService<ILogger<LlmFeedbackDetector>>()));

        // Memory write gate — scans, classifies, and stamps provenance on remembered text before
        // persistence. It serves BOTH channels that replay stored text into an agent's instructions:
        // the unattended knowledge auto-extraction path, and the learnings path via
        // RememberCommandHandler, which takes it as a required dependency (issue #338). That is why
        // this registration is not optional: dropping it makes the learnings handler unconstructible,
        // which ValidateOnBuildSweepTests turns into a CI failure rather than a silent ungating.
        // The intent ("Task Adherence") seam ships fail-open via TryAdd so a consumer's real
        // classifier wins. The scanner and audit chain are resolved optionally: the gate degrades
        // gracefully (and logs) when absent.
        services.TryAddSingleton<IMemoryIntentClassifier, NoOpMemoryIntentClassifier>();
        services.AddSingleton<IMemoryWriteGate>(sp =>
            new ProvenanceMemoryWriteGate(
                sp.GetRequiredService<IProvenanceStamper>(),
                sp.GetRequiredService<IMemoryIntentClassifier>(),
                sp.GetRequiredService<IOptionsMonitor<AppConfig>>(),
                sp.GetRequiredService<ILogger<ProvenanceMemoryWriteGate>>(),
                sp.GetService<IPromptInjectionScanner>(),
                sp.GetService<IGovernanceAuditService>()));

        // Harmonic memory (Memora port) Application seams. TryAdd-based, so this is idempotent with the
        // Application layer's own AddHarmonicMemoryDependencies() call and a consumer's agent-backed
        // replacement still wins. Registered here so the IKnowledgeMemory factory below can always resolve
        // the fail-fast NotConfigured defaults — mirroring the IAmbientRequestScope self-sufficiency guard
        // above — instead of silently passing null (which throws on the AbstractOnly write path and
        // degrades Full mode to AbstractOnly).
        services.AddHarmonicMemoryDependencies();

        // Cross-session knowledge persistence (scoped per request/session)
        services.AddScoped<ISessionKnowledgeCache, InMemorySessionCache>();
        services.AddScoped<IKnowledgeMemory>(sp =>
            new KnowledgeMemoryService(
                sp.GetRequiredService<ISessionKnowledgeCache>(),
                sp.GetRequiredService<IKnowledgeGraphStore>(),
                sp.GetRequiredService<IKnowledgeScope>(),
                sp.GetService<IFeedbackDetector>(),
                sp.GetService<IFeedbackStore>(),
                sp.GetRequiredService<IOptionsMonitor<AppConfig>>(),
                sp.GetRequiredService<ILogger<KnowledgeMemoryService>>(),
                sp.GetRequiredService<IMemoryWriteGate>(),
                // Harmonic memory producers — resolved so raising AppConfig:AI:HarmonicMemory:Mode above Off
                // actually reaches the abstractor/consolidator. Optional (GetService): null only when the
                // harmonic seams were never registered, and only ever touched when Mode is not Off.
                sp.GetService<IMemoryAbstractor>(),
                sp.GetService<IMemoryConsolidator>()));

        // Conversation-to-Knowledge Bridge — LLM-based fact extraction from agent turns
        services.AddTransient<IConversationFactExtractor, ConversationFactExtractor>();

        // Knowledge scope accessor (scoped per request). IKnowledgeScope (read) and
        // IKnowledgeScopeWriter (set-at-entry-point) resolve to the SAME instance, so a scope
        // set by host middleware / a hub filter is observed by every consumer in that request.
        services.AddScoped<KnowledgeScopeAccessor>();
        services.AddScoped<IKnowledgeScope>(sp => sp.GetRequiredService<KnowledgeScopeAccessor>());
        services.AddScoped<IKnowledgeScopeWriter>(sp => sp.GetRequiredService<KnowledgeScopeAccessor>());

        // Multi-tenant isolation (conditional decorator)
        services.AddSingleton<IKnowledgeScopeValidator>(sp =>
            new KnowledgeScopeValidator(sp.GetRequiredService<IOptionsMonitor<AppConfig>>()));

        // --- Compliance Layer ---

        // Audit sinks (keyed DI)
        services.AddKeyedSingleton<IMemoryAuditSink>("no_op", (_, _) =>
            new NoOpAuditSink());
        services.AddKeyedSingleton<IMemoryAuditSink>("structured_logging", (sp, _) =>
            new StructuredLoggingAuditSink(
                sp.GetRequiredService<ILogger<StructuredLoggingAuditSink>>()));
        services.AddSingleton<IMemoryAuditSink>(sp =>
        {
            var config = sp.GetRequiredService<IOptionsMonitor<AppConfig>>().CurrentValue;
            var key = config.AI.Rag.GraphRag.ComplianceEnabled
                ? config.AI.Rag.GraphRag.AuditSinkProvider
                : "no_op";
            return sp.GetRequiredKeyedService<IMemoryAuditSink>(key);
        });

        // Retention policy provider
        services.AddSingleton<IRetentionPolicyProvider>(sp =>
            new ConfigRetentionPolicyProvider(
                sp.GetRequiredService<IOptionsMonitor<AppConfig>>()));

        // Erasure orchestrator. Vector, BM25, and cross-session memory stores are optional:
        // when a subsystem is not deployed the corresponding store is absent and there is
        // nothing to purge there. When present, the orchestrator cascades erasure into it.
        services.AddScoped<IErasureOrchestrator>(sp =>
            new DefaultErasureOrchestrator(
                sp.GetRequiredService<IKnowledgeGraphStore>(),
                sp.GetRequiredService<IFeedbackStore>(),
                sp.GetService<IVectorStore>(),
                sp.GetRequiredService<IMemoryAuditSink>(),
                sp.GetService<TimeProvider>() ?? TimeProvider.System,
                sp.GetRequiredService<ILogger<DefaultErasureOrchestrator>>(),
                sp.GetService<IBm25Store>(),
                sp.GetService<ICrossSessionMemoryStore>(),
                () => sp.GetService<IGraphDatabaseBackend>(),
                sp.GetService<Application.AI.Common.Interfaces.IAmbientRequestScope>()));

        // Right-to-erasure across every store (#900): the graph above, then each registered IPersonalDataEraser.
        services.AddScoped<IPersonalDataErasure, PersonalDataErasureCoordinator>();

        // Personal-data export (#902): the graph's own section, then each registered IPersonalDataExporter.
        services.AddScoped<IPersonalDataExporter>(sp => new KnowledgeGraphExporter(sp.GetRequiredService<IKnowledgeGraphStore>()));
        services.AddScoped<IPersonalDataExport, PersonalDataExportCoordinator>();

        // Retention enforcement (#901). Registered whenever the compliance layer is on, which is what stamps the creation
        // and expiry times it judges by; the interval is read live, so zero switches it off without a restart.
        // Checked at startup as well as in the sweep: a period under a day is a typo (minutes meant as days), and the
        // sweep would delete everyone's personal knowledge with it.
        var personal = appConfig.AI.Rag.GraphRag.PersonalKnowledgeRetention;
        if (personal != TimeSpan.Zero && personal < Domain.Common.Config.RetentionPeriodConfig.MinimumRetainFor)
        {
            throw new ArgumentOutOfRangeException(
                nameof(appConfig),
                "AppConfig:AI:Rag:GraphRag:PersonalKnowledgeRetention must be zero (keep indefinitely) or at least one day.");
        }

        if (appConfig.AI.Rag.GraphRag.ComplianceEnabled)
        {
            services.TryAddSingleton(TimeProvider.System);
            services.AddHostedService<RetentionEnforcementService>();
        }

        // --- Procedural Memory ---

        if (appConfig.AI.Rag.GraphRag.SkillEffectivenessEnabled)
        {
            services.AddScoped<ISkillEffectivenessTracker>(sp =>
                new GraphSkillEffectivenessTracker(
                    sp.GetRequiredService<IKnowledgeGraphStore>(),
                    sp.GetRequiredService<ILogger<GraphSkillEffectivenessTracker>>()));
        }

        if (appConfig.AI.Rag.GraphRag.SkillAmendmentsEnabled)
        {
            services.AddScoped<ISkillAmendmentProvider>(sp =>
                new GraphSkillAmendmentProvider(
                    sp.GetRequiredService<IKnowledgeGraphStore>(),
                    sp.GetRequiredService<ILogger<GraphSkillAmendmentProvider>>()));
        }

        // --- Learnings Store (keyed DI) ---

        services.AddKeyedSingleton<ILearningsStore>("graph", (sp, _) =>
            new Learnings.GraphLearningsStore(
                sp.GetRequiredService<IKnowledgeGraphStore>(),
                sp.GetRequiredService<Application.AI.Common.Interfaces.IAmbientRequestScope>(),
                sp.GetRequiredService<ILogger<Learnings.GraphLearningsStore>>()));

        services.AddKeyedSingleton<ILearningsStore>("in_memory", (_, _) =>
            new Learnings.InMemoryLearningsStore());

        var learningsProvider = appConfig.AI.Learnings.StoreProvider;
        services.AddSingleton<ILearningsStore>(sp =>
            sp.GetRequiredKeyedService<ILearningsStore>(learningsProvider));

        // --- Work-Episode Store (keyed DI) ---

        services.AddKeyedSingleton<IWorkEpisodeStore>("graph", (sp, _) =>
            new WorkMemory.GraphWorkEpisodeStore(
                sp.GetRequiredService<IKnowledgeGraphStore>(),
                sp.GetRequiredService<Application.AI.Common.Interfaces.IAmbientRequestScope>(),
                sp.GetRequiredService<ILogger<WorkMemory.GraphWorkEpisodeStore>>()));

        services.AddKeyedSingleton<IWorkEpisodeStore>("in_memory", (sp, _) =>
            new WorkMemory.InMemoryWorkEpisodeStore(
                sp.GetRequiredService<Application.AI.Common.Interfaces.IAmbientRequestScope>()));

        var workMemoryProvider = appConfig.AI.WorkMemory.StoreProvider;
        // Fail loud at startup on a misconfigured provider key. Capture runs fire-and-forget, so a
        // bad key would otherwise throw inside WorkEpisodeCaptureBehavior's swallowed catch on every
        // turn — the subsystem would be silently dead with no surfaced error. Only enforced when the
        // subsystem is enabled so a disabled (default) host with a stale value still boots.
        if (appConfig.AI.WorkMemory.Enabled && workMemoryProvider is not ("graph" or "in_memory"))
        {
            throw new InvalidOperationException(
                $"AppConfig:AI:WorkMemory:StoreProvider '{workMemoryProvider}' is not a registered " +
                "work-episode store provider. Use 'graph' or 'in_memory'.");
        }

        services.AddSingleton<IWorkEpisodeStore>(sp =>
            sp.GetRequiredKeyedService<IWorkEpisodeStore>(workMemoryProvider));
        // The in-memory store erases and exports the person's episodes itself (#968). The graph store's episodes are
        // graph nodes the graph's own erasure and export reach; registering it here would add a "could not erase"
        // stand-in to every receipt, and a provider name nothing is registered under (allowed above while work memory
        // is off) would throw inside every erasure and export request.
        if (workMemoryProvider == "in_memory")
        {
            services.AddPersonalDataEraser<IWorkEpisodeStore>();
            services.AddPersonalDataExporter<IWorkEpisodeStore>();
        }

        // --- Skill-Evidence Store (keyed DI) ---

        // Read now, alongside the retention sweep's registration above, not when the store is first resolved.
        var retentionSweepRegistered = appConfig.AI.Rag.GraphRag.ComplianceEnabled;
        services.AddKeyedSingleton<ISkillEvidenceStore>(SkillEvidenceConfig.GraphStoreProvider, (sp, _) =>
            new SkillEvidence.GraphSkillEvidenceStore(
                sp.GetRequiredService<IKnowledgeGraphStore>(),
                sp.GetRequiredService<Application.AI.Common.Interfaces.IAmbientRequestScope>(),
                sp.GetService<TimeProvider>() ?? TimeProvider.System,
                expiredRecordsAreDeleted: retentionSweepRegistered,
                sp.GetRequiredService<ILogger<SkillEvidence.GraphSkillEvidenceStore>>()));

        services.AddKeyedSingleton<ISkillEvidenceStore>(SkillEvidenceConfig.InMemoryStoreProvider, (sp, _) =>
            new SkillEvidence.InMemorySkillEvidenceStore(
                sp.GetRequiredService<Application.AI.Common.Interfaces.IAmbientRequestScope>(),
                sp.GetService<TimeProvider>() ?? TimeProvider.System));

        var skillEvidenceProvider = appConfig.AI.SkillEvidence.StoreProvider;
        // Fail loud at startup on a misconfigured provider key, for the reason given for the work-episode store:
        // capture is fire-and-forget, so a bad key would otherwise surface only in a swallowed catch on every turn.
        if (appConfig.AI.SkillEvidence.Enabled && skillEvidenceProvider is not (SkillEvidenceConfig.GraphStoreProvider or SkillEvidenceConfig.InMemoryStoreProvider))
        {
            throw new InvalidOperationException(
                $"AppConfig:AI:SkillEvidence:StoreProvider '{skillEvidenceProvider}' is not a registered " +
                "skill-evidence store provider. Use 'graph' or 'in_memory'.");
        }

        // Graph records are deleted at ExpiresAt only by RetentionEnforcementService, which runs only with compliance
        // on. Without it expired records are hidden from search but kept, and owner-less ones are never erased.
        if (appConfig.AI.SkillEvidence.Enabled
            && skillEvidenceProvider == SkillEvidenceConfig.GraphStoreProvider
            && !appConfig.AI.Rag.GraphRag.ComplianceEnabled)
        {
            throw new InvalidOperationException(
                "AppConfig:AI:SkillEvidence uses the 'graph' store, which needs " +
                "AppConfig:AI:Rag:GraphRag:ComplianceEnabled so expired records are deleted. " +
                "Turn compliance on, or use the 'in_memory' store.");
        }

        services.AddSingleton<ISkillEvidenceStore>(sp =>
            sp.GetRequiredKeyedService<ISkillEvidenceStore>(skillEvidenceProvider));
        // As with the work-episode store: the in-memory store erases and exports the person's records itself, while
        // the graph store's records are owner-stamped graph nodes the graph's own erasure and export reach.
        if (skillEvidenceProvider == SkillEvidenceConfig.InMemoryStoreProvider)
        {
            services.AddPersonalDataEraser<ISkillEvidenceStore>();
            services.AddPersonalDataExporter<ISkillEvidenceStore>();
        }

        // Overnight synthesizer (PR2) — distills episodes into reusable lessons via an economy-tier
        // LLM. Registered unconditionally (mirrors IConversationFactExtractor); it is only resolved by
        // the synthesis background service, which is itself gated on the synthesis toggle.
        services.AddTransient<IWorkEpisodeSynthesizer, WorkMemory.LlmWorkEpisodeSynthesizer>();

        // --- Harmonic Episodic-Segment Store (Memora port) ---
        // Graph-backed only; shares the tenant-isolating store chain like the work-episode store.
        // Registered unconditionally so it resolves in WorkEpisodeCaptureBehavior when harmonic memory is
        // enabled; capture is fire-and-forget, so an unregistered store would only surface in that
        // behavior's swallowed catch.
        services.AddSingleton<IEpisodicSegmentStore>(sp =>
            new Memory.GraphEpisodicSegmentStore(
                sp.GetRequiredService<IKnowledgeGraphStore>(),
                sp.GetRequiredService<Application.AI.Common.Interfaces.IAmbientRequestScope>(),
                sp.GetRequiredService<ILogger<Memory.GraphEpisodicSegmentStore>>()));

        // Remote memory hosting (avatar-hosting migration) — overrides the local defaults above
        // when enabled. Called last so its registrations are the ones every GetService<T> call
        // resolves for the seams it replaces.
        AddRemoteMemoryDependencies(services, appConfig);

        return services;
    }
}
