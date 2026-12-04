using Domain.Common.Config.AI.A2A;
using Domain.Common.Config.AI.AIFoundry;
using Domain.Common.Config.AI.Audit;
using Domain.Common.Config.AI.BundleExecution;
using Domain.Common.Config.AI.ContextManagement;
using Domain.Common.Config.AI.Conversations;
using Domain.Common.Config.AI.DirectToolInvocation;
using Domain.Common.Config.AI.DriftDetection;
using Domain.Common.Config.AI.GitOps;
using Domain.Common.Config.AI.Hooks;
using Domain.Common.Config.AI.Iac;
using Domain.Common.Config.AI.Identity;
using Domain.Common.Config.AI.IncidentResponse;
using Domain.Common.Config.AI.Learnings;
using Domain.Common.Config.AI.SkillTraining;
using Domain.Common.Config.AI.MCP;
using Domain.Common.Config.AI.Orchestration;
using Domain.Common.Config.AI.Permissions;
using Domain.Common.Config.AI.Planner;
using Domain.Common.Config.AI.Plugins;
using Domain.Common.Config.AI.RAG;
using Domain.Common.Config.AI.HarmonicMemory;
using Domain.Common.Config.AI.Resilience;
using Domain.Common.Config.AI.Routing;
using Domain.Common.Config.AI.Sandbox;
using Domain.Common.Config.AI.Schedules;
using Domain.Common.Config.AI.Telemetry;
using Domain.Common.Config.AI.WorkflowSubmission;
using Domain.Common.Config.AI.WorkMemory;
using Domain.Common.Config.AI.SkillEvidence;

namespace Domain.Common.Config.AI;

/// <summary>
/// Configuration for AI services including MCP server/client settings,
/// agent framework, AI Foundry, and model selection.
/// </summary>
/// <remarks>
/// <para>
/// Configuration hierarchy:
/// <code>
/// AppConfig.AI
/// ├── AgentFramework    — Provider type and default deployment
/// ├── Embedding         — Optional dedicated embedding provider (falls back to AgentFramework)
/// ├── AIFoundry         — Azure AI Foundry persistent agents
/// ├── MCP               — Server-side MCP configuration (auth, tool assemblies)
/// ├── McpServers        — Client-side MCP server registry (external servers to connect to)
/// ├── A2A               — Agent-to-Agent protocol configuration
/// ├── ContextManagement — Compaction, tool result storage, and budget tracking
/// ├── Conversations     — Durable conversation transcripts shared across hosts
/// ├── Permissions       — Permission system for tool and file access approvals
/// ├── Hooks             — Lifecycle hook execution configuration
/// ├── Orchestration     — Subagent management and streaming execution
/// ├── Resilience        — LLM fallback chains, circuit breakers, retry, degraded mode
/// ├── Rag               — RAG pipeline: ingestion, retrieval, reranking, model tiering
/// ├── ModelRouting       — Unified model routing: complexity classification, tier selection, escalation
/// ├── KnowledgeBridge    — Conversation-to-Knowledge Bridge: fact extraction, confidence, timeout
/// ├── DriftDetection    — EWMA-based drift detection for quality regressions
/// ├── Learnings         — Cross-session learnings: feedback blending, decay, pruning
/// ├── WorkMemory        — Self-improving work memory: per-turn episode capture for synthesis
/// ├── SkillEvidence     — Per-turn skill performance records for on-demand skill-edit proposals
/// ├── SkillTraining     — Governed skill-training proposer and rollout runner: evidence root, agent, budget
/// ├── Planner           — Plan execution: concurrency, timeouts, persistence
/// ├── Sandbox           — Sandbox execution: resource limits, isolation, containers
/// ├── ToolOutputCompression — Tool output compression: thresholds, LLM fallback, strategies
/// ├── Plugins              — Local plugin declarations for external skill/MCP discovery
/// ├── Egress               — Per-skill outbound egress allowlist + SSRF defense
/// └── IncidentResponse     — Named incident-response plans (skill sets, autonomy overrides, gate overlays)
/// </code>
/// </para>
/// </remarks>
public class AIConfig
{
    /// <summary>
    /// Gets or sets the agent framework provider and default deployment settings.
    /// </summary>
    public AgentFrameworkConfig AgentFramework { get; set; } = new();

    /// <summary>
    /// Gets or sets the optional dedicated embedding provider used by RAG and
    /// knowledge graph features. When unset, the harness reuses the
    /// <see cref="AgentFramework"/> client for embeddings if that provider
    /// supports them (AzureOpenAI, OpenAI). Required when
    /// <see cref="AgentFramework"/> selects a chat-only provider such as
    /// Anthropic or AzureAIInference.
    /// </summary>
    public EmbeddingConfig Embedding { get; set; } = new();

    /// <summary>
    /// Gets or sets the Azure AI Foundry configuration for persistent agents.
    /// </summary>
    public AIFoundryConfig AIFoundry { get; set; } = new();

    /// <summary>
    /// Gets or sets the MCP server-side configuration (when this app is the server).
    /// </summary>
    public McpConfig MCP { get; set; } = new();

    /// <summary>
    /// Gets or sets the MCP client-side server registry (external servers to consume).
    /// </summary>
    public McpServersConfig McpServers { get; set; } = new();

    /// <summary>
    /// Gets or sets the Agent-to-Agent protocol configuration.
    /// </summary>
    public A2AConfig A2A { get; set; } = new();

    /// <summary>
    /// Gets or sets the context management configuration for compaction, tool result
    /// storage, and budget tracking.
    /// </summary>
    public ContextManagementConfig ContextManagement { get; set; } = new();

    /// <summary>
    /// Gets or sets the durable conversation transcript configuration. Shared infrastructure:
    /// every host that reads or writes conversation history binds this same section.
    /// </summary>
    public ConversationsConfig Conversations { get; set; } = new();

    /// <summary>
    /// Gets or sets the permission system configuration controlling tool and file
    /// access approvals.
    /// </summary>
    public PermissionsConfig Permissions { get; set; } = new();

    /// <summary>
    /// Gets or sets the hook system configuration for lifecycle callback execution.
    /// </summary>
    public HooksConfig Hooks { get; set; } = new();

    /// <summary>
    /// Gets or sets the orchestration configuration for subagent management and
    /// streaming tool execution.
    /// </summary>
    public OrchestrationConfig Orchestration { get; set; } = new();

    /// <summary>
    /// Gets or sets the filesystem skill discovery configuration.
    /// Controls where SKILL.md files are loaded from.
    /// </summary>
    public SkillsConfig Skills { get; set; } = new();

    /// <summary>
    /// Gets or sets the filesystem agent manifest discovery configuration.
    /// Controls where AGENT.md files are loaded from.
    /// </summary>
    public AgentsConfig Agents { get; set; } = new();

    /// <summary>
    /// Gets or sets the RAG pipeline configuration for document ingestion,
    /// retrieval, reranking, query transformation, and model tiering.
    /// </summary>
    public RagConfig Rag { get; set; } = new();

    /// <summary>
    /// Unified model routing configuration for complexity-aware tier selection.
    /// Routes agent turns, RAG operations, and supervisor delegation to appropriate model tiers.
    /// </summary>
    public ModelRoutingConfig ModelRouting { get; set; } = new();

    /// <summary>
    /// Conversation-to-Knowledge Bridge configuration controlling automatic
    /// fact extraction from agent turns into the knowledge graph.
    /// </summary>
    public KnowledgeBridgeConfig KnowledgeBridge { get; set; } = new();

    /// <summary>
    /// Remote memory-hosting configuration. Off by default — when enabled, this harness's
    /// knowledge-memory seams (<see cref="KnowledgeBridge"/>'s extraction pipeline included) are
    /// answered by an external HTTP service instead of this harness's own local memory stores.
    /// Orthogonal to <see cref="KnowledgeBridge"/>: that section decides whether the pipeline runs
    /// at all, this one decides which backend answers it.
    /// </summary>
    public RemoteMemoryConfig RemoteMemory { get; set; } = new();

    /// <summary>
    /// LLM provider resilience configuration including fallback chains,
    /// circuit breakers, retry policies, and degraded mode behavior.
    /// </summary>
    public ResilienceConfig Resilience { get; set; } = new();

    /// <summary>
    /// EWMA-based drift detection configuration for identifying quality regressions.
    /// </summary>
    public DriftDetectionConfig DriftDetection { get; set; } = new();

    /// <summary>
    /// Cross-session learnings configuration controlling feedback blending,
    /// temporal decay, pruning schedules, and drift baseline adjustment.
    /// </summary>
    public LearningsConfig Learnings { get; set; } = new();

    /// <summary>
    /// Self-improving work-memory configuration. Off by default — when enabled,
    /// <c>WorkEpisodeCaptureBehavior</c> records what the agent did on each turn (a
    /// <c>WorkEpisode</c>) so a later overnight synthesis pass can distill those trajectories
    /// into reusable lessons. Distinct from <see cref="Learnings"/> (isolated facts) and
    /// <see cref="KnowledgeBridge"/> (user/domain facts): work memory is about the agent's own
    /// task executions — what worked, what failed, and what it cost.
    /// </summary>
    public WorkMemoryConfig WorkMemory { get; set; } = new();

    /// <summary>
    /// Skill-evidence capture. Off by default — when enabled for an opted-in tenant, each agent turn
    /// records, without any model call, which skills were in play, which tools ran and how each ended, and
    /// a redacted gist of the request (<c>SkillTurnEvidence</c>), as the evidence base for proposing edits
    /// to a skill from production use. Distinct from <see cref="WorkMemory"/>: work memory is one user's
    /// lesson corpus, while skill evidence feeds a change that reaches every user of a skill.
    /// </summary>
    public SkillEvidenceConfig SkillEvidence { get; set; } = new();

    /// <summary>
    /// Harmonic memory representation (Memora port). Off by default — when enabled, the cross-session
    /// memory write path produces an indexed primary abstraction plus cue anchors over each memory value
    /// (rather than embedding the raw value), for more precise, controlled recall. The graduated
    /// <c>Mode</c> toggle governs the write-time LLM cost. Distinct from <see cref="Learnings"/> and
    /// <see cref="WorkMemory"/>: this changes how cross-session facts are represented and indexed.
    /// </summary>
    public HarmonicMemoryConfig HarmonicMemory { get; set; } = new();

    /// <summary>
    /// Configuration for recalling relevant learnings into the agent's context at turn start (the read
    /// half of the self-improving loop). Off by default; when enabled, the most task-relevant
    /// learnings — across every source, including the work-memory synthesis lessons — are injected
    /// before the model runs.
    /// </summary>
    public LearningsRecallConfig LearningsRecall { get; set; } = new();

    /// <summary>
    /// Configuration for the governed implementations behind the skill-training loop's proposer and
    /// rollout runner: where the proposer's evidence is written, which agent runs the session, and its
    /// turn budget.
    /// </summary>
    public SkillTrainingConfig SkillTraining { get; set; } = new();

    /// <summary>
    /// Bundle-execution subsystem configuration. Off by default — when enabled, the host can accept a
    /// self-contained, externally-authored agent bundle (a zip of <c>AGENT.md</c> + nested
    /// <c>SKILL.md</c> + plugin manifests), stage it to an isolated temp directory under hostile-input
    /// guards, and run it as an ephemeral agent resolved through a per-run overlay. Distinct from
    /// <see cref="Plugins"/> (host-declared local plugin directories, trusted and startup-scanned):
    /// a bundle arrives at runtime from an external caller and is confined as untrusted input.
    /// </summary>
    public BundleExecutionConfig BundleExecution { get; set; } = new();

    /// <summary>
    /// Workflow-submission surface configuration. Off by default — when enabled, the host can accept an
    /// externally-authored workflow definition over HTTP, validate it against admission caps, and persist
    /// it as an owner-scoped plan the caller can later run. Distinct from <see cref="BundleExecution"/>:
    /// a bundle is a self-contained agent delivered as an archive, whereas a workflow is a DAG of steps
    /// executed by the planner against the host's own registered tools and skills.
    /// </summary>
    public WorkflowSubmissionConfig WorkflowSubmission { get; set; } = new();

    /// <summary>
    /// Direct tool-invocation configuration. Off by default in every host — when enabled, a caller may
    /// name one of the host's registered tools and an operation and have it executed synchronously,
    /// confined to the tools their <c>Domain.AI.Bundles.CapabilityEnvelope</c> grants. Distinct
    /// from <see cref="WorkflowSubmission"/>, where an authored DAG decides which tools run: here the
    /// caller chooses directly, which is why this is the one surface in this family that stays off even
    /// in the host built to serve it.
    /// </summary>
    public DirectToolInvocationConfig DirectToolInvocation { get; set; } = new();

    /// <summary>
    /// Recurring-schedule configuration (#593). Off by default — when enabled, a caller may register
    /// a cron-driven schedule that enqueues a run of a given <c>Domain.AI.Runs.RunKind</c> on a clock,
    /// independent of any live request.
    /// </summary>
    public ScheduleConfig Schedules { get; set; } = new();

    /// <summary>
    /// Server-side evaluation configuration: the directories dataset files may be read from, and the
    /// ceilings on what a single run may spend. The defaults are unconfined and permissive because
    /// they preserve the EvalRunner CLI's local workflow; a host that exposes evaluation to any caller
    /// it does not trust must set <see cref="EvaluationConfig.DatasetRoots"/>.
    /// </summary>
    public EvaluationConfig Evaluation { get; set; } = new();

    /// <summary>
    /// Obligation-based analysis configuration (#320): extracting obligations from an artifact and
    /// dispatching one verifier per obligation. Off by default — see
    /// <see cref="ObligationConfig.Enabled"/>.
    /// </summary>
    public ObligationConfig Obligations { get; set; } = new();

    /// <summary>
    /// Artifact-grounded claim verification configuration (#319): checking a high-consequence claim
    /// against the artifact it cites. Off by default — see
    /// <see cref="ClaimVerificationConfig.Enabled"/>.
    /// </summary>
    public ClaimVerificationConfig ClaimVerification { get; set; } = new();

    /// <summary>
    /// Gets or sets right-to-erasure configuration: the key behind the pseudonymous subject reference in the erasure
    /// audit trail (#900).
    /// </summary>
    public ErasureConfig Erasure { get; set; } = new();

    /// <summary>
    /// Gets or sets which service screens request text for harmful content (#904). Defaults to allowing everything; set
    /// <c>Provider</c> to <c>AzureAIContentSafety</c> for real screening.
    /// </summary>
    public ContentSafety.ContentSafetyConfig ContentSafety { get; set; } = new();

    /// <summary>Agent Governance Toolkit configuration.</summary>
    public GovernanceConfig Governance { get; init; } = new();

    /// <summary>
    /// Scheduled audit-chain verification configuration. On by default — a background service
    /// periodically walks every hash-chained audit log and raises an alert (log + metric) when
    /// a chain has been tampered with.
    /// </summary>
    public AuditConfig Audit { get; init; } = new();

    /// <summary>
    /// Planner subsystem configuration: concurrency limits, timeouts,
    /// database path, and checkpoint behavior.
    /// </summary>
    public PlannerOptions Planner { get; set; } = new();

    /// <summary>
    /// Sandbox execution subsystem configuration: resource limits,
    /// isolation defaults, container settings, and per-tool overrides.
    /// </summary>
    public SandboxOptions Sandbox { get; set; } = new();

    /// <summary>
    /// Tool output compression configuration: thresholds, LLM fallback,
    /// and strategy selection for reducing context window consumption.
    /// </summary>
    public ToolOutputCompressionConfig ToolOutputCompression { get; set; } = new();

    /// <summary>
    /// Plugin system configuration: local plugin declarations for external skill
    /// and MCP server discovery from external directories.
    /// </summary>
    public PluginsConfig Plugins { get; set; } = new();

    /// <summary>
    /// Agent identity subsystem configuration (PR-1). Off by default — when
    /// enabled, <c>AgentFactory</c> resolves an <c>AgentIdentity</c> via the
    /// registered <c>IAgentIdentityResolver</c> at agent construction and stamps
    /// it onto <c>IAgentExecutionContext</c> for outbound RBAC checks.
    /// </summary>
    public AgentIdentityConfig Identity { get; set; } = new();

    /// <summary>
    /// Eval dashboard persistence configuration (Sub-phase 5.4). Off by default;
    /// host opts in to durable ingest by setting <see cref="EvalDashboardOptions.PersistenceEnabled"/>.
    /// </summary>
    public EvalDashboardOptions EvalDashboard { get; set; } = new();

    /// <summary>
    /// Prompt-usage persistence configuration (Sub-phase 5.3). Off by default; host
    /// opts in to durable SQLite usage history by setting
    /// <see cref="PromptUsageOptions.PersistenceEnabled"/>. Forwarded into
    /// <c>AddPromptRegistry</c> by the composition root, since the registry takes the
    /// options instance directly rather than resolving <c>IOptions&lt;PromptUsageOptions&gt;</c>.
    /// </summary>
    public PromptUsageOptions PromptUsage { get; set; } = new();

    /// <summary>
    /// Sandbox capability-enforcement configuration: the default granted capability set,
    /// the per-tool override (restrict-only) surface, the dedicated workspace root, and
    /// the <see cref="SandboxConfig.Enabled"/> kill-switch. Distinct from <see cref="Sandbox"/>
    /// (<c>SandboxOptions</c>), which carries resource limits, isolation defaults, and
    /// container settings. Bound to <c>AppConfig:AI:SandboxCapabilities</c>; consumed via
    /// <c>IOptionsMonitor&lt;SandboxConfig&gt;</c> by the capability enforcement pipeline.
    /// </summary>
    public SandboxConfig SandboxCapabilities { get; set; } = new();

    /// <summary>
    /// ChangeProposal pipeline configuration (PR-2). Off by default — when
    /// enabled the orchestrator defaults to Shadow mode so a misconfigured
    /// rollout never silently applies real changes.
    /// </summary>
    public ChangesConfig Changes { get; set; } = new();

    /// <summary>
    /// Per-skill outbound egress layer configuration (PR-3b). Off by default —
    /// when enabled the named <c>HttpClient</c> ("egress") composes the
    /// harness's allowlist <c>DelegatingHandler</c> above a
    /// <c>Microsoft.Security.AntiSSRF</c> handler so RFC 1918 / link-local /
    /// loopback / IMDS denies and connect-time DNS validation are enforced
    /// alongside the per-skill hostname allowlist.
    /// </summary>
    public EgressConfig Egress { get; set; } = new();

    /// <summary>
    /// Incident-response plan registry (PR-5). Empty by default — the resolver
    /// returns <c>null</c> for every incident type so the orchestrator
    /// behaves identically to a host with no incident concept at all.
    /// </summary>
    public IncidentResponsePlanConfig IncidentResponse { get; set; } = new();

    /// <summary>
    /// GitOps skill pack configuration (PR-9). Off by default — when enabled,
    /// the startup validator requires <c>ActiveController</c> to be set,
    /// a configured K8sGPT MCP server entry under <c>McpServers.Servers</c>,
    /// and the active controller's API base URL. No graceful degradation:
    /// misconfiguration fails-loud at boot rather than shipping a half-working
    /// skill at runtime.
    /// </summary>
    public GitOpsConfig GitOps { get; set; } = new();

    /// <summary>
    /// IaC skill pack configuration (PR-10). Off by default — when enabled, the
    /// startup validator requires each enabled backend (terraform/bicep) to carry
    /// a pinned CLI version and a valid blocking-severity. Generation/plan/scan
    /// run inside the PR-3 sandbox; the skill never deploys.
    /// </summary>
    public IacConfig Iac { get; set; } = new();

    /// <summary>
    /// Telemetry-layer configuration (PR-11). Wraps the OTel GenAI
    /// content-capture toggles; OFF by default so a fresh consumer never
    /// silently emits prompt / tool / Magentic content into traces. See
    /// <see cref="TelemetryConfig.ContentCapture"/>.
    /// </summary>
    public TelemetryConfig Telemetry { get; set; } = new();
}
