# Magentic Orchestration — OpenTelemetry Span Schema

**Status:** Draft. Aligned to OTel Semantic Conventions **1.41.1** (GenAI sections marked *Development*; gated by `OTEL_SEMCONV_STABILITY_OPT_IN=gen_ai_latest_experimental`). MAF Magentic surface is marked *experimental* by Microsoft (`#pragma warning disable MAAIW001` in samples, even though MAF 1.0 GA shipped April 2026). The harness currently pins `Microsoft.Agents.AI` at **1.29.0** (`src/Directory.Packages.props`).

## Stability & API-churn risk

The Magentic orchestrator types live in `Microsoft.Agents.AI.Workflows` and `Microsoft.Agents.AI.Workflows.Specialized.Magentic`. The orchestrator class (`MagenticOrchestrator`) is `internal`; the **public surface we instrument against** is:

- `MagenticOrchestratorEvent` (abstract) and the three sealed `MagenticPlanCreatedEvent` / `MagenticReplannedEvent` / `MagenticProgressLedgerUpdatedEvent` derivatives.
- `MagenticProgressLedger` (public class with `IsRequestSatisfied`, `IsInLoop`, `IsProgressBeingMade`, `NextSpeaker`, `InstructionOrQuestion`, `IsStarted`).
- `MagenticPlanReviewRequest(Plan, CurrentProgress, IsStalled)` / `MagenticPlanReviewResponse`.
- `MagenticWorkflowBuilder` (`WithMaxRounds`, `WithMaxStalls`, `WithMaxResets`, `RequirePlanSignoff`).

Counters (`RoundCount`, `StallCount`, `ResetCount`) live on `MagenticTaskContext.TaskCounters` and are **internal** — instrumentation must derive their effective values from the public event stream (one progress-ledger event = one round; each `MagenticReplannedEvent` = one reset; stall is signaled by `IsStalled=true` on the `MagenticPlanReviewRequest` that precedes a replan).

## 1. Span tree overview

```
invoke_workflow magentic.{workflow_name}                       (INTERNAL, parent of the whole orchestration)
└─ invoke_agent MagenticManager                                (INTERNAL — orchestrator/manager span)
   ├─ magentic.plan_review                                     (INTERNAL — only if RequirePlanSignoff=true; covers the human pause)
   ├─ magentic.round {n}                                       (INTERNAL — zero-duration marker, one per progress-ledger update; no children)
   ├─ magentic.reset {n}                                       (INTERNAL — zero-duration marker, one per replan; no children)
   └─ ... (rounds repeat)
```

The harness emits only the spans above. The `chat {model}`, `execute_tool {tool_name}` and any participant `invoke_agent` spans come from the chat-client and framework instrumentation, not from the harness's Magentic emitter. They are never children of a round or reset marker, because those markers are closed in the same step they are opened.

The `magentic.*` span names and the `gen_ai.orchestration.magentic.*` attributes are harness-defined because the OTel spec defines `invoke_workflow`, `invoke_agent`, `chat`, and `execute_tool` but **does not** model coordination-rounds, plan reviews, or replans. These extension spans are explicitly flagged as non-standard.

## 2. Span definitions

### 2.1 `invoke_workflow magentic.{workflow_name}`

| Field | Value |
|---|---|
| `gen_ai.operation.name` | `invoke_workflow` (Required) |
| Span kind | `INTERNAL` |
| Parent | none (root) or the caller's span |
| Start | `MagenticWorkflowBuilder.Build().RunAsync(...)` |
| End | terminal `WorkflowOutputEvent` or `WorkflowErrorEvent` |
| `gen_ai.workflow.name` | from `MagenticWorkflowBuilder.WithName(...)` (Conditionally Required when available) |
| `gen_ai.orchestration.magentic.max_rounds` | int? (harness ext) |
| `gen_ai.orchestration.magentic.max_stalls` | int (harness ext, default 3) |
| `gen_ai.orchestration.magentic.max_resets` | int? (harness ext) |
| `gen_ai.orchestration.magentic.require_plan_signoff` | bool (harness ext) |
| `gen_ai.orchestration.magentic.participants` | string: comma-separated participant IDs (name when a participant has no ID) (harness ext) |
| `gen_ai.orchestration.magentic.rounds_executed` | int, set at span end (harness ext) |
| `gen_ai.orchestration.magentic.resets_executed` | int, set at span end (harness ext) |
| `gen_ai.orchestration.magentic.completion_reason` | enum: `satisfied` | `round_limit` | `reset_limit` | `error` |
| `error.type` | only if failed |

### 2.2 `invoke_agent MagenticManager`

Wraps the manager agent's lifetime. Per OTel `invoke_agent` (internal flavor, `INTERNAL` kind, since the manager runs in-process).

| Field | Value |
|---|---|
| `gen_ai.operation.name` | `invoke_agent` (Required) |
| `gen_ai.agent.name` | the fixed string `MagenticManager` |
| `gen_ai.orchestration.magentic.role` | `manager` (harness ext; the harness emits no participant span, so only the manager span carries this attribute) |

These three attributes are the only ones the harness sets on this span. The LLM calls the manager makes to plan, replan and update the progress ledger appear as `chat` spans from the chat-client instrumentation.

### 2.3 `magentic.round {n}` (extension span)

One per coordination round: the harness opens it when it receives a `MagenticProgressLedgerUpdatedEvent`, stamps the ledger state on it, and closes it in the same step. It is a zero-duration marker with no child spans.

| Field | Value |
|---|---|
| Span name | `magentic.round {round_number}` |
| Kind | `INTERNAL` |
| Parent | manager `invoke_agent` span |
| Start / End | opened and closed together on each `MagenticProgressLedgerUpdatedEvent` (zero duration) |
| `gen_ai.orchestration.magentic.round.number` | int (1-based) |
| `gen_ai.orchestration.magentic.round.stall_count_after` | int (post-update; harness derives from progress-ledger event) |
| `gen_ai.orchestration.magentic.progress.is_request_satisfied` | bool (from `MagenticProgressLedger`) |
| `gen_ai.orchestration.magentic.progress.is_in_loop` | bool |
| `gen_ai.orchestration.magentic.progress.is_progress_being_made` | bool |
| `gen_ai.orchestration.magentic.progress.next_speaker` | string (participant name) |

Events on this span:
- `gen_ai.orchestration.magentic.progress_ledger_updated` (mirrors the public `MagenticProgressLedgerUpdatedEvent`).

The harness does not open a span for the participant the round dispatches. If framework instrumentation emits an `invoke_agent {participant}` span, it is not a child of the round marker and does not carry `gen_ai.orchestration.magentic.role`.

### 2.4 `magentic.reset {n}` (extension span)

Emitted when the harness receives a `MagenticReplannedEvent` (the orchestrator reset and replanned, either because `StallCount > MaxStallCount` or because the manager's progress-ledger update threw). The harness opens and closes it in the same step, so it is a zero-duration marker: it does not wrap the replan, and the replan's `chat` span is not its child.

| Field | Value |
|---|---|
| Span name | `magentic.reset {reset_number}` |
| Kind | `INTERNAL` |
| Parent | manager `invoke_agent` span |
| `gen_ai.orchestration.magentic.reset.number` | int |
| `gen_ai.orchestration.magentic.reset.trigger` | enum: `stall` | `ledger_failure` — `stall` only when the most recent plan review reported `IsStalled=true`, otherwise `ledger_failure` |
| `gen_ai.orchestration.magentic.reset.was_stalled` | bool (the `IsStalled` flag of the most recent plan review; `false` when there was none) |

The replan itself is recorded as a `gen_ai.orchestration.magentic.replanned` event on the manager span (§3). Because the trigger is read from plan reviews, a run with `RequirePlanSignoff=false` (the harness default for a Magentic supervisor) has no plan reviews, so every reset reports `trigger=ledger_failure` and `was_stalled=false`, even one caused by a stall.

### 2.5 `magentic.plan_review` (extension span)

Emitted only when `RequirePlanSignoff=true`. Wraps the pause from `SubmitPlanReviewRequestAsync` to the resumption with `MagenticPlanReviewResponse`.

| Field | Value |
|---|---|
| Span name | `magentic.plan_review` |
| Kind | `INTERNAL` |
| `gen_ai.orchestration.magentic.plan_review.outcome` | enum: `approved` | `revised` (derived from response `messages.Count == 0`) |
| `gen_ai.orchestration.magentic.plan_review.is_stalled` | bool (mirrors request) |
| `gen_ai.orchestration.magentic.plan_review.has_progress_ledger` | bool (`CurrentProgress` is non-null on stall-triggered reviews; null on initial) |
| Events | `gen_ai.orchestration.magentic.plan_review.requested`, `gen_ai.orchestration.magentic.plan_review.resolved` |

### 2.6 `chat {model}` (LLM calls)

Each manager and participant LLM call follows OTel **GenAI Spans / Inference** verbatim: `gen_ai.operation.name=chat`, `gen_ai.provider.name`, `gen_ai.request.model`, `gen_ai.response.model`, `gen_ai.response.finish_reasons`, `gen_ai.usage.input_tokens`, `gen_ai.usage.output_tokens`, `gen_ai.response.id`, `gen_ai.request.temperature`, `gen_ai.request.top_p`, etc. All `Recommended` per spec.

### 2.7 `execute_tool {tool_name}`

Participant tool calls follow OTel `execute_tool` verbatim: `gen_ai.operation.name=execute_tool` (Required), `gen_ai.tool.name` (Required), `gen_ai.tool.call.id`, `gen_ai.tool.description`, `gen_ai.tool.type`. Note: the manager agent in MAF Magentic **does not call tools** — only participants do.

## 3. Task Ledger representation

The outer Task Ledger is the manager's plan-of-record. It surfaces as:

- A `MagenticPlanCreatedEvent` (initial) or `MagenticReplannedEvent` (subsequent) carrying `FullTaskLedger : ChatMessage`.
- Represented in spans as a **span event** on the manager `invoke_agent` span: `gen_ai.orchestration.magentic.plan_created` / `gen_ai.orchestration.magentic.replanned`. Use a span event (not an attribute) because the plan content is potentially large and is opt-in capture.
- Stable attribute on the event: `gen_ai.orchestration.magentic.plan.version` (monotonic int — 1 for initial, +1 per replan).

## 4. Progress Ledger representation

The inner Progress Ledger surfaces once per coordination round. Represent it as **attributes on the `magentic.round` span** (low-cardinality booleans + `next_speaker` string), not as a span event, because every round emits exactly one ledger and the booleans drive sampling/filtering. No ledger content is attached today (see §7).

## 5. Stall counter + replan

Stall is **not directly observable** from the public event stream — it lives on `MagenticTaskContext.TaskCounters.StallCount`. The harness derives effective stall semantics:

- A round whose progress ledger has `IsInLoop=true` or `IsProgressBeingMade=false` increments the harness-side stall counter; a clean round decrements it (floor 0). This mirrors the orchestrator's logic.
- When `StallCount > MaxStallCount` the orchestrator resets and replans. The harness records the reset only when the `MagenticReplannedEvent` arrives, as a zero-duration `magentic.reset {n}` marker, and reports `trigger=stall, was_stalled=true` only if the preceding plan review said `IsStalled=true` (§2.4).
- Replans always open a new round-numbering generation. Surface this with `gen_ai.orchestration.magentic.plan.version` so timelines can group rounds under their governing plan.

## 6. HITL plan-review hook

When `RequirePlanSignoff=true`, the orchestrator emits a `MagenticPlanReviewRequest` and **pauses** the workflow. The `magentic.plan_review` span (§2.5) covers the entire pause:

- Span starts on `SubmitPlanReviewRequestAsync`.
- A `gen_ai.orchestration.magentic.plan_review.requested` event marks the start of the suspension, and a `gen_ai.orchestration.magentic.plan_review.resolved` event its end.
- Span ends on `ExternalResponse` arrival; `outcome` is `approved` if `MagenticPlanReviewResponse.Messages` is empty, otherwise `revised`.
- Pause duration is the span duration; the harness records no separate plan-review duration metric.

## 7. Content capture policy

Following OTel GenAI guidance ("OpenTelemetry instrumentations SHOULD NOT capture [model instructions, user messages, model outputs] by default, but SHOULD provide an option for users to opt in"), **all of the following are opt-in only**, under `AppConfig:AI:Telemetry:ContentCapture`. The master switch `Enabled` defaults to `false`, and each row also needs its own flag (every flag defaults to `false`). With `Enabled=true` the host refuses to start unless the `OTEL_SEMCONV_STABILITY_OPT_IN` environment variable is set to `gen_ai_latest_experimental`.

| Attribute / Event content | Flag | When enabled |
|---|---|---|
| `gen_ai.input.messages` / `gen_ai.output.messages` on `chat` spans | `CapturePromptContent` / `CaptureOutputContent` | follow OTel JSON schema |
| `gen_ai.tool.call.arguments` / `gen_ai.tool.call.result` on `execute_tool` | `CaptureToolCallArguments` / `CaptureToolCallResult` | follow OTel guidance |
| `gen_ai.orchestration.magentic.plan.content` on plan_created/replanned events | `CaptureMagenticPlanContent` | not attached today (see below) |
| `gen_ai.orchestration.magentic.progress.instruction_or_question` on round span | `CaptureMagenticProgressContent` | not attached today (see below) |
| `gen_ai.orchestration.magentic.replan.reason` on reset span | `CaptureMagenticReplanReason` | not attached today (see below) |
| `gen_ai.orchestration.magentic.plan_review.feedback` on plan_review span | `CaptureMagenticPlanReviewFeedback` | not attached today (see below) |

The four `chat` / `execute_tool` flags share one switch: turning on any of them enables the OpenTelemetry instrumentation's sensitive-data capture, which records all four kinds of content. The four `CaptureMagentic*` flags are read by helper methods on `MagenticSpanEmitter`, but the event subscriber that drives a live run calls only the content-free versions, so these attributes are not emitted even when the flags are on.

Metadata-only spans (counters, booleans, IDs, durations, finish reasons) are always emitted.

## 8. Sources

- OTel GenAI agent/framework spans (semconv 1.41.1, *Development*): https://opentelemetry.io/docs/specs/semconv/gen-ai/gen-ai-agent-spans/
- OTel GenAI client spans (`chat`, `execute_tool`, content-capture policy): https://opentelemetry.io/docs/specs/semconv/gen-ai/gen-ai-spans/
- OTel GenAI attribute registry: https://opentelemetry.io/docs/specs/semconv/registry/attributes/gen-ai/
- MAF Magentic orchestration docs (C# / Python): https://learn.microsoft.com/agent-framework/workflows/orchestrations/magentic
- `MagenticOrchestrator.cs` (event emission, stall/reset/replan logic): https://github.com/microsoft/agent-framework/blob/main/dotnet/src/Microsoft.Agents.AI.Workflows/Specialized/Magentic/MagenticOrchestrator.cs
- `MagenticProgressLedger.cs` (public ledger fields): https://github.com/microsoft/agent-framework/blob/main/dotnet/src/Microsoft.Agents.AI.Workflows/MagenticProgressLedger.cs
- `MagenticPlanReviewRequest.cs` (HITL request shape): https://github.com/microsoft/agent-framework/blob/main/dotnet/src/Microsoft.Agents.AI.Workflows/MagenticPlanReviewRequest.cs
- `MagenticWorkflowBuilder.cs` (limits, default `MaxStalls=3`, MAF's own `RequirePlanSignoff` default true; the harness passes `false` unless the supervisor's AGENT.md sets `require-plan-signoff`): https://github.com/microsoft/agent-framework/blob/main/dotnet/src/Microsoft.Agents.AI.Workflows/MagenticWorkflowBuilder.cs
- MAF 1.0 GA announcement (April 2026): https://devblogs.microsoft.com/agent-framework/microsoft-agent-framework-version-1-0/
- Magentic-One paper (original two-ledger design): https://arxiv.org/abs/2411.04468
