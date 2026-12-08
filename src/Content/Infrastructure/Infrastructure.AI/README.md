# Infrastructure.AI

## What This Project Is

Infrastructure.AI is the core implementation layer of the agentic harness. It takes every abstract interface defined in Application.AI.Common and turns it into working code: the permission system that decides whether an agent can use a tool, the compaction engine that prevents conversations from exceeding context limits, the prompt composer that assembles system prompts from multiple sections, the hook system that fires lifecycle events, and the chat client factory that connects to Azure OpenAI, OpenAI, Anthropic, or AI Foundry. Think of Application.AI.Common as the contract and this project as the contractor that builds the house. Not all of it is live by default: the permission resolver runs only when governance enforcement is active, compaction and prompt composition are opt-in, and hooks run only once you register one. Each section below says which.

This project sits at the center of the Infrastructure layer dependency graph. It is referenced directly by `Presentation.Common`, `Presentation.AuditArchiver`, `Infrastructure.AI.Evaluation`, `Infrastructure.AI.Governance`, `Infrastructure.AI.MCP`, `Infrastructure.AI.MCPServer` and `Infrastructure.Observability`. The five agent hosts (AgentHub, ConsoleUI, ExecutionApi, EvalRunner, FoundryHost) reach it through `Presentation.Common`'s composition root. It depends on Application.AI.Common for interfaces, Application.Core for MediatR commands, Domain.Common for configuration models, and Infrastructure.AI.RAG for the retrieval pipeline.

## Architecture Context

```
Application.AI.Common (Interfaces)           Domain.Common (Config)
         |                                          |
         v                                          v
+-----------------------------------------------------------+
|                   Infrastructure.AI                         |
|  Implements: IChatClientFactory, IToolPermissionService,   |
|  IContextCompactionService, ISystemPromptComposer,         |
|  IHookExecutor, IToolExecutionStrategy, ISkillMetadata-    |
|  Registry, IAgentMetadataRegistry, IA2AAgentHost,          |
|  IHarnessCandidateRepository, IExecutionTraceStore, ...    |
+-----------------------------------------------------------+
         ^                        ^
         |                        |
  Presentation.Common      Infrastructure.AI.RAG
  (AgentHub, ConsoleUI,    (for DocumentSearchTool)
   ExecutionApi, EvalRunner,
   FoundryHost)
```

Registration is done through a single extension method, called from `Presentation.Common`'s `AddGlobalProjectDependencies`, which the five hosts above use:

```csharp
services.AddInfrastructureAIDependencies(appConfig);
```

## Key Concepts

### Chat Client Factory

**What it is:** A multi-provider factory that creates `IChatClient` instances for any supported LLM backend.

**Why it exists:** The harness must support multiple AI providers (Azure OpenAI, OpenAI, Azure AI Inference for Claude/Mistral, Anthropic via Azure Foundry, Anthropic direct via `api.anthropic.com`, AI Foundry Persistent Agents, Foundry Responses and Foundry direct Responses, and an Echo client for testing) without coupling the orchestration layer to any specific SDK.

**How it works:**
1. On startup, `RegisterAIClients` in DependencyInjection.Tools.cs reads `AppConfig.AI.AgentFramework` and registers the appropriate SDK client into DI. Azure OpenAI and OpenAI are both the OpenAI SDK's `OpenAIClient`; the Azure one is registered under a DI key (`AgentFrameworkHelper.AzureOpenAIClientKey`) and points at the resource's `/openai/v1/` route, so neither answers for the other. The Azure client sends the key as `Authorization: Bearer` to `{endpoint}/openai/v1/` with the deployment name as the model. **A gateway in front of the resource must serve that route and accept a bearer key**; one that only exposes the legacy `/openai/deployments/{name}/` routes or reads the `api-key` header will fail with 404 or 401.
2. When an agent needs a chat client, it calls `IChatClientFactory.GetChatClientAsync(clientType, deploymentOrModelId)`.
3. The factory resolves the correct SDK, creates or retrieves a cached `IChatClient`, and returns it.
4. For Azure AI Inference (Claude, Mistral on Azure), a `ChatCompletionsClient` is created with `api-key` header auth.
5. For `FoundryResponses`, the factory builds nothing: that client type produces an `AIAgent`, not an `IChatClient`, so `AgentFactory` builds it through `FoundryAgentProvider` (Entra credentials from `AppConfig:AI:AIFoundry`). The factory builds the other eight client types.
6. For Claude, the official `Anthropic` SDK calls either the Foundry endpoint (`{Endpoint}/anthropic`, key sent as `x-api-key`) or `api.anthropic.com` (key sent as a Bearer token). `AnthropicHarnessChatClient` wraps both: it moves every system message into the system prompt, separates cached tokens from input tokens, and leaves out temperature, top-p and top-k, which the Claude API rejects. It logs one warning for each setting it leaves out.

```csharp
// Usage in the orchestration layer:
var chatClient = await _chatClientFactory.GetChatClientAsync(
    AIAgentFrameworkClientType.AzureOpenAI,
    "gpt-4o",
    cancellationToken);
```

### Three-Phase Permission Resolver

**What it is:** The runtime engine that decides whether an agent is allowed to invoke a specific tool.

**When it runs:** Per-call tool governance (`IToolInvocationGovernor`, which consults this resolver) runs only when governance enforcement is active: always on Execution API bundle runs (a per-caller capability envelope is in scope, and the run fails closed), and on ordinary agent turns only if `AppConfig:AI:Governance:EnforceToolInvocation` is `true`. It defaults to `false` and no shipped host sets it, so on ordinary turns the governor passes calls through. Plugin and skill allowed- and denied-tool filtering, and file-tool folder limits, apply regardless.

**Why it exists:** AI agents must have guardrails. Without permissions, an agent could delete files, modify production databases, or execute arbitrary commands. The permission system provides a layered defense: explicit deny rules, safety gates for dangerous paths, rate-limiting for repeated denials, and a default-to-ask posture for unknown tools.

**How it works:**
1. **Phase 0 (Rate Limit):** Check if the tool and operation have been denied too many times (configurable threshold). If so, auto-deny without user prompting.
2. **Phase 1a (Safety Gates):** Check bypass-immune safety gates (e.g., `.git/`, `.ssh/`, `.env`) against the call's parameters; parameters that cannot be read count as tripping a gate. A gate asks a human, and no Allow can override it, but it never softens a refusal.
3. **Phase 1b (Deny Rules):** Evaluate deny rules sorted by priority. First match wins.
4. **Phase 1.5 (Authoritative Baselines):** Weigh a plugin's `AutonomyLevel` and the `AI:Permissions:Rules` entries by specificity (exact tool, then named operation, then restrictiveness). A baseline Deny beats a safety gate; a baseline Allow yields to one.
5. **Phase 2 (Ask Rules):** Evaluate ask rules. If matched, require user confirmation.
6. **Phase 3 (Allow Rules):** Evaluate allow rules. If no rule matches at any phase, default to Ask.

```csharp
var decision = await _permissionService.ResolvePermissionAsync(
    agentId: "main-agent",
    toolName: "file_system",
    call: ToolCallOperation.Of("write", new Dictionary<string, object?> { ["path"] = "/etc/hosts" }));

// decision.Behavior is Allow, Deny, or Ask
```

### Context Compaction

**What it is:** A service that reduces conversation history size when approaching the LLM's context window limit.

**Why it exists:** Long agent conversations accumulate tool results, file contents, and multi-turn reasoning. Without compaction, the agent eventually hits the context limit and cannot continue. Compaction intelligently reduces the history while preserving essential context.

**When it runs:** Compaction is opt-in: `AppConfig:AI:ContextManagement:Compaction:MiddlewareEnabled` defaults to `false`. Without it, history is trimmed to the `MaxHistoryMessages` window.

**How it works:**
1. `ShouldAutoCompact()` checks current token count against a configurable threshold ratio (`AutoCompactThresholdRatio`, default 0.85).
2. If triggered, `CompactAsync()` runs the strategy its caller passes in. The compaction middleware always passes Full. The three strategies are:
   - **Full:** Summarizes the entire conversation via LLM. Most thorough but costs an API call.
   - **Partial:** Summarizes older half, keeps recent half intact. Balances reduction with recency.
   - **Micro:** Abbreviates large tool results (file reads, grep output) without an LLM call.
3. Fires PreCompact/PostCompact hooks for extension points.
4. Invalidates the prompt cache so the next turn rebuilds with compacted history.
5. Records success/failure in the circuit breaker to prevent compaction storms.

### Hook System

**What it is:** A lifecycle interception mechanism that executes user-defined actions at specific points in the agent loop.

**Why it exists:** Agents need extensibility without modifying core code. Hooks allow webhooks and prompt templates to observe and react to lifecycle events (`HookEvent`), such as PreCompact and PostCompact.

**How it works:**
- `InMemoryHookRegistry` stores hooks keyed by event type, sorted by priority. It starts empty: the shipped code registers no hooks, so you add your own through `IHookRegistry`.
- `CompositeHookExecutor` iterates registered hooks for an event and executes them by type. Http hooks POST to a webhook (private and link-local addresses are refused). Prompt hooks fill `{ToolName}`, `{AgentId}`, `{ConversationId}`, `{TurnNumber}` and `{Event}` into the hook's `PromptTemplate` and return it as additional context; no model is called. Command and Middleware hooks are not implemented yet: they log a warning and pass through.
- PreToolUse and PostToolUse fire from `HookBehavior` only for `IToolRequest`, which no production request implements, so they do not fire on the live tool path. PreCompact and PostCompact fire from the compaction service (when compaction is enabled).
- Hooks can match specific tool names using glob patterns.

### System Prompt Composition

**What it is:** A section-based system prompt builder that assembles the agent's instructions from multiple providers.

**Why it exists:** System prompts are complex. They include agent identity, tool schemas, permission rules, skill instructions, and session state. Each section changes at different rates (tool schemas change when MCP servers connect; session state changes every turn). Section-based caching avoids regenerating the entire prompt when only one part changes.

**When it runs:** Prompt composition is opt-in: `AppConfig:AI:ContextManagement:PromptComposition:Enabled` defaults to `false`. When it is off, the agent uses its plain merged instructions.

**How it works:**
- `MemoizedPromptComposer` (scoped — its providers read the scoped `IAgentExecutionContext`, so each request composes against its own conversation state) iterates `IPromptSectionProvider` instances, each contributing a section.
- `InMemoryPromptSectionCache` (singleton) caches each section independently, so memoization survives across request scopes.
- `Sha256PromptCacheTracker` detects which section caused a prompt cache break between turns.

Five built-in section providers:
1. `AgentIdentitySectionProvider` -- agent name, role, capabilities
2. `SkillInstructionsSectionProvider` -- the merged skill instructions, the main body of the system prompt
3. `ToolSchemasSectionProvider` -- JSON schemas of available tools
4. `PermissionRulesSectionProvider` -- permission rules in natural language
5. `SessionStateSectionProvider` -- current workflow state

### Subagent Orchestration

**What it is:** Infrastructure for spawning and coordinating child agents with scoped tool access.

**Why it exists:** Complex tasks benefit from specialized sub-agents (research, planning, verification, execution). Each needs different tool permissions and capabilities.

**Key types:**
- `BuiltInSubagentProfiles` -- preset agent archetypes with tool allowlists and max turn limits
- `SubagentToolResolver` -- filters parent tools through a subagent's allow/deny lists
- `InMemoryAgentMailbox` -- async message passing between agents via `Channel<T>`

### Batched Tool Execution

**What it is:** A strategy that executes tool calls with concurrency awareness.

**Why it exists:** LLMs often request multiple tools in parallel. Read-only tools (grep, file read) can safely run concurrently, but write tools (file write, git commit) must run serially to avoid conflicts.

**How it works:**
- `ToolConcurrencyClassifier` categorizes each tool as ReadOnly or WriteSerial.
- `BatchedToolExecutionStrategy` partitions calls by classification, runs reads in parallel (bounded by semaphore), writes sequentially, then returns results in original request order.

**Not on the live path:** `BatchedToolExecutionStrategy` is registered as `IToolExecutionStrategy`, but no production code calls it. Agent turns invoke tools through `UseFunctionInvocation` with `AllowConcurrentInvocation = true`, so the tool calls the model requests in one response run concurrently, reads and writes alike.

### Plan Execution Engine (Phase 4)

**What it is:** A DAG-based plan executor that schedules, runs, and recovers multi-step plans with bounded concurrency and checkpoint/resume support.

**Why it exists:** Agents need to decompose complex tasks into structured plans with dependencies, parallelism, and failure recovery. A flat list of sequential steps is insufficient when steps can run in parallel, branch conditionally, or require human approval gates.

**How it works:**

The `PlanExecutor` is split into six partial files by responsibility:

1. **PlanExecutor.cs** -- Entry points and orchestration loop. Loads the plan from `IPlanStateStore`, validates via `IPlanValidator`, resumes from checkpoint if available, and enters the scheduling loop. Public methods: `ExecuteAsync`, `CancelAsync`, `RetryStepAsync`.
2. **PlanExecutor.Scheduling.cs** -- DAG scheduling and ready-queue management. Determines which steps have all dependencies satisfied, dispatches them via `SemaphoreSlim`-bounded concurrency, and feeds completed outputs to downstream steps.
3. **PlanExecutor.Recovery.cs** -- Failure handling with configurable policies (retry with backoff, escalate to human, skip with downstream propagation). Manages state transitions and marks downstream steps as Skipped when an upstream step fails irrecoverably.
4. **PlanExecutor.Summary.cs** -- Builds `PlanExecutionSummary` from completed step states, including per-step durations, output previews, and overall success/failure status.
5. **PlanExecutor.Graph.cs** -- Pure graph and step-state queries for the scheduler: dependency and dependent maps, readiness checks, upstream output collection, and the atomic Pending to Ready promotion.
6. **PlanExecutor.EnvelopeCeiling.cs** -- Capability-envelope confinement: the autonomy ceiling checked for every step type before its executor is resolved, and the terminal failure path every governance denial takes (a plan's retry policy cannot skip past a denial).

Step executors are registered via keyed DI on `StepType`:

| Executor | StepType | Purpose |
|----------|----------|---------|
| `LlmCallStepExecutor` | `LlmCall` | Sends a prompt to an LLM via `IChatClientFactory` |
| `ToolUseStepExecutor` | `ToolUse` | Resolves and executes an `ITool` with sandbox enforcement |
| `HumanGateStepExecutor` | `HumanGate` | Blocks until human approval via `IPlanProgressNotifier` |
| `ConditionalBranchStepExecutor` | `ConditionalBranch` | Evaluates a condition and activates one branch path |
| `SubPlanStepExecutor` | `SubPlanInvocation` | Recursively executes a child plan via `IPlanExecutor` |
| `RetrievalPlanStepExecutor` | `Retrieval` | Runs a RAG retrieval via `IRagOrchestrator` (or `IMultiSourceOrchestrator` for multi-source) and passes the assembled context as JSON to downstream steps |

**Plan generation:** `LlmPlanGeneratorService` generates a `PlanGraph` from natural-language task descriptions via LLM inference. The raw LLM output is parsed by `LlmPlanOutputMapper` into domain types, then validated before persistence.

### Plan State Persistence (Phase 4)

**What it is:** An EF Core-backed store for plan graphs, step execution states, checkpoints, and execution history, using SQLite with optimistic concurrency.

**Why it exists:** Plans must survive process restarts, and concurrent step updates must not silently overwrite each other. The store provides fault-tolerant checkpoint/resume semantics and an audit trail of all state transitions.

**How it works:**

`EfCorePlanStateStore` is split into eight partial files:

1. **EfCorePlanStateStore.cs** -- Write operations: `SavePlanAsync`, `UpdateStepStateAsync`, `CheckpointAsync`. Each write uses a short-lived `DbContext` from `IDbContextFactory<PlannerDbContext>`.
2. **EfCorePlanStateStore.Reads.cs** -- Read operations: `LoadPlanAsync`, `LoadStepStatesAsync`, `ListPlansAsync`, `GetExecutionHistoryAsync`, `ResumeAsync`. Resume resets any `Running` steps back to `Ready` for re-dispatch.
3. **EfCorePlanStateStore.Mappers.cs** -- Entity-to-domain mapping helpers that convert between EF Core entities (`PlanGraphEntity`, `PlanStepEntity`, `PlanEdgeEntity`, `StepExecutionStateEntity`, `PlanExecutionLogEntity`) and domain value objects.
4. **EfCorePlanStateStore.Runs.cs** -- Plan-run records: `RecordRunAsync`, `RecordRunEndedAsync`, `ListRunTracesAsync`.
5. **EfCorePlanStateStore.Visibility.cs** -- Read scoping: the caller sees a plan only if its tenant matches or is null (global) AND its owner matches or is null (unowned); shared with the attestation store through `PlannerScopeFilter`.
6. **EfCorePlanStateStore.Retention.cs** -- `DeleteIdleSinceAsync`, which deletes idle plans, at most 500 per call.
7. **EfCorePlanStateStore.Export.cs** -- Personal-data export (`IPersonalDataExporter`): a person's plans, everything recorded under them, and their runs.
8. **EfCorePlanStateStore.Erasure.cs** -- Personal-data erasure: `EraseSubjectAsync` and `ScrubAsync`.

`PlannerDbContext` is registered via `IDbContextFactory` for short-lived scoped contexts. `SqliteVersionInterceptor` auto-increments a `Version` column on every `SaveChanges`, enabling optimistic concurrency detection without manual version tracking.

### Sandbox Executors (Phase 4)

**What it is:** Two sandboxed execution environments (process-level and container-level) that provide isolation guarantees for tool execution, plus HMAC-signed attestation of execution results.

**Why it exists:** Untrusted tool code must run with minimal privileges. A compromised tool should not be able to read secrets, modify the host filesystem, or exfiltrate data. The sandbox enforces resource limits, filesystem restrictions, and network isolation.

**How it works:**

**ProcessSandboxExecutor** (`SandboxIsolationLevel.Process`):
- Spawns a subprocess with Windows Job Objects for CPU/memory limits via `IProcessResourceLimiter`
- Closed-by-default `AllowedPrograms` list -- only explicitly permitted executables can run
- Uses `ArgumentList` (not string concatenation) for injection-safe argument passing
- `WindowsProcessResourceLimiter` uses P/Invoke to create Job Objects with `JOBOBJECT_BASIC_LIMIT_INFORMATION`. Off Windows, `NoOpProcessResourceLimiter` is registered instead; it reports `IsSupported = false`, so the Process tier refuses to run (`PlatformNotSupportedException`). Use the Container tier on Linux and macOS.

**DockerSandboxExecutor** (`SandboxIsolationLevel.Container`):
- Creates ephemeral containers with read-only root filesystem (`ReadonlyRootfs`)
- Capability-based mount permissions (explicitly `ro` or `rw` per bind mount)
- Network isolation (no network access by default)
- PID limits to prevent fork bombs
- Uses `Docker.DotNet` client for container lifecycle management

**HmacAttestationService** (in `Attestation/`):
- HMAC-SHA256 signed attestations of tool inputs and outputs
- Versioned key rotation via `AttestationKeyOptions` (keys sourced from User Secrets / Key Vault, never appsettings). No shipped host binds `AttestationKeyOptions`, and `HmacAttestationService` throws when no `HmacKeys` are configured, so attestation does not work until you bind the keys.
- `EfCoreAttestationStore` can persist attestations linked to plan steps for an audit trail, but it is not registered in DI; register it yourself as `IAttestationStore` to use it.
- `IAttestationService` exposes `SignAsync`, `VerifyAsync`, and `VerifyBoundAsync` (verifies the signature and that it matches a given output). Failure attestations are signed by a private method inside `DockerSandboxExecutor`.

## Data Flow

```
Agent Turn Request
       |
       v
[Permission Check] --deny--> Return denial
 (only when governance enforcement is active)
       |allow/ask
       v
[Tool invocation: UseFunctionInvocation,
 calls from one model response run concurrently]
       |
       v
[Context Size Check]
 (opt-in: Compaction:MiddlewareEnabled)
       |
  (if over threshold)
       v
[Compaction Service] (Full strategy)
       |
       v
[Prompt Recomposition]
 (opt-in: PromptComposition:Enabled)
       |
       v
[Chat Client Factory] --> LLM Provider
```

## Project Structure

Abridged: the tree shows the folders this README describes. The project also has `BackgroundServices/`, `Bundles/`, `Caching/`, `Changes/`, `Compliance/`, `Compression/`, `DataAtRest/`, `Documents/`, `DriftDetection/`, `Egress/`, `Embeddings/`, `Escalation/`, `Evaluation/`, `Extensions/`, `GitOps/`, `Governance/`, `Iac/`, `Identity/`, `IncidentResponse/`, `Learnings/`, `Orchestration/`, `Plugins/`, `Resilience/`, `Routing/`, `Runs/`, `SkillTraining/`, `Telemetry/`, `Verification/` and `WorkMemory/`; more files under `Tools/` (including the `GitOps/`, `Iac/` and `Workspace/` subfolders) and `Prompts/`; and more `DependencyInjection.*.cs` partials (`A2A`, `Audit`, `Caching`, `Changes`, `ContentCapture`, `ContentSafety`, `Conversations`, `Documents`, `Egress`, `ErasureJournal`, `GovernanceState`, `Iac`, `Identity`, `IncidentResponse`, `Magentic`, `SkillTraining`).

```
Infrastructure.AI/
├── A2A/                        Agent-to-Agent protocol host
├── Agents/                     Subagent profiles, mailbox, tool resolver
├── Audit/                      StructuredLogAuditSink, the hash-chained trail writer and archiver, JsonlComplianceAuditTrail, hold-and-replay of failed appends (PendingAuditRecords, AuditRecordReplayService)
├── Clients/                    EchoChatClient (testing)
├── Compaction/
│   ├── AutoCompactStateMachine.cs     Circuit breaker for compaction storms
│   ├── ContextCompactionService.cs    Orchestrates strategy selection + hooks
│   └── Strategies/                    Full, Partial, Micro implementations
├── Config/                     DirectoryWalkConfigDiscovery (@include support)
├── ContentSafety/              AllowAllContentSafetyService (default), AzureContentSafetyService
├── Context/                    FileSystemToolResultStore
├── Factories/                  ChatClientFactory (builds 8 of the 9 client types)
├── Generators/                 StateMarkdownGenerator
├── Helpers/                    AgentFrameworkHelper (SDK client options)
├── Hooks/                      CompositeHookExecutor, InMemoryHookRegistry
├── Memory/                     CrossSessionMemoryRetentionService
├── MetaHarness/                Proposer, evaluator, regression suite, snapshot builder
├── Permissions/
│   ├── ThreePhasePermissionResolver.cs
│   ├── ConfigBasedRuleProvider.cs
│   ├── GlobPatternMatcher.cs
│   ├── InMemoryDenialTracker.cs
│   └── SafetyGateRegistry.cs
├── Prompts/
│   ├── MemoizedPromptComposer.cs
│   ├── InMemoryPromptSectionCache.cs
│   ├── Sha256PromptCacheTracker.cs
│   └── Sections/               5 section providers
├── Security/                   PatternSecretRedactor
├── Skills/                     SkillDiscovery, SkillMetadataParser, SkillMetadataRegistry, SkillFileReader
├── StateManagement/
│   ├── CompositeStateManager.cs
│   ├── MarkdownCheckpointDecorator.cs
│   └── Checkpoints/            JsonCheckpointStateManager
├── Attestation/                HmacAttestationService, EfCoreAttestationStore, key options
├── Conversations/
│   ├── EfCoreConversationStore.cs      Default transcript store — one row per message
│   ├── FileSystemConversationStore.cs  JSON-per-conversation; single-process dev only
│   └── ConversationJson.cs             Serializer settings both stores persist with
│                                        (ownership rules both stores answer to live in
│                                         Application.AI.Common/Services/ConversationOwnership.cs,
│                                         public so a consumer's own store can honour them too)
├── Persistence/
│   ├── PlannerDbContext.cs             EF Core context for plan entities
│   ├── ConversationDbContext.cs        EF Core context for conversations + messages
│   ├── SqliteVersionInterceptor.cs     Auto-increment version for optimistic concurrency
│   ├── Configurations/                 EF entity type configurations (5 files, planner only —
│   │                                    PlannerDbContext scans the assembly for these, so a
│   │                                    class here lands in the planner's model too)
│   └── Entities/                       PlanGraphEntity, PlanStepEntity, PlanEdgeEntity,
│                                        StepExecutionStateEntity, PlanExecutionLogEntity,
│                                        ConversationEntity, ConversationMessageEntity
├── Planner/
│   ├── PlanExecutor.cs                 Entry points, orchestration loop
│   ├── PlanExecutor.Scheduling.cs      DAG scheduling, ready-queue, bounded concurrency
│   ├── PlanExecutor.Recovery.cs        Failure handling (retry/escalate/skip)
│   ├── PlanExecutor.Summary.cs         Execution summary builder
│   ├── PlanExecutor.Graph.cs           Graph and step-state queries
│   ├── PlanExecutor.EnvelopeCeiling.cs Capability-envelope ceiling, terminal denials
│   ├── PlanValidator.cs                DAG cycle/reachability/edge validation
│   ├── LlmPlanGeneratorService.cs      LLM-based plan generation
│   ├── LlmPlanOutput.cs               Raw LLM output model
│   ├── LlmPlanOutputMapper.cs         Maps raw output → domain PlanGraph
│   ├── JsonElementExtensions.cs        JsonElement helpers for plan parsing
│   ├── PlannerOptions.cs               Plan-generator options: model and client type copied from
│   │                                    AgentFramework, the rest left at defaults (planner
│   │                                    settings live under AppConfig:AI:Planner)
│   ├── EfCorePlanStateStore.cs         Writes (SavePlan, UpdateStepState, Checkpoint)
│   ├── EfCorePlanStateStore.Reads.cs   Reads (LoadPlan, LoadStepStates, ListPlans, Resume)
│   ├── EfCorePlanStateStore.Mappers.cs Entity-to-domain mapping helpers
│   ├── EfCorePlanStateStore.Runs.cs    Plan-run records and traces
│   ├── EfCorePlanStateStore.Visibility.cs  Caller read scoping
│   ├── EfCorePlanStateStore.Retention.cs   Idle-plan deletion
│   ├── EfCorePlanStateStore.Export.cs  Personal-data export
│   ├── EfCorePlanStateStore.Erasure.cs Personal-data erasure
│   └── StepExecutors/
│       ├── LlmCallStepExecutor.cs      LLM prompt execution
│       ├── ToolUseStepExecutor.cs       Tool resolution + sandbox enforcement
│       ├── HumanGateStepExecutor.cs     Human approval gate
│       ├── ConditionalBranchStepExecutor.cs  Conditional branching
│       ├── SubPlanStepExecutor.cs       Recursive child plan execution
│       └── RetrievalPlanStepExecutor.cs RAG retrieval step
├── Sandbox/
│   ├── ProcessSandboxExecutor.cs       Process-level isolation with Job Objects
│   ├── DockerSandboxExecutor.cs        Container-level isolation
│   ├── WindowsProcessResourceLimiter.cs  Windows Job Object P/Invoke
│   ├── WindowsJobObjectManager.cs       Job Object handle management
│   └── NoOpProcessResourceLimiter.cs    Off-Windows stand-in (unsupported; Process tier refuses)
├── Tools/
│   ├── BatchedToolExecutionStrategy.cs
│   ├── FileSystemService.cs / FileSystemTool.cs
│   ├── DocumentSearchTool.cs / DocumentIngestTool.cs
│   ├── EchoLookupTool.cs / EchoCalculateTool.cs
│   ├── RestrictedSearchTool.cs
│   ├── ToolConcurrencyClassifier.cs
│   └── ToolErrorClassifier.cs
├── Traces/                     FileSystemExecutionTraceStore
├── DependencyInjection.cs      Main entry point
├── DependencyInjection.Tools.cs      Tool and AI client registration
├── DependencyInjection.Governance.cs Escalation, resilience, governance
├── DependencyInjection.Planner.cs    Planner DB, services, sandbox
└── DependencyInjection.Quality.cs    Drift detection, learnings
```

## Key Types Reference

| Type | Purpose | Implements | Lifetime |
|------|---------|-----------|----------|
| `ChatClientFactory` | Multi-provider LLM client creation | `IChatClientFactory` | Singleton |
| `ThreePhasePermissionResolver` | Tool permission evaluation | `IToolPermissionService` | Singleton |
| `ContextCompactionService` | Context reduction orchestration | `IContextCompactionService` | Singleton |
| `MemoizedPromptComposer` | Section-based prompt assembly | `ISystemPromptComposer` | Scoped |
| `CompositeHookExecutor` | Lifecycle hook execution | `IHookExecutor` | Transient |
| `BatchedToolExecutionStrategy` | Concurrent/serial tool dispatch (registered, no production caller) | `IToolExecutionStrategy` | Transient |
| `FileSystemService` | Sandboxed file I/O | `IFileSystemService` | Singleton |
| `FileSystemTool` | File ops as agent tool | `ITool` (keyed: "file_system") | Singleton |
| `DocumentSearchTool` | RAG search as agent tool | `ITool` (keyed: "document_search") | Singleton |
| `SkillMetadataRegistry` | Skill catalog from filesystem | `ISkillMetadataRegistry` | Singleton |
| `AgentMetadataRegistry` | Agent manifest catalog | `IAgentMetadataRegistry` | Singleton |
| `SubagentToolResolver` | Tool scoping for child agents | `ISubagentToolResolver` | Singleton |
| `InMemoryAgentMailbox` | Inter-agent messaging | `IAgentMailbox` | Singleton |
| `AutoCompactStateMachine` | Compaction circuit breaker | `IAutoCompactStateMachine` | Singleton |
| `PatternSecretRedactor` | Regex-based secret masking | `ISecretRedactor` | Singleton |
| `PlanExecutor` | DAG-based plan scheduling and execution | `IPlanExecutor` | Scoped |
| `PlanValidator` | Plan graph structural/semantic validation | `IPlanValidator` | Scoped |
| `LlmPlanGeneratorService` | LLM-based plan generation from natural language | `IPlanGenerator` | Scoped |
| `EfCorePlanStateStore` | SQLite-backed plan persistence with optimistic concurrency | `IPlanStateStore` | Scoped |
| `LlmCallStepExecutor` | LLM prompt step execution | `IPlanStepExecutor` (keyed: `LlmCall`) | Scoped |
| `ToolUseStepExecutor` | Tool invocation with sandbox | `IPlanStepExecutor` (keyed: `ToolUse`) | Scoped |
| `HumanGateStepExecutor` | Human approval gate | `IPlanStepExecutor` (keyed: `HumanGate`) | Scoped |
| `ConditionalBranchStepExecutor` | Conditional path selection | `IPlanStepExecutor` (keyed: `ConditionalBranch`) | Scoped |
| `SubPlanStepExecutor` | Recursive child plan execution | `IPlanStepExecutor` (keyed: `SubPlanInvocation`) | Scoped |
| `RetrievalPlanStepExecutor` | RAG retrieval step | `IPlanStepExecutor` (keyed: `Retrieval`) | Scoped |
| `ProcessSandboxExecutor` | Process-level isolation with Job Objects | `ISandboxExecutor` (keyed: `Process`) | Scoped |
| `DockerSandboxExecutor` | Container-level isolation | `ISandboxExecutor` (keyed: `Container`) | Scoped |
| `HmacAttestationService` | HMAC-SHA256 signed execution attestations (throws until `AttestationKeyOptions` keys are bound) | `IAttestationService` | Scoped |
| `EfCoreAttestationStore` | Attestation persistence for audit trail | `IAttestationStore` | Not registered |
| `WindowsProcessResourceLimiter` | Windows Job Object resource limits | `IProcessResourceLimiter` | Singleton |

## Configuration

The project reads configuration from `AppConfig` bound via the Options pattern. Key sections:

```jsonc
{
  "AppConfig": {
    "AI": {
      "AgentFramework": {
        "ClientType": "AzureOpenAI",       // AzureOpenAI | OpenAI | AzureAIInference | Anthropic | AnthropicDirect
                                            // | PersistentAgents | FoundryResponses | FoundryDirectResponses | Echo
        "Endpoint": "https://...",          // Required for AzureOpenAI, AzureAIInference, Anthropic
        "ApiKey": "...",                    // Required for AzureOpenAI, OpenAI, AzureAIInference, Anthropic,
                                            // AnthropicDirect. The three Foundry types (PersistentAgents,
                                            // FoundryResponses, FoundryDirectResponses) use Entra credentials
                                            // from AppConfig:AI:AIFoundry instead.
        "DefaultDeployment": "gpt-4o"      // Model/deployment name
      },
      "Permissions": {
        "DenialRateLimitThreshold": 3      // Auto-deny after N denials
      },
      "ContextManagement": {
        "Compaction": {
          "MiddlewareEnabled": false,       // Opt-in; default false
          "AutoCompactThresholdRatio": 0.85 // Trigger at 85% of max context (the default)
        }
      }
    },
    "Infrastructure": {
      "FileSystem": {
        // Sandboxed directories for file tools, resolved against AppContext.BaseDirectory.
        // Keep this NARROW. "../../../.." resolves to the project directory, which contains
        // bin/<config>/<tfm>/.agent-state — the governance-state database — and
        // FileSystemSandboxStartupValidator refuses to boot on that overlap. The same goes for a
        // path that contains, or sits inside, a skill or agent discovery root (AI:Skills, AI:Agents):
        // FileSystemDiscoveryOverlapStartupValidator refuses it, because a file the model writes there
        // as AGENT.md or SKILL.md would be registered as a live agent or skill.
        "AllowedBasePaths": ["workspace"]
      }
    }
  }
}
```

### File-system sandbox: supported platforms

**With durable governance state in use, the file-system tool runs on Windows and Linux only.** On
macOS and the BSDs such a host refuses to start. A host with nothing to protect — the shipped
default — runs the tool on every platform.

The sandbox's last line of defence is a hard-link check. A hard link is a second directory entry for
the same file — not a shortcut, not a symlink, and carrying nothing for a path check to resolve — so
a hard link planted in `workspace` that points at the governance-state database reads to every
path-based rule as an ordinary workspace file. The only way to catch it is to ask the operating
system how many directory entries name the file, which `HardLinkInspector` does via
`GetFileInformationByHandle` on Windows and `statx` on Linux. There is no portable API for this, and
the check **fails closed**: a platform it cannot answer for denies the operation.

macOS and the BSDs expose the count only through `struct stat`, whose field order and widths differ
by operating system *and* by processor architecture. A guessed layout reads the wrong bytes and
fails *open* — silently reporting "one link" for a file that has two — which is worse than no
support at all, so none is shipped rather than an unverified guess.

`FileSystemSandboxStartupValidator` turns this into a boot failure naming the platform, rather than
letting every file operation fail separately with an error that cannot explain itself. Three ways
forward:

1. **Run on Windows or Linux.** The supported configuration.
2. **Add a branch to `HardLinkInspector`** for your platform, verifying the `struct stat` layout
   against the actual target OS and architecture rather than assuming it.
3. **Run without durable governance state**, so there is nothing to protect and no reason to arm
   the check. This has *two* conditions — see below.

#### When the check is armed

`DependencyInjection.ResolveGovernanceStateProtectedPaths` hands the governance-state directory to
`FileSystemService` only when protecting it is meaningful:

| `EscalationsEnabled` / `ChangeProposalsEnabled` | Governance-state directory on disk | Protected path registered | macOS / BSD |
| --- | --- | --- | --- |
| either `true` | irrelevant | yes | host refuses to start |
| both `false` | present (left by an earlier run) | yes | host refuses to start |
| both `false` | absent (**shipped default**) | no | file-system tool works |

The middle row is the one that catches people out. A database left behind by a run that *did* have
durability enabled still holds approval verdicts, and those do not stop being sensitive because
someone later set a flag to `false` — so an existing directory arms the protection on its own
account. Option 3 above therefore means: set **both** toggles to `false` **and** make sure no
governance-state directory remains at the configured `DatabasePath`. Archive or relocate that
directory rather than deleting it, unless you are certain the records are no longer needed.

The decision is made once, at composition, with a single `Directory.Exists` probe — never per file
operation. That is sound because the directory can only be created by a host whose toggles were
already on at composition: every route to `GovernanceStatePaths.EnsureDirectory` runs inside the
`GovernanceStateDbContext` options callback, reachable only through `EfCoreEscalationStateStore`,
`EfCoreChangeProposalStore`, or `GovernanceStatePruner`, and all three sit behind a toggle read that
is frozen at startup. Editing the toggles on a running host changes nothing until it restarts, which
is the restart-required contract documented on `GovernanceDurableStateConfig`.

## Common Tasks

### How to Add a New Tool

1. Create a class implementing `ITool` in `Tools/`:
```csharp
public sealed class MyCustomTool : ITool
{
    public const string ToolName = "my_custom_tool";
    public string Name => ToolName;
    public string Description => "Does something useful for the agent.";
    // Implement ExecuteAsync...
}
```

2. Register with keyed DI in `DependencyInjection.Tools.cs`:
```csharp
services.AddKeyedSingleton<ITool>(MyCustomTool.ToolName, (sp, _) =>
    new MyCustomTool(sp.GetRequiredService<IMyDependency>()));
```

3. Add the tool name to the skill's SKILL.md frontmatter: either the `allowed-tools` list, or a `tools:` block entry (`- name: my_custom_tool`).

### How to Add a New Prompt Section

1. Create a class implementing `IPromptSectionProvider` in `Prompts/Sections/`.
2. Register as transient in DI: `services.AddTransient<IPromptSectionProvider, MySectionProvider>()`.
3. The composer will automatically include it in the next prompt assembly, provided prompt composition is enabled (`PromptComposition:Enabled`, default `false`).

### How to Debug Permission Denials

Check structured logs for entries with `Permission resolved for agent {AgentId}, tool {ToolName}: {Decision} - {Reason}`. The `ThreePhasePermissionResolver` logs these at Debug level. OpenTelemetry spans also carry `agent.permission.tool`, `agent.permission.decision`, and `agent.permission.source` tags. The resolver runs only when governance enforcement is active (see Three-Phase Permission Resolver above); no entries means either enforcement is off or Debug logging is not enabled.

## Dependencies

**Project References:**
- `Application.AI.Common` -- All interfaces this project implements
- `Application.Core` -- MediatR for DocumentIngestTool command dispatch
- `Domain.Common` -- AppConfig, AIConfig, permission models
- `Infrastructure.AI.RAG` -- IRagOrchestrator for DocumentSearchTool

**NuGet Packages:**
- `Anthropic` -- Official Anthropic SDK (Messages API client)
- `Azure.AI.Agents.Persistent` -- AI Foundry persistent agent CRUD
- `Azure.AI.Inference` -- Azure AI Inference (ChatCompletionsClient)
- `Azure.AI.ContentSafety` -- Azure AI Content Safety client
- `Azure.AI.Projects` -- Foundry project client (`AIProjectClient`)
- `Azure.Identity` -- Entra credentials (`AzureCredentialFactory`)
- `Microsoft.Agents.AI.Foundry` -- Foundry Responses agents (`FoundryAgentProvider`)
- `Microsoft.Agents.AI.OpenAI` -- Microsoft Agent Framework adapters
- The `OpenAI` SDK (also used for Azure OpenAI, via the resource's `/openai/v1/` route) comes in transitively; it is not referenced directly
- `Microsoft.Extensions.AI.AzureAIInference` -- IChatClient bridge for Inference
- `Microsoft.Extensions.Caching.Memory` -- Client caching in ChatClientFactory
- `Microsoft.Extensions.Http` -- IHttpClientFactory for hooks
- `Microsoft.Extensions.Logging.Abstractions` -- Logging
- `Microsoft.Extensions.Options` -- IOptionsMonitor pattern
- `Microsoft.EntityFrameworkCore.Sqlite` -- SQLite provider for PlannerDbContext
- `Microsoft.EntityFrameworkCore.Design` -- EF Core design-time tooling (private asset)
- `SQLitePCLRaw.lib.e_sqlite3` -- Security pin for the native SQLite library (CVE-2025-6965)
- `Microsoft.Security.AntiSSRF` -- SSRF checks for egress
- `Polly.Core` -- Provider resilience pipelines (retry, breaker)
- `Scriban` -- Prompt template rendering (`ScribanPromptRenderer`)
- `YamlDotNet` -- SKILL.md frontmatter parsing
- `Docker.DotNet` -- Docker Engine API client for container sandbox

## Testing

- **Test project:** `Infrastructure.AI.Tests` (xUnit)
- **Run:** `dotnet test --filter "FullyQualifiedName~Infrastructure.AI.Tests"`
- **Mock guidance:** Mock `IChatClient` for LLM calls, use real implementations for `GlobPatternMatcher`, `ToolConcurrencyClassifier`, and in-memory stores. Use `EchoChatClient` for integration tests that need a chat client without real API calls.
