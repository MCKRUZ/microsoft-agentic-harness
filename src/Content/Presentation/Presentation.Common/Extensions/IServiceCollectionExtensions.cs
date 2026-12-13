using Application.AI.Common;
using Application.Common;
using Application.Common.Extensions;
using Application.Common.Interfaces.Security;
using Application.Core;
using Application.Core.Validation;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using Domain.Common.Config.AI.BundleExecution;
using Domain.Common.Config.AI.DirectToolInvocation;
using Domain.Common.Config.AI.WorkflowSubmission;
using Domain.Common.Config.AI.GitOps;
using Domain.Common.Config.AI.Governance;
using Domain.Common.Config.AI.HarmonicMemory;
using Domain.Common.Config.AI.Iac;
using Domain.Common.Config.AI.SkillTraining;
using Domain.Common.Config.AI.Resilience;
using Domain.Common.Config.AI.Telemetry;
using Domain.Common.Config.AI.WorkMemory;
using Domain.Common.Config.AI.SkillEvidence;
using Domain.Common.Config.Azure;
using Domain.Common.Config.Cache;
using Domain.Common.Config.Connectors;
using Domain.Common.Config.Http;
using Domain.Common.Config.Infrastructure;
using Domain.Common.Config.Observability;
using Infrastructure.AI;
using Infrastructure.AI.Connectors;
using Infrastructure.AI.Evaluation;
using Infrastructure.AI.Governance;
using Infrastructure.AI.KnowledgeGraph;
using Infrastructure.AI.Prompts;
using Infrastructure.AI.RAG;
using Infrastructure.AI.MCP;
using Infrastructure.APIAccess;
using Infrastructure.Common;
using Infrastructure.Observability;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Caching.StackExchangeRedis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Web;
using Presentation.Common.Helpers;
using Presentation.Common.Hosting;
using Presentation.Common.Security;
using Presentation.Common.Startup;

namespace Presentation.Common.Extensions;

/// <summary>
/// Master orchestrator for service registration. Composes configuration binding,
/// caching, health checks, project dependencies (Application + Infrastructure),
/// OpenTelemetry, and authentication into a single <c>GetServices()</c> call.
/// </summary>
/// <remarks>
/// <para>
/// This is the primary entry point for the Presentation composition root.
/// A minimal <c>Program.cs</c> only needs:
/// <code>
/// builder.Services.GetServices();
/// </code>
/// All layer-specific DI registrations are wired internally.
/// </para>
/// <para>
/// <strong>Registration order matters:</strong> project dependencies are registered
/// before OpenTelemetry so that all <c>ITelemetryConfigurator</c> implementations
/// are available when the OTel pipeline is built.
/// </para>
/// </remarks>
public static class IServiceCollectionExtensions
{
    /// <summary>
    /// Binds all <c>AppConfig</c> subsections to their strongly-typed configuration classes
    /// using the Options pattern (<c>IOptionsMonitor&lt;T&gt;</c>).
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configuration">
    /// The root <see cref="IConfiguration"/> containing the <c>AppConfig</c> section.
    /// </param>
    /// <returns>The service collection for chaining.</returns>
    /// <remarks>
    /// <para>
    /// Each subsection path maps to <c>AppConfig:{SectionName}</c> in appsettings.json.
    /// All config classes support runtime reload via <c>IOptionsMonitor&lt;T&gt;</c>.
    /// </para>
    /// <para>
    /// Sections that have a FluentValidation config validator (Application.Core/Validation)
    /// are bound through <c>AddOptions&lt;T&gt;().Bind(...)</c> with the validator attached and
    /// <c>ValidateOnStart()</c>, so invalid appsettings values fail the host at boot instead
    /// of passing silently. IHost-based hosts run this natively inside <c>StartAsync</c>;
    /// console-style hosts that start hosted services manually get the same guarantee via
    /// <see cref="Startup.StartupRegistrationSmokeCheck"/>.
    /// </para>
    /// </remarks>
    public static IServiceCollection RegisterConfigSections(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<AppConfig>(configuration.GetSection("AppConfig"));
        services.Configure<CommonConfig>(configuration.GetSection("AppConfig:Common"));
        services.Configure<LoggingConfig>(configuration.GetSection("AppConfig:Logging"));
        services.Configure<AgentConfig>(configuration.GetSection("AppConfig:Agent"));
        services.Configure<HttpConfig>(configuration.GetSection("AppConfig:Http"));
        services.Configure<InfrastructureConfig>(configuration.GetSection("AppConfig:Infrastructure"));
        services.Configure<ConnectorsConfig>(configuration.GetSection("AppConfig:Connectors"));
        services.Configure<ObservabilityConfig>(configuration.GetSection("AppConfig:Observability"));
        services.Configure<AIConfig>(configuration.GetSection("AppConfig:AI"));
        // GovernanceConfig is bound-with-validation in RegisterValidatedConfigSections (it now has a
        // GovernanceConfigValidator, closing the tracked follow-up from audit item I2). It is consumed via
        // IOptionsMonitor<GovernanceConfig> on the live agent path: ToolInvocationGovernor
        // (EnforceToolInvocation), ProgressEvaluator (ProgressGuard), DefaultToolClassificationGate
        // (DataClassification mode), and the PromptInjectionBehavior / ResponseSanitizationBehavior MediatR
        // behaviors (Enabled + thresholds).
        services.Configure<EmbeddingConfig>(configuration.GetSection("AppConfig:AI:Embedding"));
        services.Configure<AzureConfig>(configuration.GetSection("AppConfig:Azure"));
        services.Configure<CacheConfig>(configuration.GetSection("AppConfig:Cache"));
        // SandboxConfig (capability-enforcement knobs, under AppConfig:AI:SandboxCapabilities — a
        // distinct path from AppConfig:AI:Sandbox, which binds the unrelated SandboxOptions class) is
        // now bound-with-validation in RegisterValidatedConfigSections (#647), the same migration
        // GovernanceConfig went through above when it gained a validator.

        return services.RegisterValidatedConfigSections(configuration);
    }

    /// <summary>
    /// Every configuration section bound to a <see cref="Domain.Common.Config.RetentionPeriodConfig"/> (#901). The sweep
    /// for each reads it through <c>AppConfig</c>; this list is what makes each one checked at startup.
    /// </summary>
    internal static readonly IReadOnlyList<string> RetentionPeriodSections =
    [
        "AppConfig:AI:PromptUsage:Retention",
        "AppConfig:AI:Conversations:AgentSessionRetention",
        "AppConfig:AI:Orchestration:Subagent:DelegationRetention",
        "AppConfig:AI:Planner:Retention",
        "AppConfig:AI:Rag:CrossSessionMemory:Retention",
        "AppConfig:AI:Rag:Documents:Retention",
        "AppConfig:MetaHarness:TraceRetention",
        "AppConfig:Observability:Retention",
        "AppConfig:Infrastructure:StateManagement:Retention",
        "AppConfig:AI:Changes:EvidenceRetention",
        "AppConfig:Logging:Retention",
    ];

    /// <summary>
    /// Binds every AppConfig subsection that has a FluentValidation config validator, attaching
    /// the validator to the options pipeline and enforcing it at host start.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configuration">
    /// The root <see cref="IConfiguration"/> containing the <c>AppConfig</c> section.
    /// </param>
    /// <returns>The service collection for chaining.</returns>
    /// <remarks>
    /// This is the single wiring point that keeps the config validators in
    /// <c>Application.Core/Validation</c> live ("inert machinery" defense): each binding names
    /// its section path and its validator, and <c>ValidateOnStart()</c> converts an invalid
    /// value into an <see cref="Microsoft.Extensions.Options.OptionsValidationException"/> at
    /// boot. Validators whose rules are conditional on an <c>Enabled</c> flag impose no
    /// constraints while the feature is off, so hosts that omit these sections keep booting
    /// on class defaults.
    /// </remarks>
    private static IServiceCollection RegisterValidatedConfigSections(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<Domain.Common.Config.AI.GovernanceConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:Governance"))
            .ValidateFluentValidation<Domain.Common.Config.AI.GovernanceConfig, GovernanceConfigValidator>()
            .ValidateOnStart();

        // Distinct path from AppConfig:AI:Sandbox (which binds the unrelated SandboxOptions class —
        // resource limits, not capability enforcement). Composes over the AddOptions<SandboxConfig>()
        // defaults registered in Application.AI.Common. Catches a DeniedHosts/AllowedHosts entry that
        // can never match any requested host (#647) once at boot, naming the exact tool and pattern,
        // instead of a per-call runtime warning that only fires once a tool with the typo is actually
        // invoked with a resolvable host.
        services.AddOptions<Domain.Common.Config.AI.Sandbox.SandboxConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:SandboxCapabilities"))
            .ValidateFluentValidation<Domain.Common.Config.AI.Sandbox.SandboxConfig, SandboxConfigValidator>()
            .ValidateOnStart();

        services.AddOptions<EscalationConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:Governance:Escalation"))
            .ValidateFluentValidation<EscalationConfig, EscalationConfigValidator>()
            .ValidateOnStart();

        // Bound and validated separately from GovernanceConfig so a bad value is a startup error
        // naming the setting, rather than every approval-required tool call being silently refused.
        services.AddOptions<ToolApprovalConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:Governance:ToolApproval"))
            .ValidateFluentValidation<ToolApprovalConfig, ToolApprovalConfigValidator>()
            .ValidateOnStart();

        // A bad key would otherwise surface on the first erasure, as a failed request for a person exercising a legal right.
        services.AddOptions<Domain.Common.Config.AI.ErasureConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:Erasure"))
            .ValidateFluentValidation<Domain.Common.Config.AI.ErasureConfig, ErasureConfigValidator>()
            .ValidateOnStart();

        services.AddOptions<Domain.Common.Config.AI.Conversations.ConversationRetentionConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:Conversations:Retention"))
            .ValidateFluentValidation<
                Domain.Common.Config.AI.Conversations.ConversationRetentionConfig,
                ConversationRetentionConfigValidator>()
            .ValidateOnStart();

        // Every age-based retention period (#901), one named option per section, so each is checked at startup.
        foreach (var section in RetentionPeriodSections)
        {
            services.AddOptions<Domain.Common.Config.RetentionPeriodConfig>(section)
                .Bind(configuration.GetSection(section))
                .ValidateFluentValidation<Domain.Common.Config.RetentionPeriodConfig, RetentionPeriodConfigValidator>()
                .ValidateOnStart();
        }

        services.AddOptions<ResilienceConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:Resilience"))
            .ValidateFluentValidation<ResilienceConfig, ResilienceConfigValidator>()
            .ValidateOnStart();

        // The audit archive is read alongside the live logs as one chain (#416), so it must not overlap any of the
        // log folders, which live in four different sections; hence a validator over the whole AI section. No Bind
        // here: RegisterConfigSections already binds AppConfig:AI into this options type, and binding a section a
        // second time into the same instance would bind its collections twice.
        services.AddOptions<Domain.Common.Config.AI.AIConfig>()
            .ValidateFluentValidation<Domain.Common.Config.AI.AIConfig, AuditArchivePathValidator>()
            .ValidateOnStart();

        // The audit pseudonym key (#903): a configured key must be usable, and the key file must not sit where the
        // records it protects are copied from. Also no Bind, for the reason above.
        services.AddOptions<Domain.Common.Config.AI.AIConfig>()
            .ValidateFluentValidation<Domain.Common.Config.AI.AIConfig, AuditPseudonymKeyValidator>()
            .ValidateOnStart();

        // The tool-round and Claude output limits must be positive. Also no Bind, for the reason above.
        services.AddOptions<Domain.Common.Config.AI.AIConfig>()
            .ValidateFluentValidation<Domain.Common.Config.AI.AIConfig, AgentFrameworkLimitsValidator>()
            .ValidateOnStart();

        services.AddOptions<Domain.Common.Config.AI.DriftDetection.DriftDetectionConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:DriftDetection"))
            .ValidateFluentValidation<
                Domain.Common.Config.AI.DriftDetection.DriftDetectionConfig,
                DriftDetectionConfigValidator>()
            .ValidateOnStart();

        services.AddOptions<Domain.Common.Config.AI.Learnings.LearningsConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:Learnings"))
            .ValidateFluentValidation<
                Domain.Common.Config.AI.Learnings.LearningsConfig,
                LearningsConfigValidator>()
            .ValidateOnStart();

        services.AddOptions<SkillTrainingConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:SkillTraining"))
            .ValidateFluentValidation<SkillTrainingConfig, SkillTrainingConfigValidator>()
            .ValidateOnStart();

        services.AddOptions<WorkMemoryConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:WorkMemory"))
            .ValidateFluentValidation<WorkMemoryConfig, WorkMemoryConfigValidator>()
            .ValidateOnStart();

        services.AddOptions<SkillEvidenceConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:SkillEvidence"))
            .ValidateFluentValidation<SkillEvidenceConfig, SkillEvidenceConfigValidator>()
            .ValidateOnStart();

        services.AddOptions<HarmonicMemoryConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:HarmonicMemory"))
            .ValidateFluentValidation<HarmonicMemoryConfig, HarmonicMemoryConfigValidator>()
            .ValidateOnStart();

        services.AddOptions<LearningsRecallConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:LearningsRecall"))
            .ValidateFluentValidation<LearningsRecallConfig, LearningsRecallConfigValidator>()
            .ValidateOnStart();

        services.AddOptions<GitOpsConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:GitOps"))
            .ValidateFluentValidation<GitOpsConfig, GitOpsConfigValidator>()
            .ValidateOnStart();

        services.AddOptions<IacConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:Iac"))
            .ValidateFluentValidation<IacConfig, IacConfigValidator>()
            .ValidateOnStart();

        services.AddOptions<DataClassificationConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:Governance:DataClassification"))
            .ValidateFluentValidation<DataClassificationConfig, DataClassificationConfigValidator>()
            .ValidateOnStart();

        // Which service screens request text (#904). The allow-all default needs nothing; Azure AI Content Safety needs
        // an https endpoint and sane categories and threshold, checked here rather than on the first screened request.
        services.AddOptions<Domain.Common.Config.AI.ContentSafety.ContentSafetyConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:ContentSafety"))
            .ValidateFluentValidation<Domain.Common.Config.AI.ContentSafety.ContentSafetyConfig, ContentSafetyConfigValidator>()
            .ValidateOnStart();

        services.AddOptions<ContentCaptureConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:Telemetry:ContentCapture"))
            .ValidateFluentValidation<ContentCaptureConfig, ContentCaptureConfigValidator>()
            .ValidateOnStart();

        // Tool-call replay bounds. ToolCallReplayConfigValidator existed and was fully tested but was
        // never bound here, so none of its rules ran at startup and three XML doc comments asserted a
        // control that did not exist — the sixth instance of this codebase's "a security control has a
        // caller" pattern. Two rules depend on this registration: MaxVerbatimChars must not exceed the
        // size above which structural secret redaction stops being trustworthy (a confidentiality
        // bound, previously defended only by the runtime clamp in ToolCallReplayTreatment), and
        // MaxReplayedChars must be at least twice MaxVerbatimChars, without which one oversized tool
        // result silently empties a conversation's entire replayed tool history.
        services.AddOptions<Domain.Common.Config.AI.Conversations.ToolCallReplayConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:Conversations:ToolCallReplay"))
            .ValidateFluentValidation<
                Domain.Common.Config.AI.Conversations.ToolCallReplayConfig,
                ToolCallReplayConfigValidator>()
            .ValidateOnStart();

        services.AddOptions<Domain.Common.Config.AI.ContextManagement.PromptCompositionConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:ContextManagement:PromptComposition"))
            .ValidateFluentValidation<
                Domain.Common.Config.AI.ContextManagement.PromptCompositionConfig,
                PromptCompositionConfigValidator>()
            .ValidateOnStart();

        services.AddOptions<ObligationConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:Obligations"))
            .ValidateFluentValidation<ObligationConfig, ObligationConfigValidator>()
            .ValidateOnStart();

        services.AddOptions<Domain.Common.Config.AI.ClaimVerificationConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:ClaimVerification"))
            .ValidateFluentValidation<
                Domain.Common.Config.AI.ClaimVerificationConfig,
                ClaimVerificationConfigValidator>()
            .ValidateOnStart();

        // PerResultCharLimit is now the ceiling every tool result is cut to before the model sees it
        // (#532), not just the spill-to-disk threshold it used to be. At zero or below that cut takes
        // everything, so every tool would return an empty string to the model with nothing logged.
        services.AddOptions<Domain.Common.Config.AI.ContextManagement.ToolResultStorageConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:ContextManagement:ToolResultStorage"))
            .ValidateFluentValidation<
                Domain.Common.Config.AI.ContextManagement.ToolResultStorageConfig,
                ToolResultStorageConfigValidator>()
            .ValidateOnStart();

        // Bundle-execution knobs (archive limits, handle/run/stream TTLs, cleanup interval, per-caller
        // stream cap). All rules are unconditional positivity checks and the class defaults are all
        // positive, so hosts that omit the section (every host except the bundle API) keep booting on
        // defaults; a host that sets an explicit non-positive value fails closed at startup instead of
        // silently degrading at runtime (e.g. a zero StreamReservationTtl that sweeps every SSE
        // reservation before the caller connects).
        services.AddOptions<BundleExecutionConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:BundleExecution"))
            .ValidateFluentValidation<BundleExecutionConfig, BundleExecutionConfigValidator>()
            .ValidateOnStart();

        // Workflow-submission admission caps (graph size, string lengths, nesting depth) and the
        // ceilings a submission may request (timeouts, parallelism, retries). Same posture as above:
        // unconditional positivity rules over all-valid defaults, so hosts that omit the section keep
        // booting, and a host that sets an explicit bad cap fails closed at startup rather than
        // rejecting every submission with a message that reads like the feature is broken.
        services.AddOptions<WorkflowSubmissionConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:WorkflowSubmission"))
            .ValidateFluentValidation<WorkflowSubmissionConfig, WorkflowSubmissionConfigValidator>()
            .ValidateOnStart();

        // Recurring-schedule seam (#593): tick interval and per-owner schedule quota. Same posture
        // as its neighbours — unconditional positivity rules over all-valid defaults, so hosts that
        // omit the section keep booting, and a bad explicit value fails closed at startup instead of
        // spinning the tick service or silently refusing every schedule.
        services.AddOptions<Domain.Common.Config.AI.Schedules.ScheduleConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:Schedules"))
            .ValidateFluentValidation<Domain.Common.Config.AI.Schedules.ScheduleConfig, Application.Core.Validation.ScheduleConfigValidator>()
            .ValidateOnStart();

        // Direct tool-invocation bounds (request size, deadline, output ceiling, parameter count).
        // Same posture again, and it matters more here than for its siblings: two of these bounds fail
        // in ways the caller cannot diagnose. A non-positive output ceiling turns a successful tool
        // call into a 500, and a non-positive deadline answers 504 to everything — both read as a
        // broken host rather than a mistyped limit.
        services.AddOptions<DirectToolInvocationConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:DirectToolInvocation"))
            .ValidateFluentValidation<DirectToolInvocationConfig, DirectToolInvocationConfigValidator>()
            .ValidateOnStart();

        // Cross-section rule (#784): an approver's window must fit inside the invocation deadline, or
        // every approval-required direct invocation is cancelled and reported as denied. Neither
        // section's own validator can see the other, so this one is attached to the section whose
        // deadline it protects.
        services.AddSingleton<
            Microsoft.Extensions.Options.IValidateOptions<DirectToolInvocationConfig>,
            DirectInvocationApprovalWindowValidator>();

        // OTel logs-signal knobs (export toggle, min export level, PII redaction). Rules are
        // conditional on OtelExportEnabled and the defaults are all valid, so hosts that omit
        // the section keep booting; a host that enables export with a bad level or an unknown
        // redaction category fails closed at startup instead of silently mis-exporting.
        services.AddOptions<LogsConfig>()
            .Bind(configuration.GetSection("AppConfig:Observability:Logs"))
            .ValidateFluentValidation<LogsConfig, LogsConfigValidator>()
            .ValidateOnStart();

        // The key for every telemetry pseudonym (#903). Unset is valid; a set but unusable key fails at startup naming
        // the setting, rather than when the telemetry pipeline first builds its processors.
        services.AddOptions<PiiFilteringConfig>()
            .Bind(configuration.GetSection("AppConfig:Observability:PiiFiltering"))
            .ValidateFluentValidation<PiiFilteringConfig, PiiFilteringConfigValidator>()
            .ValidateOnStart();

        // RAG graph coherence (GraphRag feature knobs vs the graph database backend they need).
        // Rules are conditional on GraphDatabase.Enabled / GraphRag.IndexOnIngest and the class
        // defaults satisfy them, so hosts that omit the section keep booting; a host that
        // enables the backend with an unregistered provider — or turns on IndexOnIngest without
        // the backend — fails closed at startup instead of throwing on first resolution
        // (the former GraphRag DI landmine) or silently skipping the indexing stage.
        services.AddOptions<Domain.Common.Config.AI.RAG.RagConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:Rag"))
            .ValidateFluentValidation<Domain.Common.Config.AI.RAG.RagConfig, RagConfigValidator>()
            .ValidateOnStart();

        // Remote memory hosting (avatar-hosting migration). Rules are conditional on Enabled and the
        // class default is Enabled=false, so hosts that omit this section keep booting unaffected.
        services.AddOptions<RemoteMemoryConfig>()
            .Bind(configuration.GetSection("AppConfig:AI:RemoteMemory"))
            .ValidateFluentValidation<RemoteMemoryConfig, RemoteMemoryConfigValidator>()
            .ValidateOnStart();

        // Agent 365 trace export (agent identity ids, S2S endpoint choice, offline store-and-forward).
        // Rules are conditional on Enabled and the class defaults satisfy them, so hosts that omit the
        // section keep booting. Failing closed matters unusually much here: every mistake this
        // validator catches is otherwise SILENT. A non-GUID agent id does not error — the agent simply
        // never appears, or appears unidentified, in the tenant's dashboards; and opting into offline
        // storage without naming a directory would inherit the SDK's per-user temp path for spans that
        // can carry prompts and tool arguments.
        services.AddOptions<Agent365ExporterConfig>()
            .Bind(configuration.GetSection("AppConfig:Observability:Exporters:Agent365"))
            .ValidateFluentValidation<Agent365ExporterConfig, Agent365ExporterConfigValidator>()
            .ValidateOnStart();

        return services;
    }

    /// <summary>
    /// Top-level entry point that loads configuration, binds all sections, and
    /// registers every service the application needs.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="includeHealthChecksUI">
    /// When <c>true</c> (default), registers the HealthChecks UI with in-memory storage.
    /// Set to <c>false</c> for console/worker applications that have no HTTP pipeline.
    /// </param>
    /// <returns>The service collection for chaining.</returns>
    /// <remarks>
    /// This method:
    /// <list type="number">
    ///   <item>Loads configuration via <see cref="AppConfigHelper.LoadAppConfig"/></item>
    ///   <item>Binds all config sections via <see cref="RegisterConfigSections"/></item>
    ///   <item>Delegates to <see cref="BuildGlobalSolutionServices"/> for all service registrations</item>
    /// </list>
    /// </remarks>
    public static IServiceCollection GetServices(
        this IServiceCollection services,
        bool includeHealthChecksUI = true)
    {
        var config = AppConfigHelper.LoadAppConfig();

        // Captures which providers actually loaded (see HarnessConfigSourceReport's remarks for why
        // this must read the root LoadAppConfig built, not a host's separate builder.Configuration).
        services.AddSingleton(Configuration.HarnessConfigSourceReport.FromConfigurationRoot((IConfigurationRoot)config));

        services.RegisterConfigSections(config);

        var appConfig = config.GetSection("AppConfig").Get<AppConfig>() ?? new AppConfig();

        services.BuildGlobalSolutionServices(appConfig, includeHealthChecksUI);

        return services;
    }

    /// <summary>
    /// Registers all cross-cutting services: options, caching, health checks,
    /// project dependencies, and OpenTelemetry.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="appConfig">The fully bound application configuration.</param>
    /// <param name="includeHealthChecksUI">
    /// When <c>true</c>, registers the HealthChecks UI with in-memory storage.
    /// </param>
    /// <returns>The service collection for chaining.</returns>
    /// <remarks>
    /// <para>
    /// <strong>Order is intentional:</strong> project dependencies register
    /// <c>ITelemetryConfigurator</c> implementations that the OTel pipeline
    /// discovers and applies. OTel must be registered last.
    /// </para>
    /// </remarks>
    public static IServiceCollection BuildGlobalSolutionServices(
        this IServiceCollection services,
        AppConfig appConfig,
        bool includeHealthChecksUI = true)
    {
        services.AddOptions();
        services.AddProblemDetails();
        services.AddHttpContextAccessor();

        // Console-style hosts (ConsoleUI, EvalRunner, FoundryHost) compose a bare ServiceCollection
        // with no IHost, so IHostEnvironment is never registered — yet services like
        // AutonomyDecisionEvaluator hard-inject it and fail at first resolution. TryAdd fills the gap
        // for those hosts while leaving a web host's real IHostEnvironment untouched.
        services.TryAddSingleton<IHostEnvironment>(new HarnessHostEnvironment());

        services.AddCacheConfiguration(appConfig.Cache);
        services.AddCustomHealthChecks(appConfig, includeHealthChecksUI);

        // Project dependencies BEFORE telemetry so ITelemetryConfigurator implementations are registered
        services.AddGlobalProjectDependencies(appConfig);

        // Every keyed ITool registration has now run, so this is the first point at which the
        // reserved-name collision can be decided. A tool keyed as a PlanCapabilities name silently
        // merges the plan-capability grant with that tool's grant inside the capability envelope —
        // fail-open, so it is refused here rather than left to review.
        services.ValidateNoReservedPlanCapabilityToolKeys();

        // OTel pipeline (must be after project deps to pick up configurators)
        services.AddOpenTelemetry(appConfig);

        // Fail-fast guard registered last: resolves critical options bindings and services
        // at host start so a missing DI registration or config binding fails loudly at boot
        // instead of silently doing nothing at runtime ("built-but-never-wired" defense).
        services.AddHostedService<Startup.StartupRegistrationSmokeCheck>();

        return services;
    }

    /// <summary>
    /// Applies the harness's boot-time DI validation policy (audit item H2) to the given
    /// options: <c>ValidateScopes</c> (captive-dependency guard — a singleton must never
    /// capture per-request scoped state) and <c>ValidateOnBuild</c> (every registered
    /// service, including every assembly-scanned MediatR handler, must be constructible).
    /// A mis-wired graph then fails loudly at boot instead of silently at first use.
    /// </summary>
    /// <param name="options">The provider options to configure.</param>
    /// <remarks>
    /// This is the single source of truth for the validation policy. It is consumed two ways:
    /// the console-style hosts (ConsoleUI, EvalRunner, FoundryHost) apply it through
    /// <see cref="BuildValidatedServiceProvider"/>; the AgentHub web host, which never calls
    /// <c>BuildServiceProvider</c> directly, passes this method to <c>UseDefaultServiceProvider</c>
    /// on its host builder. The MCP server host enforces the same two flags but inlines them
    /// (it composes a separate graph and, as an Infrastructure-layer host, must not take a
    /// dependency on this Presentation-layer helper).
    /// </remarks>
    public static void ApplyValidationPolicy(ServiceProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.ValidateScopes = true;
        options.ValidateOnBuild = true;
    }

    /// <summary>
    /// Builds the service provider with the harness's boot-time validation policy
    /// (<see cref="ApplyValidationPolicy"/>) enabled.
    /// </summary>
    /// <param name="services">The fully-composed service collection.</param>
    /// <returns>A validating provider; dispose it to release the singletons it owns.</returns>
    /// <remarks>
    /// The single entry point for the console-style hosts (ConsoleUI, EvalRunner, FoundryHost)
    /// that build their own provider from a bare <see cref="IServiceCollection"/>. ASP0000 warns
    /// against calling <c>BuildServiceProvider</c> from application code; these hosts legitimately
    /// own their root provider, so the suppression is centralized here rather than repeated at
    /// each call site.
    /// </remarks>
    public static ServiceProvider BuildValidatedServiceProvider(this IServiceCollection services)
    {
        var options = new ServiceProviderOptions();
        ApplyValidationPolicy(options);
#pragma warning disable ASP0000
        return services.BuildServiceProvider(options);
#pragma warning restore ASP0000
    }

    /// <summary>
    /// Configures the caching strategy based on <see cref="CacheConfig.CacheType"/>.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="cacheConfig">The cache configuration section.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <remarks>
    /// Supported strategies:
    /// <list type="bullet">
    ///   <item><see cref="CacheType.None"/> / <see cref="CacheType.Memory"/> —
    ///     <c>AddMemoryCache</c> + <c>AddDistributedMemoryCache</c></item>
    ///   <item><see cref="CacheType.DistributedMemory"/> — <c>AddDistributedMemoryCache</c> only</item>
    ///   <item><see cref="CacheType.RedisCache"/> — <c>AddStackExchangeRedisCache</c> with
    ///     endpoint, password, service name, and client name from <see cref="RedisClientConfig"/></item>
    /// </list>
    /// </remarks>
    public static IServiceCollection AddCacheConfiguration(
        this IServiceCollection services,
        CacheConfig cacheConfig)
    {
        switch (cacheConfig.CacheType)
        {
            case CacheType.DistributedMemory:
                services.AddDistributedMemoryCache();
                break;

            case CacheType.RedisCache:
                services.AddStackExchangeRedisCache(options =>
                {
                    var redis = cacheConfig.RedisClient;
                    options.Configuration = redis.Endpoint;
                    options.ConfigurationOptions = new StackExchange.Redis.ConfigurationOptions
                    {
                        EndPoints = { redis.Endpoint },
                        Password = redis.Secret,
                        ServiceName = redis.ServiceName,
                        ClientName = redis.ClientId
                    };
                });
                break;

            case CacheType.None:
            case CacheType.Memory:
            default:
                services.AddMemoryCache();
                services.AddDistributedMemoryCache();
                break;
        }

        return services;
    }

    /// <summary>
    /// Registers all Application and Infrastructure layer dependencies in the
    /// correct order. Application layers first, then Infrastructure implementations.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="appConfig">The full application configuration.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <remarks>
    /// Registration order:
    /// <list type="number">
    ///   <item>Application.Common — MediatR, FluentValidation, pipeline behaviors</item>
    ///   <item>Application.AI.Common — Agent pipeline behaviors, AI telemetry configurator</item>
    ///   <item>Infrastructure.Common — Identity, HTTP authorization config</item>
    ///   <item>Infrastructure.AI — Tools, state management, file system, persistent agents</item>
    ///   <item>Infrastructure.AI.Connectors — External API connector clients</item>
    ///   <item>Infrastructure.AI.MCP — MCP client connection manager</item>
    ///   <item>Infrastructure.APIAccess — HTTP client factory, resilience, auth handlers</item>
    ///   <item>Infrastructure.Observability — OTel pipeline configurator (Order 300)</item>
    /// </list>
    /// </remarks>
    public static IServiceCollection AddGlobalProjectDependencies(
        this IServiceCollection services,
        AppConfig appConfig)
    {
        // Application layer
        services.AddApplicationCommonDependencies(appConfig.Logging);
        services.AddApplicationAIDependencies();
        services.AddApplicationCoreDependencies();

        // User identity — system user for console/worker, replace with HttpContextUser for web
        services.AddScoped<IUser, SystemUser>();

        // Infrastructure layer
        services.AddInfrastructureCommonDependencies();
        services.AddKnowledgeGraphDependencies(appConfig);
        // RAG must register before Infrastructure.AI — tool registrations depend on IRagOrchestrator
        services.AddRagDependencies(appConfig);
        services.AddInfrastructureAIDependencies(appConfig);
        // AddGovernance chooses the AGT-backed wiring or the no-op set based on
        // GovernanceConfig.ArmsAgtKernel — true whenever any of its five independent feature areas is
        // on (the declarative policy layer, prompt-injection detection, MCP tool scanning, response
        // sanitization, or data classification), not only when Enabled is true (#386). Enabled alone
        // used to gate all of them, which meant disabling the policy layer silently disabled the
        // others too. EnableResponseSanitization defaults true, so a default (or absent) section
        // resolves ArmsAgtKernel = true and gets the real AGT-backed wiring, not the no-op set — see
        // GovernanceConfig.ArmsAgtKernel's remarks. EnableAudit is not one of the five clauses (it
        // does not arm the kernel), but IGovernanceAuditService is now registered identically by both
        // branches regardless, so it is honoured either way.
        services.AddGovernance(appConfig.AI?.Governance ?? new GovernanceConfig());
        services.AddAIConnectors();
        services.AddMcpClientDependencies();
        services.AddInfrastructureApiAccessDependencies();
        services.AddInfrastructureObservabilityDependencies();

        // Prompt registry (Sub-phase 5.3) — locates the repo's top-level `prompts/`
        // folder by walking up from the process base directory. When not found, the
        // registry returns empty lookups (no exception) so hosts with no prompts boot
        // cleanly. PromptUsageOptions flows from the AppConfig tree
        // (AppConfig:AI:PromptUsage) into the registry directly — the registry takes the
        // options instance rather than resolving IOptions<PromptUsageOptions>, so this
        // is the only path by which PersistenceEnabled can be turned on from config.
        services.AddPromptRegistry(
            promptsRootPath: LocatePromptsRoot(),
            usageOptions: appConfig.AI?.PromptUsage ?? new PromptUsageOptions());

        // Eval framework (Infrastructure.AI.Evaluation runners + metrics + reporters)
        // is NOT registered here — it is opt-in for the EvalRunner CLI only. Web/console
        // hosts that don't run evaluations should not carry HarnessAgentInvoker, the six
        // metric singletons, three reporters, and the YAML loader on every cold start.
        // Call services.AddEvaluationDependencies() explicitly from the eval host.

        // Eval dashboard persistence (Sub-phase 5.4) IS registered here so the dashboard
        // host can resolve IEvalRunStore for ingest + history queries. When
        // PersistenceEnabled is false (default), AddEvalDashboardPersistence wires the
        // NullEvalRunStore so handlers resolve cleanly without an opt-in flag elsewhere.
        services.AddEvalDashboardPersistence(
            appConfig.AI?.EvalDashboard ?? new EvalDashboardOptions());

        // Default IEvalRunNotifier is the no-op for hosts without a real-time transport
        // (CLI, worker). The dashboard host overrides via AddSingleton<IEvalRunNotifier,
        // SignalREvalRunNotifier>() after this call — TryAddSingleton would prevent the
        // override, AddSingleton-last-wins is the intended semantic here.
        services.AddSingleton<
            Application.AI.Common.Evaluation.Interfaces.IEvalRunNotifier,
            Application.AI.Common.Evaluation.Notifications.NullEvalRunNotifier>();

        // Foresight context-snapshot pipeline (PR 3). DefaultContextSnapshotComputer
        // is a pure function — singleton fine. Null notifier same last-write-wins
        // pattern as IEvalRunNotifier above; AgentHub host overrides with the
        // SignalR + observability-store-backed implementation.
        services.AddSingleton<
            Application.AI.Common.Interfaces.Context.IContextSnapshotComputer,
            Application.AI.Common.Categorization.DefaultContextSnapshotComputer>();
        services.AddSingleton<
            Application.AI.Common.Interfaces.Context.IContextSnapshotNotifier,
            Application.AI.Common.Notifications.NullContextSnapshotNotifier>();

        // Host-overridable defaults for globally-scanned MediatR handlers whose live
        // dependency is supplied by only one host (audit item H2). Without these, the
        // handler is registered but uninstantiable in every other host — a latent crash
        // that ValidateOnBuild (now on) would reject at boot. Same last-write-wins pattern
        // as the notifiers above: the AgentHub host and the opt-in eval framework register
        // their real implementations AFTER GetServices, so those win at resolution.
        //   - IPlanProgressNotifier / ILearningNotificationChannel → AgentHub's AG-UI bridge
        //   - IEvalRunner → EvalRunner host's AddEvaluationDependencies() (fail-fast default)
        services.AddSingleton<
            Application.AI.Common.Interfaces.Planner.IPlanProgressNotifier,
            Application.AI.Common.Notifications.NullPlanProgressNotifier>();
        services.AddSingleton<
            Application.AI.Common.Interfaces.Learnings.ILearningNotificationChannel,
            Application.AI.Common.Notifications.NullLearningNotificationChannel>();
        services.AddSingleton<
            Application.AI.Common.Evaluation.Interfaces.IEvalRunner,
            Application.AI.Common.Evaluation.NotConfiguredEvalRunner>();

        return services;
    }

    /// <summary>
    /// Walks up from <see cref="AppContext.BaseDirectory"/> looking for a top-level
    /// <c>prompts/</c> folder (the repo-root convention). Returns the discovered path
    /// when found, or a sentinel path that the registry treats as "no prompts" when
    /// not — supports both repo-checkout layouts and trimmed published binaries.
    /// </summary>
    private static string LocatePromptsRoot()
    {
        // Anchor on a `.prompts-root` marker file so the walk-up doesn't match unrelated
        // `Prompts/` source directories on case-insensitive filesystems (Windows/macOS).
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "prompts");
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, ".prompts-root")))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        // Fallback: deterministic path that doesn't exist; FilePromptRegistry handles
        // missing roots by returning empty lookups.
        return Path.Combine(AppContext.BaseDirectory, "prompts");
    }

    /// <summary>
    /// Configures authentication and authorization. When Azure AD B2C is configured,
    /// sets up JWT Bearer auth with Microsoft Identity Web. Otherwise, registers
    /// basic authentication and authorization services.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="azureConfig">
    /// Azure configuration containing AD B2C instance, domain, and policy settings.
    /// </param>
    /// <returns>The service collection for chaining.</returns>
    /// <remarks>
    /// <para>
    /// When <see cref="AzureADB2CConfig.Instance"/> is null or empty, only
    /// <c>AddAuthentication()</c> and <c>AddAuthorization()</c> are registered.
    /// This supports local development without Azure AD.
    /// </para>
    /// <para>
    /// When B2C is configured, JWT validation enforces:
    /// <list type="bullet">
    ///   <item>Lifetime validation with zero clock skew</item>
    ///   <item>Issuer and audience validation</item>
    ///   <item>Signing key validation</item>
    /// </list>
    /// </para>
    /// </remarks>
    public static IServiceCollection AddAuthDependencies(
        this IServiceCollection services,
        AzureConfig azureConfig)
    {
        services.AddAuthorization();

        if (string.IsNullOrEmpty(azureConfig.ADB2C.Instance))
        {
            services.AddAuthentication();
            return services;
        }

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddMicrosoftIdentityWebApi(
                jwtOptions =>
                {
                    jwtOptions.TokenValidationParameters.ValidateLifetime = true;
                    jwtOptions.TokenValidationParameters.ClockSkew = TimeSpan.Zero;
                    jwtOptions.TokenValidationParameters.ValidateIssuer = true;
                    jwtOptions.TokenValidationParameters.ValidateAudience = true;
                    jwtOptions.TokenValidationParameters.ValidateIssuerSigningKey = true;
                },
                identityOptions =>
                {
                    var b2c = azureConfig.ADB2C;
                    identityOptions.Instance = b2c.Instance;
                    identityOptions.Domain = b2c.Domain;
                    identityOptions.SignUpSignInPolicyId = b2c.SignUpSignInPolicyId;
                    identityOptions.SignedOutCallbackPath = b2c.SignedOutCallbackPath;
                });

        return services;
    }

}
