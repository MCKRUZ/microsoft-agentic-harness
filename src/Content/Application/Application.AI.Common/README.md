# Application.AI.Common

## What This Is

Application.AI.Common is the brain of the agentic harness. While Application.Common handles generic request plumbing (validation, caching, timeouts), this project handles everything that makes the system an *agent* platform: tool permission enforcement, content safety screening, context budget tracking, prompt composition, hook lifecycle management, governance policy evaluation, and the factories that wire agents together from their manifests. Think of it as the control tower that decides what an agent is allowed to do, how much context it has left, and whether its inputs are safe.

It solves the problem of scattered agent infrastructure: without a centralized Application layer for AI concerns, every handler would re-implement permission checks, every tool call would skip safety screening, and context budgets would be untracked until the LLM returned a "context too long" error.

This project depends on Application.Common (pipeline behaviors, logging), Domain.AI (agent/skill/tool domain models), and Domain.Common (Result pattern, config). It is depended upon by Application.Core (CQRS handlers), Infrastructure.AI (implementations), and Presentation layers.

## Architecture Context

```
                    ┌─────────────────────────┐
                    │     Presentation         │  (calls AddApplicationAIDependencies)
                    └────────────┬────────────┘
                                 │
                    ┌────────────▼────────────┐
                    │     Infrastructure.AI    │  (implements the 300+ interfaces defined here)
                    └────────────┬────────────┘
                                 │
        ┌────────────────────────┼──────────────────────────┐
        │                        │                          │
┌───────▼────────┐   ┌──────────▼──────────┐   ╔══════════▼══════════╗
│ Application.Core│   │ Application.Common   │   ║ Application.AI.Common║
│ (uses factories │   │ (generic pipeline)   │   ║ ← YOU ARE HERE      ║
│  and contexts)  │   └──────────────────────┘   ╚══════════╤══════════╝
└────────┬────────┘                                         │
         └──────────────────────────────────────────────────┤
                    ┌────────────────────────────────────────┤
                    │               ┌────────────────────────┤
            ┌───────▼───────┐  ┌───▼───────────┐  ┌────────▼────────┐
            │  Domain.AI     │  │ Domain.Common  │  │ App.Common      │
            └───────────────┘  └───────────────┘  └─────────────────┘
```

This is an Application layer project, so it defines interfaces (contracts) and orchestration logic but never touches external services directly. It cannot reference HTTP clients, database connections, or AI SDK implementations -- only their abstractions. The 300+ interfaces it defines are implemented by Infrastructure projects.

## Key Concepts

### The Agent-Specific Pipeline

When a request flows through MediatR, it passes through Application.Common's generic behaviors first, then the AI-specific ones. MediatR runs the first-registered behavior outermost, and the composition root registers Application.Common's first. There are 23 MediatR pipeline behaviors: 6 common (validation, authorization, idempotency, caching, tracing, timeout) and 17 AI behaviors, in this order (`DependencyInjection.cs` is the authoritative list):

```
Request enters
  → Application.Common (6): validation, authorization, idempotency, caching, tracing, timeout
  → UnhandledExceptionBehavior          Safety net — logs with agent context, then rethrows
  → AmbientRequestScopeBehavior         Publishes the request's DI scope for singleton-cached agents' context providers
  → AgentContextPropagationBehavior     Sets scoped agent identity (AgentId, ConversationId, TurnNumber)
  → AgentIdentityResolutionBehavior     Stamps the agent's workload identity (no-op unless AI.Identity.Enabled)
  → AuditTrailBehavior                  Records who did what, when, and the outcome
  → PromptInjectionBehavior             Local scan for injection patterns, before any external call
  → ContentSafetyBehavior               Screens IContentScreenable input with the configured provider
  → TokenBudgetBehavior                 Pre-flight token budget gate for IConsumesTokens requests
  → HookBehavior                        Fires pre/post lifecycle hooks
  → RetrievalAuditBehavior              Records RAG retrieval metrics
  → ResponseSanitizationBehavior        Inert: acts only on IToolRequest, so it never runs
  → ToolOutputCompressionBehavior       Inert: acts only on IToolRequest, so it never runs
  → KnowledgeExtractionBehavior         Post-turn: extracts facts into the knowledge graph via IKnowledgeMemory
  → WorkEpisodeCaptureBehavior          Post-turn: records what the agent did as a work episode (no model call)
  → SkillEffectivenessTrackingBehavior  Post-turn: records whether the turn succeeded, per skill
  → SkillEvidenceCaptureBehavior        Post-turn: records skill evidence (SkillEvidenceConfig.Enabled, default false)
  → PromptUsageTrackingBehavior         Forwards tracked prompt usage to IPromptUsageRecorder
  → Handler
```

> **Tool-call authorization** (permission ACLs, graded-autonomy risk, declarative policy) does **not**
> run as a MediatR behavior. The agent's autonomous tool calls never produce a MediatR request, so
> per-call tool governance runs on the live tool path in `IToolInvocationGovernor` (via
> `GovernedAIFunction`), which consults the permission resolver. It runs only when governance
> enforcement is active: always on Execution API bundle runs (a per-caller capability envelope is in
> scope, and the run fails closed), and on ordinary agent turns only if
> `AppConfig:AI:Governance:EnforceToolInvocation` is `true`. It defaults to `false` and no shipped host
> sets it, so on ordinary turns the governor passes calls through. Plugin/skill allowed- and
> denied-tool filtering and file-tool folder limits apply regardless. The earlier
> `ToolPermissionBehavior` / `GovernancePolicyBehavior` were removed because nothing implements
> `IToolRequest` in production, so they never fired.
>
> **Tool output** is handled on the live tool path by `ToolCallAdmissionPipeline`
> (`Services/Governance/ToolCallAdmissionPipeline.cs`): output over 50,000 characters is cut, and the
> agent can fetch the remainder with `tool_result_fetch`; output is sanitized (credential redaction,
> injection scrubbing, exfiltration-URL detection) in `SanitizeOrRedact`. This is on by default: the
> real sanitizer is registered whenever any governance kernel flag is on (`EnableResponseSanitization`
> defaults `true`, and shipped hosts also set `EnableMcpSecurity`), so setting
> `EnableResponseSanitization` to `false` alone does not turn it off; with every flag off, a no-op
> sanitizer is registered. The
> `ResponseSanitizationBehavior` and `ToolOutputCompressionBehavior` MediatR behaviors act only on
> `IToolRequest`, which no production request implements, so they never run.

Requests opt into specific behaviors via marker interfaces:

```csharp
// This command participates in content safety, agent context, and observability:
public record ExecuteAgentTurnCommand :
    IRequest<AgentTurnResult>,
    IAgentScopedRequest,       // → AgentContextPropagation activates
    IContentScreenable,        // → ContentSafetyBehavior screens input
    IHasObservabilitySession   // → Records metrics to observability store
{
    public string ContentToScreen => UserMessage;
    public ContentScreeningTarget ScreeningTarget => ContentScreeningTarget.Input;
    public string AgentId => AgentName;
    // ...
}
```

### Agent Factories

Two factories handle the complex construction of agent instances:

**AgentFactory** creates fully-configured `AIAgent` instances from the Microsoft.Agents.AI framework. It:
1. Validates the requested AI provider is configured
2. Creates a chat client via `IChatClientFactory`
3. Builds the chat-client pipeline, in builder order: `TurnTokenScopeMiddleware` → `UseFunctionInvocation` → `TurnTokenCeilingMiddleware` → `ToolCallEvidenceObserver` → `UseOpenTelemetry` → `ObservabilityMiddleware` → `ToolDiagnosticsMiddleware` → the optional `ContextCompactionMiddleware` / `CacheStatsEnrichingChatClient` / `SkillPrerequisiteMiddleware` wrappers (the last enforces multi-skill prerequisites) → `OfferedToolsGuardMiddleware` (a call to a tool the model was not offered is answered "not available" by the tool loop's invoker instead of run) → `UseDistributedCache` last
4. Wires tools and context providers
5. Returns a ready-to-use agent

```csharp
// Creating an agent from a skill:
var agent = await agentFactory.CreateAgentFromSkillAsync("research-agent");

// Multi-skill agent with merged instructions, tools, and prerequisite ordering:
var agent = await agentFactory.CreateAgentFromSkillsAsync(
    new[] { "research-agent", "orchestrator-agent" }, new SkillAgentOptions());

// Batch creation by category:
var analysts = await agentFactory.CreateAgentsByCategoryAsync("analysis");

// Provisioning a persistent agent on Azure AI Foundry:
var (agent, agentId) = await agentFactory.CreatePersistentAgentAsync(context);
```

**AgentExecutionContextFactory** maps a `SkillDefinition` to a runtime `AgentExecutionContext`. It resolves tools (MCP-first, then keyed DI fallback), assembles instructions, configures middleware, and sets deployment parameters. For multi-skill agents it also:
- Merges instructions and tool sets across skills
- Supports dual skill mode (Managed uses ToolDeclarations, Injected gets all MCP tools)
- Applies plugin-boundary governance filtering (AllowedTools/DeniedTools from PluginDeclaration)
- Computes the `SkillPrerequisiteMap` for prerequisite middleware
- Enforces required tool resolution (throws for unresolvable required tools)

### Context Budget Tracking

The `ContextBudgetTracker` is the agent's accountant, and does accounting only. `RecordAllocation(agentName, component, tokens)` records what a component used, `GetRemainingBudget(agentName, totalBudget)` reports what is left, and `EnsureBudget(agentName, additionalTokens, totalBudget)` throws `ContextBudgetExceededException` when the addition would not fit. It logs a warning once utilization passes 80%.

```csharp
// Recording usage and checking budget before adding a skill:
contextBudgetTracker.RecordAllocation(agentName, "system_prompt", systemPromptTokens);
var remaining = contextBudgetTracker.GetRemainingBudget(agentName, totalBudget);
contextBudgetTracker.EnsureBudget(agentName, skillTokens, totalBudget); // throws ContextBudgetExceededException
```

Progressive skill loading itself is delegated to the Agent Framework's `AgentSkillsProvider`, wired in `AgentExecutionContextFactory`. It advertises each skill's name and description in the system prompt and exposes `load_skill`, `read_skill_resource`, and `run_skill_script` tools the model calls on demand. The harness supplies a no-op script runner, so `run_skill_script` is inert here by design. `read_skill_resource` exists but the loader does not populate Tier-3 resource lists.

> **On-demand disclosure.** Skills the framework provider can register are disclosed on demand: the body is kept out of the static system prompt, and its tokens are charged when the model pulls it (`Services/Skills/BudgetChargingSkill`). Skills it cannot register (an id that is not kebab-case, or no description) keep their body inline in the system prompt; `AgentExecutionContextFactory.SkillDisclosure.cs` logs them at Debug.

### Tool Conversion (ITool to AITool)

The harness has its own `ITool` interface -- richer than the framework's `AITool`, with named operations, concurrency classification, and structured execution results. The `AIToolConverter` bridges the gap:

```csharp
// ITool (harness abstraction):
public interface ITool
{
    string Name { get; }
    string Description { get; }
    IReadOnlyList<string> SupportedOperations { get; }
    bool IsReadOnly => false;
    Task<ToolResult> ExecuteAsync(string operation, IReadOnlyDictionary<string, object?> parameters, CancellationToken ct);
}

// AIToolConverter transforms this into an AIFunction the LLM sees:
var aiTools = resolvedTools.Select(t => converter.Convert(t)).OfType<AITool>().ToList();
// These go into ChatOptions.Tools for the chat completion call
```

### Content Safety Screening

The `ContentSafetyBehavior` screens any request implementing `IContentScreenable`. If the safety service blocks the content, the handler never executes:

```csharp
// Input is screened before reaching the handler:
var result = await _safetyService.ScreenAsync(screenable.ContentToScreen, ct);
if (result.IsBlocked)
    return Result<T>.ContentBlocked(result.BlockReason);
```

Content safety screens user input only (requests implementing `IContentScreenable`); model output is not screened.

### The 300+ Interfaces

The interface surface defines the contracts that Infrastructure must implement:

| Category | Interfaces | Purpose |
|----------|-----------|---------|
| **Agent** | `IAgentFactory`, `IChatClientFactory`, `IAgentExecutionContext` | Agent creation and LLM client management |
| **Agents** | `IAgentMailbox`, `ISubagentProfileRegistry`, `ISubagentToolResolver` | Inter-agent messaging, subagent orchestration |
| **Attestation** | `IAttestationService`, `IAttestationStore` | HMAC-signed execution attestations and audit persistence |
| **Compaction** | `IContextCompactionService`, `IAutoCompactStateMachine`, `ICompactionStrategyExecutor` | Context window reduction when budget exhausted |
| **Compression** | `ICompressionStrategy`, `IToolOutputCompressor` | Tool output compression with strategy dispatch; used only by the inert `ToolOutputCompressionBehavior`, so never run |
| **Config** | `IConfigDiscoveryService` | Filesystem config file discovery |
| **Connectors** | `IConnectorClient`, `IConnectorClientFactory`, `ConnectorToolAdapter` | External service integrations as tools |
| **Context** | `IContextBudgetTracker`, `IToolResultStore` | Token budget accounting and tool-result storage |
| **Governance** | `IGovernancePolicyEngine`, `IGovernanceAuditService`, `IMcpSecurityScanner`, `IPromptInjectionScanner` | Policy enforcement and threat detection |
| **Hooks** | `IHookExecutor`, `IHookRegistry` | Lifecycle event interception |
| **KnowledgeGraph** | `IKnowledgeGraphStore`, `IKnowledgeMemory`, `IFeedbackStore`, `IProvenanceStamper` | Graph-backed cross-session memory |
| **WorkMemory** | `IWorkEpisodeStore`, `IWorkEpisodeSynthesizer` | Work episodes captured per turn and their later synthesis |
| **MetaHarness** | `IEvaluationService`, `IHarnessProposer`, `ISnapshotBuilder` | Automated harness optimization |
| **Permissions** | `IDenialTracker`, `IPatternMatcher`, `IPermissionRuleProvider`, `ISafetyGateRegistry` | Tool access control |
| **Planner** | `IPlanExecutor`, `IPlanValidator`, `IPlanStateStore`, `IPlanProgressNotifier`, `IPlanStepExecutor`, `IPlanGenerator` | DAG-based plan execution, validation, persistence, and generation |
| **Plugins** | `IPluginLoader`, `IPluginManifestReader`, `IPluginRegistry` | Local plugin loading, manifest reading, and tracking |
| **Prompts** | `ISystemPromptComposer`, `IPromptSectionProvider`, `IPromptSectionCache`, `IPromptCacheTracker` | System prompt assembly and caching |
| **RAG** | `IRagOrchestrator`, `IHybridRetriever`, `IVectorStore`, `IReranker`, `ICragEvaluator`, etc. | Full RAG pipeline (32 interfaces) |
| **Safety** | `ITextContentSafetyService` | Content screening |
| **Sandbox** | `ISandboxExecutor`, `ICapabilityEnforcer`, `IProcessResourceLimiter` | Sandboxed tool execution with capability-based permissions |
| **Skills** | `ISkillPrerequisiteResolver`, `ISkillCompletionTracker` | Prerequisite ordering and conversation-scoped completion tracking (SKILL.md content loading is owned by MAF's `AgentSkillsProvider`) |
| **Tools** | `ITool`, `IToolConverter`, `IToolExecutionStrategy`, `IToolConcurrencyClassifier`, `IFileSystemService` | Tool abstraction and execution |
| **Traces** | `IExecutionTraceStore`, `ITraceWriter` | Execution trace persistence |

### OpenTelemetry Metrics

23 metric classes track agent operations across the system. All create their instruments on the shared `AppInstrument.Meter` (`Domain.Common/Telemetry`), which `AppTelemetryConfigurator` registers. A selection:

- `ContentSafetyMetrics` -- Evaluations (counter), Blocks (counter by category)
- `ContextBudgetMetrics` -- Compactions (counter), token and utilization histograms
- `LlmUsageMetrics` -- Tokens per turn and cost per turn (histograms), cost counters (estimated, actual, cache savings), cache read/write counters
- `OrchestrationMetrics` -- Conversation duration, turns per conversation, tool calls, plus turn, error and active-run counters
- `SessionMetrics` -- Sessions started (counter), session cost (histogram)
- `ToolExecutionMetrics` -- Execution duration (histogram), invocations, errors and empty results (counters), result size (histogram)

## Project Structure

```
Application.AI.Common/
├── DependencyInjection.cs             # Registers 17 behaviors, factories, services
├── Categorization/
├── CQRS/                              # Bundles, Changes, Evaluation, Prompts, Safety, Schedules, SkillTraining, Workflows
├── Evaluation/                        # Eval runner interfaces, judges, metrics
├── Exceptions/                        # 20 agent-specific exceptions (plus the IScreeningRefusal interface)
│   ├── AgentExecutionException.cs     # Agent turn failure
│   ├── AttackDetectionException.cs    # Prompt injection detected
│   ├── ContentSafetyException.cs      # Content blocked
│   ├── ContextBudgetExceededException.cs  # Token limit hit
│   ├── McpConnectionException.cs      # MCP server unreachable
│   ├── SkillNotFoundException.cs      # Skill ID not in registry
│   ├── SkillParsingException.cs       # Malformed SKILL.md
│   ├── ToolExecutionException.cs      # Tool returned error
│   └── ... (12 more)
├── Extensions/                        # AgentContext helpers, structured logging
├── Factories/
│   ├── AgentFactory.cs                # Creates AIAgent with full middleware pipeline
│   └── AgentExecutionContextFactory.cs # Maps SkillDefinition → runtime context
├── Helpers/
│   ├── PromptTemplateHelper.cs        # Mustache-style {{variable}} substitution
│   └── TokenEstimationHelper.cs       # Approximate token counting
├── Interfaces/                        # 300+ contracts across 49 subdirectories
│   ├── Attestation/
│   │   ├── IAttestationService.cs     # HMAC sign/verify tool execution attestations
│   │   └── IAttestationStore.cs       # Persist/retrieve attestations for audit trail
│   ├── Planner/
│   │   ├── IPlanExecutor.cs           # ExecuteAsync, CancelAsync, RetryStepAsync
│   │   ├── IPlanValidator.cs          # DAG validation (cycles, reachability, edges)
│   │   ├── IPlanStateStore.cs         # SavePlan, LoadPlan, UpdateStepState, Checkpoint, Resume
│   │   ├── IPlanProgressNotifier.cs   # Real-time step/plan progress notifications
│   │   ├── IPlanStepExecutor.cs       # Step-type-specific execution (keyed by StepType)
│   │   └── IPlanGenerator.cs          # LLM-based plan generation from natural language
│   ├── Sandbox/
│   │   ├── ISandboxExecutor.cs        # Isolated tool execution (keyed by SandboxIsolationLevel)
│   │   ├── ICapabilityEnforcer.cs     # Three-phase capability permission resolution
│   │   └── IProcessResourceLimiter.cs # OS-level process resource limits (Job Objects)
│   ├── Compression/
│   │   ├── ICompressionStrategy.cs    # Strategy for content-type-specific compression (inert path)
│   │   └── IToolOutputCompressor.cs   # Orchestrates detection + strategy dispatch (inert path)
│   ├── Plugins/
│   │   ├── IPluginLoader.cs           # Load plugins from local directories
│   │   ├── IPluginManifestReader.cs   # Read plugin.json manifests
│   │   └── IPluginRegistry.cs         # Track loaded plugins
│   ├── Skills/
│   │   └── ISkillCompletionTracker.cs # Conversation-scoped prerequisite tracking
│   ├── SkillTraining/
│   │   ├── IGateEvaluator.cs          # Pure gate decision (Hard/Soft/Mixed, strict-greater)
│   │   ├── IPatchProposer.cs          # The "optimizer" role — reflects on rollouts, emits a Patch
│   │   ├── IPatchAggregator.cs        # Dedup equivalent edits, sum SupportCount across patches
│   │   ├── IEditSelector.cs           # Rank by support + merge level, top-K clip (LR budget)
│   │   ├── ILrScheduler.cs            # (step, totalSteps, lrStart, lrMin) → int edits/step
│   │   ├── IRolloutRunner.cs          # Run candidate skill against an item batch
│   │   └── ISkillTrainingCheckpointStore.cs   # Save/Get/GetBest/List checkpoints per run
│   └── ... (42 other subdirectories)
├── Json/
├── MediatRBehaviors/
│   ├── AgentContextPropagationBehavior.cs  # Sets scoped agent identity
│   ├── AgentIdentityResolutionBehavior.cs  # Stamps workload identity (no-op unless AI.Identity.Enabled)
│   ├── AmbientRequestScopeBehavior.cs # Publishes the request's DI scope as the ambient scope
│   ├── AuditTrailBehavior.cs          # Records who/what/when/outcome
│   ├── ContentSafetyBehavior.cs       # Input screening
│   ├── HookBehavior.cs               # Pre/post lifecycle hooks
│   ├── KnowledgeExtractionBehavior.cs # Post-turn facts into the knowledge graph
│   ├── PromptInjectionBehavior.cs     # Injection attack detection
│   ├── PromptUsageTrackingBehavior.cs # Forwards tracked prompt usage to the recorder
│   ├── ResponseSanitizationBehavior.cs # Inert: acts only on IToolRequest
│   ├── RetrievalAuditBehavior.cs      # RAG retrieval metrics
│   ├── SkillEffectivenessTrackingBehavior.cs  # Post-turn per-skill success
│   ├── SkillEvidenceCaptureBehavior.cs # Post-turn skill evidence (off by default)
│   ├── TokenBudgetBehavior.cs         # Pre-flight token budget gate (IConsumesTokens)
│   ├── ToolOutputCompressionBehavior.cs # Inert: acts only on IToolRequest
│   ├── UnhandledExceptionBehavior.cs  # Outer safety net
│   └── WorkEpisodeCaptureBehavior.cs  # Post-turn work-episode capture
├── Middleware/
│   ├── CacheStatsEnrichingChatClient.cs # Optional chat-client wrapper
│   ├── ContextCompactionMiddleware.cs # Optional chat-client wrapper (opt-in compaction)
│   ├── ObservabilityMiddleware.cs     # Chat client middleware: tracks LLM calls
│   ├── OfferedToolsGuardMiddleware.cs # Stops calls to tools the model was not offered
│   ├── SkillPrerequisiteMiddleware.cs # Enforces skill prerequisite ordering per-turn
│   ├── ToolCallEvidenceObserver.cs    # Chat client middleware: observes tool calls
│   ├── ToolDiagnosticsMiddleware.cs   # Chat client middleware: logs tool usage
│   ├── TurnTokenCeilingMiddleware.cs  # Removes tools once a message spends its token budget
│   └── TurnTokenScopeMiddleware.cs    # Opens or joins the message's token total
├── Models/
│   ├── Context/ContextModels.cs       # Token allocation, budget status
│   ├── SkillPrerequisiteMap.cs        # Prerequisite graph with cycle detection
│   └── Tools/                         # ToolExecutionProgress, Request, Result
├── Notifications/                     # Null* notifiers
├── OpenTelemetry/
│   ├── AiTelemetryConfigurator.cs     # Adds AI framework OTel sources
│   ├── Instruments/AiSourceNames.cs   # Source name constants
│   ├── Metrics/                       # 23 metric classes on the shared AppInstrument.Meter
│   └── Processors/                    # AgentFramework + Conversation span processors
├── Pricing/                           # LlmCostCalculator
├── Prompts/
├── Services/
│   ├── Agent/
│   │   ├── AgentExecutionContext.cs    # IAgentExecutionContext implementation (scoped)
│   │   └── ToolPermissionFilter.cs    # Filters tools by permission rules
│   ├── Context/
│   │   └── ContextBudgetTracker.cs    # Token budget accounting
│   ├── LlmUsageCapture.cs             # Per-turn token/cost accumulator
│   ├── Skills/
│   │   └── InMemorySkillCompletionTracker.cs  # In-memory prerequisite completion tracking
│   ├── SkillTraining/                 # SkillOpt-port skill-document training loop (pure components)
│   │   ├── PatchApplier.cs             # Apply ordered edits to markdown; per-edit success/failure report
│   │   ├── GateEvaluator.cs            # Pure gate (Hard/Soft/Mixed projection, finite-checked)
│   │   ├── PatchAggregator.cs          # Dedup edits by (Op, Target, Content), sum SupportCount
│   │   ├── TopKEditSelector.cs         # Stable ranking by support → merge level → insertion order
│   │   ├── RolloutBatchScorer.cs       # Project per-item rollouts to batch (hard, soft) means
│   │   ├── InMemorySkillTrainingCheckpointStore.cs  # Best + latest 64 per run; concurrent-safe
│   │   ├── NotConfiguredPatchProposer.cs    # Fail-fast placeholder; Infrastructure replaces it
│   │   ├── NotConfiguredRolloutRunner.cs    # Fail-fast placeholder; Infrastructure replaces it
│   │   └── Schedulers/                # CosineScheduler, LinearScheduler, ConstantScheduler, SchedulerArgs
│   ├── Tools/
│   │   ├── AIToolConverter.cs         # ITool → AIFunction bridge
│   │   └── ToolDescriptionBuilder.cs  # Generates LLM-friendly tool descriptions
│   └── ... (more)
├── Skills/                            # EgressManifestValidator
└── StructuredOutput/
```

### Skill Training CQRS

The `CQRS/SkillTraining/` subtree wires the SkillOpt-port training loop into the standard MediatR pipeline:

| Command | Purpose |
|---|---|
| `TrainSkillCommand` | Main orchestrator. Chains rollout → reflect → aggregate → select → apply → gate for N epochs × M steps with patience-based early stop. |
| `GateCandidateSkillCommand` | Pure gate decision over pre-computed (hard, soft) scores; returns `GateResult{Action, ...}`. |
| `ReflectOnFailuresCommand` | Delegates to `IPatchProposer`; converts exceptions to stable scrubbed `Result.Fail` codes (no exception text leaks). |
| `SlowUpdateCommand` | Paired longitudinal classification (improved/regressed/persistent_fail/stable_success) + guidance synthesis at epoch boundary. |
| `MetaSkillUpdateCommand` | Distils a cross-epoch lesson via `IExperienceDistiller` and stores it through `IExperienceLibrary` under `skill-training/experience/{domain}/{skillId}/{runId}/{epoch}`. |

All validators enforce score ranges in [0, 1] and cross-field invariants (`BestStep ≤ GlobalStep`, `IncludeSuccesses=false` requires ≥1 failure rollout); `GateCandidateSkillCommandValidator` also caps skill strings at `MaxSkillLength = 262_144`. DI is auto-wired via `AddSkillTrainingDependencies()` from `Application.AI.Common/Extensions/`; the `NotConfigured*` defaults are fail-fast placeholders that Infrastructure replaces with `AgenticPatchProposer` and `GovernedRolloutRunner`.

## Key Types Reference

| Type | Purpose | Used By |
|------|---------|---------|
| **Factories** | | |
| `AgentFactory` | Creates AIAgent with middleware pipeline | AgentConversationCache (consumed by ExecuteAgentTurnCommandHandler) |
| `AgentExecutionContextFactory` | SkillDefinition → AgentExecutionContext | AgentFactory |
| **Behaviors** | | |
| `ContentSafetyBehavior<,>` | Input screening via ITextContentSafetyService | IContentScreenable requests |
| `HookBehavior<,>` | Pre/post lifecycle hook dispatch | All requests (checks hook registry) |
| `IToolInvocationGovernor` | Tool permission + graded-autonomy risk + policy on the live tool path, only when governance enforcement is active | GovernedAIFunction (agent tool calls) |
| **Services** | | |
| `ContextBudgetTracker` | Tracks token allocation per agent | AgentExecutionContextFactory, PerTurnBudgetContextProvider, BudgetChargingSkill, SessionStateSectionProvider |
| `AIToolConverter` | Converts ITool → AIFunction | AgentFactory tool wiring |
| **Interfaces** | | |
| `IRagOrchestrator` | Full RAG pipeline entry point | DocumentSearchTool, SearchDocumentsQueryHandler |
| `ITool` | Framework-independent tool contract | All tool implementations |
| `IGovernancePolicyEngine` | Policy evaluation | IToolInvocationGovernor |
| **Planner** | | |
| `IPlanExecutor` | DAG plan execution with checkpoint/resume | ExecutePlanCommandHandler |
| `IPlanValidator` | Structural + semantic plan validation | PlanExecutor, CreatePlanCommandHandler |
| `IPlanStateStore` | Plan persistence with optimistic concurrency | PlanExecutor, all Planner CQRS handlers |
| `IPlanProgressNotifier` | Real-time plan/step progress events | PlanExecutor, Presentation layer |
| `IPlanStepExecutor` | Step-type-specific execution (keyed DI) | PlanExecutor.Scheduling |
| `IPlanGenerator` | LLM-based plan generation | GeneratePlanCommandHandler |
| **Sandbox** | | |
| `ISandboxExecutor` | Isolated tool execution (keyed DI) | ToolUseStepExecutor |
| `ICapabilityEnforcer` | Capability-based permission enforcement | ToolUseStepExecutor, sandbox executors |
| `IProcessResourceLimiter` | OS-level process resource limits | ProcessSandboxExecutor |
| **Attestation** | | |
| `IAttestationService` | HMAC sign/verify execution results | Sandbox executors, ToolUseStepExecutor |
| `IAttestationStore` | Attestation audit trail persistence | PlanExecutor, audit queries |
| **Compression** | | |
| `ToolOutputCompressionBehavior<,>` | Compresses large tool outputs by content type (inert: acts only on `IToolRequest`, which no production request implements) | None in production |
| `ICompressionStrategy` | Content-type-specific compression strategy (inert path) | ToolOutputCompressor |
| `IToolOutputCompressor` | Orchestrates content detection + strategy dispatch (inert path) | ToolOutputCompressionBehavior |
| **Plugins** | | |
| `IPluginRegistry` | Track and lookup loaded plugins | AgentExecutionContextFactory |
| `IPluginLoader` | Load plugins from local directories | Startup, plugin discovery |
| **Skills (Prerequisite)** | | |
| `SkillPrerequisiteMiddleware` | Enforces skill prerequisite ordering per-turn | DelegatingChatClient pipeline |
| `ISkillCompletionTracker` | Conversation-scoped prerequisite tracking | SkillPrerequisiteMiddleware |
| `SkillPrerequisiteMap` | Prerequisite graph with topological cycle detection | AgentFactory, middleware |

## Common Tasks

### How to Add a New Pipeline Behavior (Agent-Specific)

1. Create the behavior in `MediatRBehaviors/`:

```csharp
public sealed class MyAgentBehavior<TRequest, TResponse>
    : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
{
    public async Task<TResponse> Handle(
        TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken ct)
    {
        if (request is not IMyAgentMarker agentRequest)
            return await next();  // Only activate for marked requests

        // Your pre-handler logic (e.g., check something)
        var response = await next();
        // Your post-handler logic (e.g., record something)
        return response;
    }
}
```

2. Register in `DependencyInjection.cs` (position relative to other behaviors matters):

```csharp
services.AddTransient(typeof(IPipelineBehavior<,>), typeof(MyAgentBehavior<,>));
```

### How to Define a New Interface for Infrastructure to Implement

1. Create in the appropriate `Interfaces/` subdirectory:

```csharp
namespace Application.AI.Common.Interfaces.MyFeature;

public interface IMyFeatureService
{
    Task<Result<MyOutput>> ProcessAsync(MyInput input, CancellationToken ct = default);
}
```

2. The implementation goes in `Infrastructure.AI/` or `Infrastructure.Common/`
3. Registration goes in the Infrastructure project's `DependencyInjection.cs`

### How to Add a New Metric

1. Create a static class in `OpenTelemetry/Metrics/` that creates its instruments on the shared `AppInstrument.Meter`:

```csharp
public static class MyFeatureMetrics
{
    public static readonly Counter<long> Operations = AppInstrument.Meter.CreateCounter<long>(
        "harness.my_feature.operations",
        description: "Number of my feature operations");
}
```

2. No extra registration is needed: `AppTelemetryConfigurator` already adds the `AgenticHarness` meter that `AppInstrument.Meter` uses. (`AiTelemetryConfigurator` only adds framework sources: Microsoft.Agents.AI, Microsoft.Extensions.AI, SemanticKernel.)

## Dependencies

| Reference | Why |
|-----------|-----|
| `Application.Common` | Pipeline behavior base, logging, DI patterns |
| `Domain.AI` | Agent manifests, skill definitions, tool declarations, telemetry conventions |
| `Microsoft.Agents.AI` | Agent framework (`AIAgent`, `ChatClientAgent`, `ChatClientAgentOptions`) |
| `Microsoft.Extensions.AI` | Chat client abstraction (`IChatClient`, `AITool`, `ChatOptions`) |
| `Azure.AI.Agents.Persistent` | Persistent agent storage API for AI Foundry provisioning |
| `Microsoft.Extensions.Caching.Abstractions` | `IDistributedCache` for middleware pipeline |

## Testing

Tests live in `Application.AI.Common.Tests`. Key test strategies:

- **Pipeline behaviors**: Mock the service interfaces (`ITextContentSafetyService` in `ContentSafetyBehaviorTests`, `IPromptInjectionScanner` in `PromptInjectionBehaviorTests`), verify short-circuit on block, verify metrics increment.
- **Tool permission**: Tested at the governor, in `Governance/ToolInvocationGovernorTests.cs`.
- **AgentFactory**: Mock `IChatClientFactory`, verify middleware pipeline is constructed correctly, verify error messages on missing providers.
- **ContextBudgetTracker** (`ContextBudgetTrackerTests`): Test allocation, the 80% warning, exhaustion detection.
- **AIToolConverter** (`AIToolConverterTests`): Verify JSON schema generation from `ITool` implementations.

```bash
dotnet test src/AgenticHarness.slnx --filter "FullyQualifiedName~Application.AI.Common"
```

Mock external AI services; test pipeline logic and conversion accuracy.
