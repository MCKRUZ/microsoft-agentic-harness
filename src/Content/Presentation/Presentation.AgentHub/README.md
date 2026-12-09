# Presentation.AgentHub

The ASP.NET Core WebAPI that serves as the backend for the Agentic Harness web experience. It is a composition root -- it wires together all application and infrastructure layers, then exposes agent capabilities through SignalR hubs (real-time streaming), AG-UI protocol SSE endpoints (standards-compliant streaming), and REST controllers (data queries). When you run the harness with a browser UI, this is what the frontend talks to.

When you launch it, you see: a Kestrel server on `http://localhost:52000` / `https://localhost:52001` (loopback only by default) and, in Debug builds, automatic SPA dev server launch (Vite on :5173/:5174). Connected clients receive streamed agent responses token-by-token over SignalR, plus live OpenTelemetry span data for trace visualization.

## Architecture Context

```
┌─────────────────────────────────────────────────────────────────────────┐
│  Presentation.AgentHub  (Composition Root)                              │
│                                                                         │
│  Program.cs → builder.Services.GetServices() + AddAgentHubServices()    │
│                                                                         │
│  ┌──────────────────┐  ┌──────────────────┐  ┌──────────────────────┐  │
│  │  SignalR Hub      │  │  AG-UI SSE       │  │  REST Controllers    │  │
│  │  /hubs/agent      │  │  POST /ag-ui/run │  │  /api/agents         │  │
│  │                   │  │                   │  │  /api/conversations  │  │
│  │  TokenReceived    │  │  TEXT_MESSAGE_*   │  │  /api/mcp/*          │  │
│  │  TurnComplete     │  │  RUN_ERROR        │  │  /api/documents/*    │  │
│  │  SpanReceived     │  │  RUN_FINISHED     │  │  /api/metrics/*      │  │
│  └────────┬─────────┘  └────────┬─────────┘  │  /api/sessions/*     │  │
│           │                      │             └──────────┬───────────┘  │
│           └──────────────────────┴────────────────────────┘              │
│                                    │                                     │
│                         MediatR (CQRS dispatch)                          │
│                                    │                                     │
│                    ┌───────────────┴───────────────┐                     │
│                    │  ExecuteAgentTurnCommand       │                     │
│                    │  RunConversationCommand        │                     │
│                    │  IngestDocumentCommand         │                     │
│                    │  SearchDocumentsQuery          │                     │
│                    └───────────────────────────────┘                     │
└─────────────────────────────────────────────────────────────────────────┘
        │
        ▼
Presentation.Common → Infrastructure.* → Application.* → Domain.*
```

## Key Concepts

### SignalR Hub (Real-Time Agent Interaction)

`AgentTelemetryHub` at `/hubs/agent` is the primary real-time channel. Clients connect via WebSocket (with fallback to Long Polling), authenticate via Azure AD JWT (passed as `access_token` query param for WebSocket upgrades), and invoke hub methods for conversation lifecycle.

**Client-to-Server Methods:**

| Method | Purpose |
|--------|---------|
| `StartConversation(agentName, conversationId)` | Create/resume a conversation, returns history |
| `SendMessage(conversationId, messageId, content)` | Send user message, triggers agent turn |
| `RetryFromMessage(conversationId, assistantMessageId)` | Regenerate from a specific point |
| `EditAndResubmit(conversationId, userMessageId, newUserMessageId, newContent)` | Edit and re-run |
| `SetConversationSettings(conversationId, settings)` | Adjust temperature/model/system prompt; applied under the turn lease, and the cached agent is invalidated so the next turn is built with the new settings |
| `InvokeToolViaAgent(conversationId, toolName, argsJson)` | Direct tool invocation through agent |
| `JoinConversationGroup` / `LeaveConversationGroup` | Subscribe to conversation-scoped spans |
| `JoinGlobalTraces` / `LeaveGlobalTraces` | Subscribe to all OTel spans (joining needs the `AgentHub.Traces.ReadAll` role) |
| `JoinEvalDashboard` / `LeaveEvalDashboard` | Subscribe to `EvalRunCompleted` broadcasts (joining needs the `AgentHub.EvalDashboard.Read` role) |
| `SubscribeToConversationSnapshots(conversationId)` / `UnsubscribeFromConversationSnapshots(conversationId)` | Observe a conversation's `ContextSnapshot` broadcasts without owning it (subscribing needs the `AgentHub.Foresight.Observe` role) |

**Server-to-Client Events:**

| Event | Payload | When |
|-------|---------|------|
| `TokenReceived` | `{ conversationId, token, isComplete }` | Each streamed token chunk |
| `TurnComplete` | `{ conversationId, turnNumber, fullResponse, assistantMessageId, budgetExhausted, removedMessageId }` | Agent turn done. When `budgetExhausted` is true the turn was declined for a spent conversation budget: the store holds neither the caller's message (`removedMessageId`, to drop) nor `fullResponse`, so show the notice outside the transcript |
| `SpanReceived` | Serialized span data | OTel span routed to client |
| `EvalRunCompleted` | Eval run summary | An eval run finished; sent to the eval-dashboard group |
| `ContextSnapshot` | Context-window breakdown for the turn | After each completed turn; sent to the conversation's group |
| `Error` | `{ conversationId, message, code, removedMessageId, errorRow }` | Turn failure (sanitized, no internals). `removedMessageId` names the caller's message the store never kept because the turn was not admitted (screening, validation, a failure before the model); the client shows that message as soon as it is sent and must drop it. `null` when the message is stored. `errorRow` (`{ id, content }`) is the assistant error row a turn that failed after admission added to the conversation; the client adds it under that id. `null` when none was stored |
| `HistoryTruncated` | `{ conversationId, keepCount, fromMessageId }` | A retry or edit dropped the tail of the conversation when the turn was admitted, before its tokens stream. Drop the message `fromMessageId` and everything after it; cut at the id, not at `keepCount`, since a client list need not match the conversation position for position. An id the client does not show is older than everything it shows, so everything shown goes. `fromMessageId` is `null` when the conversation did not hold the named message and nothing was removed |

**Concurrency safety:** `IConversationTurnLease` serializes turns on one conversation, so concurrent `SendMessage` calls cannot interleave token streams or corrupt the transcript. A second turn *waits* for the one in flight rather than being rejected. Which implementation is live follows the transcript provider (see below): the `Sqlite` provider gets `SqliteConversationTurnLease`, which holds the lease as two columns on the conversation row and therefore serializes turns **across hosts**; the `FileSystem` provider gets `InProcessConversationTurnLease`, which reaches only this process — matching a store that is itself single-process. This replaces `ConversationLockRegistry`, which was in-process only and so said nothing to the Execution API.

Reassigning a conversation to a different agent takes the same lease: the no-op check runs inside it, and a real change evicts the cached agent so its unlocked-skill state resets. A failed or cancelled turn's spend is still charged to the conversation budget and recorded in the session rollup (as an `assistant_failed` message row), and a delegated sub-agent's spend counts against the delegating turn.

A durable lease expires (`AppConfig:AI:Conversations:TurnLease:ExpirySeconds`, default 60) so a host that dies mid-turn does not block its conversation forever, and the holder renews it every third of that while the turn runs. If a lease is nonetheless taken — a stalled host, a suspended container — the losing turn is **cancelled** rather than allowed to finish writing, and the client is told the conversation was continued elsewhere.

**Budget retention:** the durable token budget writes one row per conversation and, until issue #253, never removed one — so a deleted conversation left its running total behind for good. A background sweep now reclaims those (`AppConfig:AI:Conversations:BudgetRetention`, on by default, every 6 hours).

**Conversation retention:** a conversation with no new message for a year (`AppConfig:AI:Conversations:Retention:IdlePeriod`, default 365 days, on by default) is deleted with everything that belongs to it — messages, spilled tool results, prompt-usage rows, its token budget and its call-once ledger rows — so transcripts are not kept forever (GDPR storage limitation, issue #901). A conversation with a turn running is never touched, and the person's documents, plans and schedules stay. Shorten the period to match your privacy notice, or set `Enabled` to `false` if your deployment has its own retention process.

The budget sweep removes a row only when the conversation no longer exists, so **a conversation that merely sits idle keeps its ceiling until it expires** — deleting it would silently reset the ceiling the budget exists to enforce. The `GracePeriod` (30 days) is not about idle users at all: it protects budget keys that never had a conversation row, which is the case for plan runs and for self-contained runs made without a conversation owner. If a caller reuses a stable id on that path after a gap longer than the grace period, its ceiling starts again — raise the period if that describes your deployment.

**Transcript persistence:** this host does not own the conversation store. `IConversationStore` lives in `Application.AI.Common/Interfaces/AI/`, its DTOs in `Application.AI.Common/Models/Conversations/`, and both implementations in `Infrastructure.AI/Conversations/`, registered by `AddInfrastructureAIDependencies`. It moved out of this project because the Execution API needs the same transcripts and peer Presentation projects cannot reference each other.

**Ownership is enforced by the store, not by this host.** Every `IConversationStore` operation that
names a single conversation takes the caller's id and refuses a record owned by anyone else, throwing
`ConversationAccessDeniedException` (a `UnauthorizedAccessException`, so the hub's existing handling is
unchanged; `GlobalExceptionMiddleware` maps it to `403`). Nothing here compares `record.UserId` any
more — that comparison used to be hand-written in six places across four files with three different
failure shapes, and the Execution API was about to become a seventh entry point without one. A blank
caller id is rejected outright rather than treated as unscoped.

A consequence worth knowing when writing tests: a **mocked** store enforces nothing, so a test that
proves an intruder is refused has to stub the refusal explicitly. See the intruder tests in
`AgUiRunHandlerTests` and `ConversationOrchestratorTests` for the shape.

Two providers, selected by `AppConfig:AI:Conversations:Provider`:

| Provider | Implementation | Fit |
|----------|----------------|-----|
| `Sqlite` (default) | `EfCoreConversationStore` over `ConversationDbContext` | Any number of hosts on one machine. One row per message, so appending is an `INSERT`; SQLite's file locking serializes writers across processes and WAL mode keeps readers unblocked. Database at `AppConfig:AI:Conversations:DatabasePath`. |
| `FileSystem` | `FileSystemConversationStore` | Single-process development only. Writes are serialized per conversation by an in-process keyed lock (different conversations run concurrently), which does not reach other hosts: every write stages through the same `.tmp` file, so two hosts sharing a directory can interleave on one conversation and move a torn record into place. Directory at `AppConfig:AI:Conversations:ConversationsPath`. |

Neither guarantee crosses a machine boundary. A horizontally scaled deployment needs a server-backed implementation behind the same interface.

**Upgrading from a file-backed deployment.** The default changed to `Sqlite`, and there is no migration between the two — a host that already has JSON transcripts and takes this change will start from an empty conversation list, with the old files untouched on disk. Set `AppConfig:AI:Conversations:Provider` to `FileSystem` to keep reading them. No migrator ships because the two schemas are not equivalent (the file store has no message ordinals) and a lossy automatic conversion of an audit record is worse than an explicit choice.

**Sharing transcripts between hosts.** `DatabasePath` is relative to each host's own output directory by default, so the AgentHub and the Execution API get *separate* databases unless both are pointed at the same absolute path. Two hosts that mean to continue each other's conversations must configure that explicitly.

### AG-UI Protocol (SSE Streaming)

`POST /ag-ui/run` implements the AG-UI standard for agent streaming via Server-Sent Events. The `AgUiRunHandler` orchestrates the run lifecycle: receives the run request, dispatches to the agent pipeline, and writes `RUN_STARTED` first, then `TEXT_MESSAGE_START`, `TEXT_MESSAGE_CONTENT`, `TEXT_MESSAGE_END`, `RUN_ERROR`, and `RUN_FINISHED` events to the SSE stream. `POST /ag-ui/tool-result` resumes a run waiting on a client-side tool call with the browser's result.

`RUN_ERROR` carries `code: "message_removed"` (`AgUiErrorCodes.MessageRemoved`) when the run was rejected before the model saw the caller's message and the store dropped that message: the client removes the message it sent with the run. Any other `RUN_ERROR` has no `code` key, and the message stays.

The same stream also carries tool-call, plan, escalation, drift and learning events, plus six Magentic progress events (`MAGENTIC_WORKFLOW_STARTED`, `MAGENTIC_PLAN`, `MAGENTIC_ROUND`, `MAGENTIC_PLAN_REVIEW_REQUESTED`, `MAGENTIC_WORKFLOW_COMPLETED`, `MAGENTIC_WORKFLOW_FAILED`). The Magentic events are emitted by `Magentic/AgUiMagenticProgressNotifier`, which writes to the active run's `IAgUiEventWriterAccessor` and skips silently when no AG-UI run is active.

### Authentication

Three modes, controlled by `Auth:Disabled` and `Auth:AllowOutsideDevelopment` in configuration:

**Azure AD JWT (default):** via `Microsoft.Identity.Web`. Token validation with zero clock skew, issuer/audience/signing key enforcement. SignalR WebSocket upgrades extract the token from the `access_token` query parameter.

**Development bypass:** when `Auth:Disabled=true` and the environment is Development, `DevAuthHandler` authenticates every request as a synthetic dev user with the admin and operator roles.

**Self-hosted:** when `Auth:Disabled=true` and `Auth:AllowOutsideDevelopment=true` outside Development, `SelfHostedAuthHandler` authenticates every request as a synthetic caller with no elevated roles.

With `Auth:Disabled=true` outside Development and no allow flag, the host refuses to start.

### SPA Proxy (Vite Dev Servers)

Build configurations control which frontend SPAs are launched:

| Configuration | Launched SPAs | Ports |
|---------------|---------------|-------|
| `Debug` (default) | WebUI + Dashboard | :5173 + :5174 |
| `Debug-AgentHub-WebUI` | WebUI only | :5173 |
| `Debug-AgentHub-Dashboard` | Dashboard only | :5174 |
| `Debug-AgentHub-All` | Both explicitly | :5173 + :5174 |
| `Release` | None: a headless API + SignalR host; build and host the SPAs separately | -- |

### OpenTelemetry Span Bridge

`SignalRSpanExporter` is both an `IHostedService` (drain loop) and a `BaseExporter<Activity>`. It receives OTel spans from the pipeline and forwards them to SignalR clients subscribed to conversation-scoped or global trace groups. This enables real-time in-browser trace visualization.

## Project Structure

```
Presentation.AgentHub/
├── AgUi/
│   ├── AgUiEndpoints.cs              POST /ag-ui/run + POST /ag-ui/tool-result registration
│   ├── AgUiRunHandler.cs             SSE run orchestration
│   ├── AgUiEventWriter.cs            SSE event serialization
│   ├── AgUiEvents.cs                 AgUiEvent base record
│   ├── AgUiEventType.cs              Event type constants
│   ├── AgUiRunEvents.cs              Per-family event records (also AgUiToolCallEvents,
│   │                                 AgUiPlanEvents, AgUiEscalationEvents, AgUiDriftEvents,
│   │                                 AgUiLearningEvents)
│   ├── AgUiMagenticEvents.cs         Magentic progress event records
│   └── AgUiModels.cs                 Request/response models
├── Magentic/
│   └── AgUiMagenticProgressNotifier.cs   Streams Magentic progress as AG-UI events
├── Auth/
│   ├── AuthBypassPolicy.cs           Single source of truth for whether sign-in is bypassed
│   ├── DevAuthHandler.cs             Development auth bypass
│   └── SelfHostedAuthHandler.cs      Self-hosted mode: synthetic caller, no elevated roles
├── Config/
│   ├── AgentHubConfig.cs             Hub-specific settings
│   ├── AgentHubConfigValidator.cs    Startup validation for AgentHubConfig
│   ├── AgentHubCorsConfig.cs         CORS origin list
│   └── PrometheusConfig.cs           Prometheus query proxy settings
├── Controllers/
│   ├── AgentsController.cs           Agent listing + conversation CRUD
│   ├── ClientLogsController.cs       Frontend log ingestion
│   ├── ComplianceReportsController.cs Compliance reports over audit trails + conversations
│   ├── ConfigController.cs           Auth mode + deployment queries
│   ├── DocumentsController.cs        RAG document ingest + search
│   ├── EvalController.cs             Eval dashboard: ingest, history, compare, replay
│   ├── LearningsController.cs        Read-only recall of captured learnings
│   ├── McpController.cs              MCP tools/resources/prompts
│   ├── MemoryController.cs           Caller's cross-session memory: remember/recall/forget
│   ├── MetricsController.cs          Prometheus query proxy + catalog
│   ├── SessionsController.cs         Observability session viewer
│   └── TestConversationsController.cs Development test endpoints
├── DTOs/                             Request/response shapes
├── Extensions/                       Context-snapshot mapping
├── HealthChecks/                     /health/ai and /health/subsystems checks
├── Hubs/
│   ├── AgentTelemetryHub.cs          SignalR hub (conversation + telemetry)
│   ├── HubRateLimitFilter.cs         Per-user token bucket on LLM-dispatching methods
│   └── KnowledgeScopeHubFilter.cs    Knowledge scope (user + tenant) around every hub call
├── Interfaces/                       Orchestrator, connection tracker, Prometheus, SLO contracts
├── Notifications/                    AG-UI drift/escalation/learning notifiers; SignalR eval + snapshot notifiers
├── Planner/
│   └── AgUiPlanProgressNotifier.cs   Streams plan progress as AG-UI events
├── Services/
│   ├── ConversationOrchestrator.cs   Conversation lifecycle + turn orchestration (partials)
│   ├── PrometheusQueryService.cs     PromQL HTTP proxy
│   ├── DemoMetricsService.cs         Synthetic metrics for development
│   └── SessionIdleCleanupService.cs  Auto-complete idle sessions
├── Telemetry/
│   ├── SignalRSpanExporter.cs        OTel → SignalR span bridge
│   └── SpanData.cs                   Span payload sent to clients
├── DependencyInjection.cs            AddAgentHubServices()
├── Program.cs                        Composition root entry point
├── appsettings.json                  Default configuration
└── appsettings.Development.json      Development overrides
```

## Configuration

```json
{
  "Auth": { "Disabled": false },
  "AzureAd": {
    "TenantId": "-- user-secrets --",
    "ClientId": "-- user-secrets --",
    "Audience": "api://{apiClientId}"
  },
  "AppConfig": {
    "AI": {
      "AgentFramework": { "DefaultDeployment": "gpt-4o", "ClientType": "AzureOpenAI" },
      "Conversations": { "Provider": "Sqlite", "DatabasePath": "data/conversations.db" },
      "Governance": { "Enabled": true, "PolicyPaths": ["Policies/default-policy.yaml"] }
    },
    "AgentHub": {
      "DefaultAgentName": "",
      "MaxHistoryMessages": 20,
      "Cors": { "AllowedOrigins": ["http://localhost:5173", "http://localhost:5174"] }
    },
    "Prometheus": { "BaseUrl": "http://localhost:9090", "EnableDemoData": false },
    "Observability": {
      "PostgresConnectionString": "",
      "Exporters": { "Otlp": { "Enabled": true, "Endpoint": "http://localhost:4317" } }
    }
  },
  "Kestrel": {
    "Endpoints": {
      "Http": { "Url": "http://localhost:52000" },
      "Https": { "Url": "https://localhost:52001" }
    }
  }
}
```

User secrets shared with ConsoleUI: `UserSecretsId: agentic-harness-console-ui`

## How to Run

```bash
# Prerequisites: .NET 10 SDK, Node.js (for SPA dev servers)

# Configure secrets (first time only)
dotnet user-secrets set "AppConfig:AI:AgentFramework:Endpoint" "https://your-endpoint.openai.azure.com/" --id agentic-harness-console-ui
dotnet user-secrets set "AppConfig:AI:AgentFramework:ApiKey" "your-key" --id agentic-harness-console-ui

# Run (launches Kestrel + Vite dev server)
dotnet run --project src/Content/Presentation/Presentation.AgentHub

# API available at: http://localhost:52000
# WebUI: http://localhost:5173 (proxied by Vite)
# Health: http://localhost:52000/health/ai and http://localhost:52000/health/subsystems
# Metrics: http://localhost:52000/metrics (requires an authenticated caller)
```

### Optional Infrastructure (for full observability)

```bash
.\scripts\start-infrastructure.ps1
# Starts: OTel Collector (:4317), Tempo (:3200), PostgreSQL (:5432), Prometheus (:9090), Grafana (:3000)
```

## Common Tasks

### Adding a New REST Endpoint

1. Create/extend a controller in `Controllers/`
2. Add `[Authorize]` (or `[AllowAnonymous]` with justification)
3. Dispatch work via MediatR: `_mediator.Send(new MyCommand(...))`
4. Return `IActionResult` through the `ControllerBase` helpers (`Ok()`, `NotFound()`, etc.)

### Adding a New Hub Method

1. Add the method to `AgentTelemetryHub` with `[Authorize]`
2. For conversation-scoped methods, pass `GetCallerId()` as `callerId` to the conversation store and let it refuse a conversation the caller does not own; never re-check ownership in the hub (INC-18)
3. Lease the conversation's turn via `IConversationTurnLease`, and run the turn under a token linked to the handle's `LeaseLost` (see *Concurrency safety* above) — `LeasedTurn.AcquireAsync` (in `Application.AI.Common.Services`) does both, and `ConversationOrchestrator.WithTurnLeaseAsync` wraps it
4. Emit server events via `Clients.Caller.SendAsync("EventName", payload)`

### Adding a New AG-UI Event Type

1. Add the event record, deriving from `AgUiEvent`, in the matching per-family file (for example `AgUi/AgUiPlanEvents.cs`)
2. Add a `const string` for the type to the `AgUiEventType` static class
3. Emit it in `AgUiRunHandler` at the appropriate lifecycle point
4. Serialize via `IAgUiEventWriter.WriteAsync()`

## Dependencies

**Project References:**
- `Presentation.Common` -- composition root (`GetServices()`), OpenTelemetry, health checks
- `Presentation.WebUI` (conditional) -- React SPA build orchestration
- `Presentation.Dashboard` (conditional) -- Dashboard SPA build orchestration

**NuGet Packages:**
- `OpenTelemetry` / `OpenTelemetry.Extensions.Hosting` -- custom span exporter
- `Microsoft.Identity.Web` -- Azure AD JWT authentication
- `Microsoft.AspNetCore.SpaProxy` -- Vite dev server proxy (Debug only)

**Transitive (via Presentation.Common):**
- MediatR, FluentValidation, Microsoft.Extensions.AI, SignalR, all Infrastructure layers

## Testing

**Test project:** `Tests/Presentation.AgentHub.Tests`

```bash
dotnet test src/AgenticHarness.slnx --filter "FullyQualifiedName~Presentation.AgentHub"
```

**Coverage areas:**
- Hub method authorization and ownership enforcement
- SignalR connection lifecycle (connect, reconnect, disconnect)
- AG-UI SSE event serialization
- Rate limiter enforcement (MCP tool invoke)
- Dev auth bypass (only active in Development + Auth:Disabled)
- Span exporter routing (conversation-scoped vs global)
