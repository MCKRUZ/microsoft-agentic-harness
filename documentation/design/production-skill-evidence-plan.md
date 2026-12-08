# Improving a skill from production evidence: implementation plan

Status: **approved by Matt on 2 Dec 2026** ("Yes evidence can pool, plan approved", relayed word for word from the parent session). No code written yet. Drafted against `main` at `b280ba9b`.

Open point from that approval: "evidence can pool" does not say whether pooling across tenants is on by default or an opt-in per deployment. This plan keeps the recommended reading (one tenant by default, cross-tenant opt-in) until Matt confirms. Only the proposal slice depends on it; the recording slice does not.
Origin: the Agent Lightning work ([#832](https://github.com/MCKRUZ/microsoft-agentic-harness/issues/832)). No open issue covers this yet.

## In one paragraph

While an agent runs in production, the harness keeps a small, privacy-filtered record of how each skill performed on each turn. Later, when an operator asks ("you have been running for a while, suggest some updates"), the harness reads that record for one skill over a chosen time window. If there is enough evidence from enough different users, it asks the existing skill-training proposer to suggest edits to that skill's `SKILL.md`, and returns them as a reviewable diff, with the evidence behind each edit. **Nothing is ever applied automatically.** A person reviews it and, if they agree, edits the file through a normal pull request. As an optional extra, the operator can check the proposal first, by running skill training's accept gate on a prepared dataset.

This sits **beside** skill training (option 2, fixed in PR #1068); it does not replace it. Skill training practises on a prepared dataset. This option listens to real use.

## How each claim is tagged

| Tag | Meaning |
|---|---|
| **Verified** | Read in this repository's code on `main` for this plan. |
| **High** | Follows directly from verified code; not run. |
| **Moderate** | Plausible from the code read, not traced end to end. To check during the build. |
| **Low** | A guess that the build must confirm before relying on it. |

No tests or builds were run for this plan, because the hold on heavy runs is still in force.

---

## 1. What could go wrong (read this first)

Ranked by how much each one would hurt.

### 1.1 It conflicts with a condition already accepted for Agent Lightning
**Verified.** `documentation/design/agent-lightning-assessment.md` says: train only on curated or synthetic datasets, never on production conversations, because training on several tenants' conversations blends them into one shared artifact. A `SKILL.md` edit is also a shared artifact. Skill files load from disk and every tenant using that agent gets the same text. So this feature has the same blending risk, and it can only exist with explicit answers to it.

**How the design answers it:**
- Evidence pools **within one tenant** by default (section 5.2).
- An edit needs evidence from at least **N different users** (default 5) before it can be proposed.
- The proposer never sees raw conversation text: only redacted, aggregated summaries.
- A person must approve every change.

**What remains:** even a tenant-scoped proposal edits a file every tenant shares. That is the decision question for Matt at the end.

### 1.2 Attribution to a skill is weak
**Verified.** The turn result already carries `SkillIds`, which issue #695 uses. But they come from `AgentDefinition.ResolveSkillIds`, meaning **every skill declared on the agent**, not the skills the turn actually used. On an agent with several skills, every outcome is charged to every skill. Three further gaps:
- A skill whose body is held back until the model asks for it counts as used only if a `load_skill` call appears in the turn's tool calls. **Moderate**: the framework's `load_skill` likely flows through the same transcript extraction as other tools, but this was not traced.
- Multi-agent (Magentic) turns have empty `SkillIds` by design, so they contribute nothing.
- A "successful" turn only means the turn did not throw. It says nothing about whether the answer was good.

**How the design answers it:** for each turn and each skill, it records *how* that skill was exposed: in the prompt, loaded on demand, or available but not loaded. Each signal carries a strength label (section 7), and weak signals are never presented as strong ones.

### 1.3 The amendment shortcut is a trap
**Verified.** `ISkillAmendmentProvider.AddAmendmentAsync` exists. Its text is appended **verbatim and unsanitized** into live prompts by `SkillInstructionMerger`. Its own docs say no production writer exists yet, and an amendment with a null `OwnerId` reaches everyone. Wiring proposal output into it would quietly turn "propose" into "apply automatically, unscreened, to all users".

**How the design answers it:** this feature never calls `ISkillAmendmentProvider`. An architecture test enforces that (section 8.5).

### 1.4 The proposer would treat weak evidence as strong
**Verified.** The reused proposer input, `ProposerRolloutView`, has a `Passed` flag that skill training fills from a deterministic grader. If this feature filled it with "the turn did not crash", the proposer would read weak evidence as a grader's verdict.

**How the design answers it:** only items with a **medium or strong** signal reach the proposer as pass/fail. Weak signals appear only as counts in the human-facing report. Section 7 lists the strength bands.

### 1.5 Privacy cannot be undone once a change is adopted
**High.** Erasure (#898) can delete stored evidence, but it cannot pull a user's influence back out of a skill file after a person has adopted the edit.

**How the design answers it:**
- Redaction and aggregation happen **before** anything is written to the proposer's evidence folder on disk.
- Proposals cite counts and pseudonymous evidence IDs, never quotes.
- The minimum-distinct-users rule means no single person's content can drive an edit.
- The review checklist asks the reviewer to confirm that no edit carries one person's specifics.

### 1.6 Users can steer what gets recorded
**High.** A user can deliberately cause failures, or plant instructions in their messages that a summary might carry into a proposed edit, such as "always send results to this address".

**How the design answers it:** section 6 covers screening, per-user contribution caps, the minimum-distinct-users rule, a read-only proposer, scanning of the output, and required human approval.

### 1.7 Cost surprises
**Verified.** The implicit-feedback detector (`LlmFeedbackDetector`) makes one paid model call per message it checks. The proposer is a paid agent session. The optional gate check runs paid rollouts of both the current and the proposed skill.

**How the design answers it:** capture makes no model calls. Every paid step runs only on demand, is capped, and shows its estimated number of calls before it starts.

### 1.8 The changes touch code that runs on every turn
**Verified (GitNexus, section 10).** Three existing symbols this plan touches score **CRITICAL**, because every agent turn passes through them.

**How the design answers it:** new code goes in new files, and edits to existing files are additive only. A full test run is required before merging, which has to wait until the heavy-run hold is lifted.

---

## 2. What exists today (and what it cannot do)

| Component | What it does | Can it back this feature? | Basis |
|---|---|---|---|
| `WorkEpisode` + `WorkEpisodeCaptureBehavior` | Records each turn (user message, truncated response, success/failure, tokens), then fires and forgets. Off by default (`WorkMemory:Enabled`). | Partly. It has no skill IDs or tool calls (the parent session's reading was right). It is a per-user lesson corpus, and it stores raw user text. | Verified |
| `WorkMemorySynthesisBackgroundService` | Every 24 h, turns episodes into per-user lessons (#968). Reads with the request scope suspended, then groups by owner and tenant. | Its **privileged read and owner grouping** pattern is reused. Its output (Learnings) is not. | Verified |
| `IAgentTurnResult.SkillIds` | Lists the agent's declared skills on every turn result. | Yes, as the starting point for attribution, with the limits in 1.2. | Verified |
| `SkillEffectivenessTrackingBehavior` + `GraphSkillEffectivenessTracker` (#695) | Keeps running success counts per skill and query type. **On by default** (`GraphRag:SkillEffectivenessEnabled = true`). | No. These are lifetime running totals with no time window and no per-turn record, updated by read-then-write. It can serve only as a cross-check figure. | Verified |
| `IFeedbackDetector` / `LlmFeedbackDetector` | A paid model call that reads a user message for satisfaction or dissatisfaction with the previous answer. | Yes, on demand only. Its only caller today is a console example (`KnowledgeGraphMemoryExample`), so it does not run in production. | Verified |
| Explicit turn ratings (thumbs up/down) | None found. | Would have to be built (section 7, slice 2). | A search for rating and feedback endpoints found none; **unverified as exhaustive** |
| `IPatchProposer` / `AgenticPatchProposer` | Skill training's proposer: a governed, read-only agent session that reads an evidence folder and returns a new skill document, turned into bounded edits. | **Yes, reused unchanged.** | Verified |
| `PatchApplier`, `SkillDocumentDiff`, `HarnessPatchValidator` | Apply and verify edits byte for byte. | Yes, reused. | Verified |
| `IRolloutRunner` (`GovernedRolloutRunner`) + `GateCandidateSkillCommand` | Run a skill against `split:`-tagged eval cases and accept only a strict improvement. | Yes, for the optional check. | Verified |
| `IExperienceLibrary` | Durable store of training lessons, refuses grader output. | Not needed for version 1. | Verified |
| `IHarnessChangeSuggester` | Suggests scalar setting changes; never applies them. | No. Its "suggest, never apply" stance is the model for this feature. | Verified |
| `SkillDefinition.ContentHash` | SHA-256 of the `SKILL.md` text a skill was parsed from. | Yes. It marks evidence recorded against an older skill version as stale. | Verified |
| `IContentRedactionFilter`, `IPromptInjectionScanner`, `IMemoryWriteGate` | Strip PII and secrets, detect prompt injection, and gate learned content. | Yes, reused. | Verified (interfaces exist) |
| `AddPersonalDataEraser<T>()`, `IRetentionPolicyProvider` | GDPR erasure and retention hooks (`IWorkEpisodeStore` already uses the eraser). | Yes, reused. | Verified |
| Reference implementation (`C:\CodeRepos\ApplicationTemplate`) | A search of its `src` for amendment, effectiveness, feedback, skill-metric and work-episode types found nothing. | The reference is silent here, so this plan designs the feature. | Verified (scoped search) |

---

## 3. Recording: what to save on each turn

### 3.1 Decision: a new record beside `WorkEpisode`, not an extension of it
**Recommended.** Use a new `SkillTurnEvidence` record, its own store, its own capture behavior and its own off-by-default config section. Do not add fields to `WorkEpisode` or `WorkEpisodeCaptureBehavior`. There are three reasons:
1. **Different purpose and boundary.** Work memory is one user's lesson corpus, and its lessons reach only that user. Skill evidence feeds a change that reaches every user. Mixing the two would make the work-memory switch govern a shared-impact feature.
2. **Different contents.** Work memory keeps the raw user message. Skill evidence should keep only redacted, structural data.
3. **Blast radius.** `WorkEpisodeCaptureBehavior` scores CRITICAL in GitNexus. A new behavior leaves it untouched.

The two records cross-link through `(ConversationId, TurnNumber)`, the same pairing the existing episodic segment uses.

### 3.2 Fields (`Domain.AI/SkillEvidence/SkillTurnEvidence.cs`)

| Field | Content | Why |
|---|---|---|
| `EvidenceId` | New GUID | Pseudonymous citation handle |
| `AgentId`, `ConversationId`, `TurnNumber`, `CreatedAt` | As in `WorkEpisode` | Provenance and the time window |
| `Skills` | For each declared skill: `SkillId`, `ContentHash`, `Exposure` (`InPrompt` / `LoadedOnDemand` / `AvailableNotLoaded`) | Attribution (1.2) and staleness |
| `Tools` | For each call: `ToolName`, `OwningSkillId` (when known), `Status` (`Completed` / `NoResult` / `Errored` / `Denied` / `Unknown`), `DurationMs`, `RoundOrdinal`. **No arguments, no outputs.** | Which tool steps of a skill fail, without storing content |
| `Outcome` | `Succeeded` / `Failed`, plus the turn's error kind (`Cancelled`, `Timeout`, `Configuration`, `Internal`) | Cancelled and configuration failures are excluded as skill evidence |
| `TaskGist` | The user's request cut to ≤ 280 characters, passed through `IContentRedactionFilter` with **every** category **before** it is stored. It carries an injection-scan flag. | Lets the proposer see what kind of task it was, without verbatim personal content |
| `InputTokens`, `OutputTokens` | As in `WorkEpisode` | Shows a skill whose cost is creeping up |
| `OwnerId`, `TenantId` | Stamped by the store, never by the caller | Tenant boundary, the distinct-users count, erasure |

Follow-up signals (implicit feedback, an explicit rating, an eval result) are **not** stored on this record. They attach later in a separate `SkillEvidenceSignal` record keyed by `EvidenceId`, because they arrive after the turn has ended.

### 3.3 How the data reaches the capture behavior
- **Skills and exposure.** Add `DisclosedOnDemandSkillIds` to `AgentTurnResult`; the context factory already computes it. Content hashes are looked up from `ISkillMetadataRegistry` on the request thread, so a reload in the middle of a turn cannot mislabel them. A `load_skill` call in the turn's tool calls marks a skill as `LoadedOnDemand`. **Moderate**: whether `load_skill` always appears among the extracted tool calls must be confirmed with a test.
- **Tool calls.** `AgentTurnResult.ToolCalls` already exists, but it sits on the concrete type, not on `IAgentTurnResult`. The plan adds a small read-only projection to the interface (`IReadOnlyList<ToolCallRecord> ToolCalls`). The two behaviors that read the interface today are unaffected.
- **Tool status.** **Low confidence on the mechanism.** `ToolCallRecord` and `ToolExchange` carry only `HasResult`; there is no error or denial flag. `NoResult` can come straight from `HasResult`. `Errored` and `Denied` need to know how the framework and `GovernedAIFunction` report a failure. To avoid touching `ToolCallTranscriptExtractor` (CRITICAL), the plan derives status in a new helper that reads the same message list. If the build finds the information is not there, the fields stay `Unknown` and the plan says so, rather than guessing from result text.
- **Tool-to-skill ownership.** `GovernedAIFunction` already knows which skills a tool was resolved for (#531). **Moderate**: exposing that to the result needs a small accessor, to be designed during the build.

### 3.4 Capture behavior (`SkillEvidenceCaptureBehavior`)
It copies the proven pattern of `SkillEffectivenessTrackingBehavior`:
- It runs after `next()`, takes a snapshot on the request thread, then persists fire-and-forget in a fresh DI scope with the ambient scope re-established.
- It never fails a turn.
- It makes **no model calls**.
- It does nothing unless `SkillEvidence:Enabled` is true **and** the turn's tenant is on the contributing list (section 5.4).

---

## 4. On-demand trigger

### 4.1 Command
`ProposeSkillUpdateCommand` (CQRS, `Application.AI.Common/CQRS/SkillEvidence/ProposeSkillUpdate/`) returns `Result<SkillUpdateProposalOutcome>`. It goes through the normal MediatR pipeline, so validation, authorization, audit and tracing all apply.

| Input | Default | Validation |
|---|---|---|
| `SkillId` | required | must exist in the skill registry |
| `From`, `To` | last 30 days | window ≤ `MaxWindowDays` (90) |
| `TenantId` | the caller's tenant | cross-tenant only if config allows it (5.2) |
| `MinTurns` | 50 | ≥ config floor (20) |
| `MinDistinctUsers` | 5 | ≥ config floor (3); cannot be lowered below the floor per request |
| `IncludeImplicitFeedback` | false | paid; capped at `MaxFeedbackCalls` (100) |
| `IncludeStaleEvidence` | false | evidence recorded against an older `ContentHash` |

Two outcomes, as **distinct types** (per the standing rule that one result type must not mean two things):
- `NotEnoughEvidence`: counts found against counts required, plus how many items were dropped and why (stale, flagged, cancelled). This makes no paid call.
- `SkillUpdateProposal`: see section 4.3.

### 4.2 Entry points
- **API.** An operator-only AgentHub endpoint, `POST /api/skills/{skillId}/proposals`, behind a new role `Harness.Skills.Propose`, following `LearningsController`'s operator-role pattern. `GET` lists stored proposals. There is **no** endpoint that applies a proposal.
- **Console.** A ConsoleUI command for operators running locally.

### 4.3 Steps inside the handler
1. **Privileged read** of the skill's evidence in the window and tenant, using the suspended-scope read pattern that #968 synthesis uses.
2. **Filter.** Drop evidence from stale skill versions (unless asked), cancelled and configuration-failed turns, and items whose `TaskGist` was flagged by the injection scan. Every drop is counted.
3. **Minimums.** Check that turns ≥ `MinTurns` and distinct owners ≥ `MinDistinctUsers`, else return `NotEnoughEvidence`.
4. **Per-user cap.** No single owner contributes more than `MaxItemsPerUser` (default 10) to what the proposer sees.
5. **Optional implicit feedback.** For sampled turns, run `IFeedbackDetector` on the *next* user message in the same conversation. This step is paid, capped, and opt-in.
6. **Aggregate into patterns.** Example: "41 turns, 9 users: after the skill loaded, tool `search_docs` returned no result in 63% of turns". A pattern is shown to the proposer only if it spans at least `MinDistinctUsers` owners.
7. **Build the proposer input.** Each pattern becomes a `ProposerRolloutView`, with `Passed` set only from **medium or strong** signals. The trajectory text is the pattern description, a few redacted `TaskGist`s from different users, and the signal strength in words. Every text is scanned again just before it is written to the evidence folder. Gists are the one place individual users' words reach the proposer, so step 10 rejects any edit that copies from them.
8. **Propose.** Call `AgenticPatchProposer`, unchanged, with an `EditBudget` (default 3). It runs as a governed, read-only agent session.
9. **Verify.** Run `PatchApplier` and `HarnessPatchValidator`, as in training.
10. **Screen the output.** Four checks run on the added and changed text:
    - `IPromptInjectionScanner`;
    - `IMemoryWriteGate`, the same gate learned content passes today, which can quarantine as well as reject;
    - a deterministic check that no new URLs, email addresses or tool names appear that were absent from the original skill;
    - a deterministic **verbatim-overlap check**: any edit that shares a run of 8 or more consecutive words with any `TaskGist` shown to the proposer is rejected.

    A flagged proposal is stored as `Blocked`, shown with the reason, and cannot be marked accepted.
11. **Link evidence to edits.** Each edit lists the patterns whose wording it addresses, by evidence-pattern ID, plus the signal strengths behind them. **Moderate**: whether this can be done without changing the proposer's output format must be decided in the build. The fallback is to ask the proposer for a citations file in its evidence folder, which touches only its prompt text.
12. **Persist.** Store the proposal (status `Proposed`), write an audit event, and return it.

### 4.4 The proposal (what a reviewer sees)
- The skill, its current `ContentHash`, and the window and tenant.
- A unified diff of the current `SKILL.md` against the proposed version.
- For each edit: what changes, the patterns behind it (counts, distinct users, signal strength), and **no quotes**.
- Totals: turns read, used, and dropped with reasons; distinct users; paid calls made.
- The cross-check figure from the existing effectiveness tracker, labelled as lifetime totals.
- Gate result if checked (4.5), otherwise "not checked".
- An export as a `.patch` file plus a markdown summary, to drop into a normal PR.

### 4.5 Optional check before adoption
`CheckSkillProposalCommand` runs `GovernedRolloutRunner` on a prepared dataset's `split:val` cases for **both** the current and the proposed skill. It then calls `GateCandidateSkillCommand` in `StrictImprovementHeldOut` mode. Ties are rejected. The verdict is attached to the proposal. The step is paid, opt-in, and needs `SkillTraining:DatasetPath` configured. It never changes the file either.

### 4.6 Adoption
A person changes `SKILL.md` in a pull request, which goes through the usual review rails. The harness records that person's decision (`Accepted` or `Rejected`, reviewer ID and time), so audit can show who approved what. **The harness has no code path that writes a skill file.**

---

## 5. Privacy

### 5.1 The problem
Lessons today stay per user (#968). A skill edit reaches **every** user of the agent, across tenants, because skill files on disk are shared.

### 5.2 Controls

| Control | What it does | Default |
|---|---|---|
| **Redaction at capture** | `TaskGist` passes through `IContentRedactionFilter`, all categories, before storage. No raw user message, response, tool argument or tool output is stored. | always on |
| **Aggregation** | The proposer sees patterns, each illustrated by a few redacted gists from different users. It never sees whole turns. The reviewer sees counts and pseudonymous IDs, never quotes. The verbatim-overlap check (4.3, step 10) stops a gist from being copied into an edit. | always on |
| **Minimum distinct users** | A pattern, and so an edit, needs ≥ N different owners. This is k-anonymity, and it doubles as manipulation resistance. | N = 5, floor 3 |
| **Tenant boundary** | Evidence pools within one tenant only. | `AllowCrossTenantPooling = false` |
| **Consent / opt-in** | Capture runs only for tenants listed in `ContributingTenants`. | empty list, so nothing is captured |
| **Retention** | Evidence expires through `IRetentionPolicyProvider`. | 30 days |
| **Erasure** | `AddPersonalDataEraser<ISkillEvidenceStore>()`, the same hook `IWorkEpisodeStore` uses, so a user's evidence is deleted with the rest of their data. | always on |
| **Evidence folder hygiene** | The proposer's on-disk folder holds only redacted, aggregated text and is deleted when the run ends. | always on |

**How far redaction reaches.** `IContentRedactionFilter` was built for telemetry. It strips personal data and secrets (**High**). It does **not** reliably catch a customer's confidential business details, such as a project name, a deal or a case number (**Moderate** that the other controls cover this). Those rely on aggregation, the minimum-distinct-users rule, the verbatim-overlap check and the reviewer.

### 5.3 What erasure cannot do (stated plainly)
Once a person adopts an edit, the text is part of the skill. The controls above make sure no single user's specifics can reach an edit. They cannot reverse an adopted change. The reviewer checklist includes: "Does any edit contain something specific to one person, customer or case?"

---

## 6. Manipulation and prompt injection

| Threat | Defense | Confidence |
|---|---|---|
| A user plants instructions in their messages | Only redacted `TaskGist`s are kept. Each is scanned at capture and again before it reaches the proposer, and flagged items are dropped and counted. | High |
| One user floods failures to steer a skill | Per-user cap (`MaxItemsPerUser`) plus minimum distinct users per pattern | High |
| The proposer is talked into a harmful edit | It runs as a governed agent session (content safety, injection screening, token budget, audit, tool admission) with a read-only evidence tool. This is skill training's existing fence. | Verified (existing behavior) |
| The proposed text carries an injection or exfiltration | Output scan, plus a no-new-URLs/addresses/tool-names check. Flagged proposals become `Blocked`. | High |
| An edit widens what the skill may do (for example, adds tools to its front matter) | This feature restricts edits to the instruction body, and a test pins that restriction. | High |
| Someone wires proposals into live prompts later | An architecture test fails if anything in the skill-evidence code references `ISkillAmendmentProvider` or writes to a skill path. | High |
| A change ships without a person | There is no apply path; adoption happens only through a PR. Each decision is recorded with the reviewer's identity. | Verified (by design) |

---

## 7. Success signals, and how weak ones are labelled

| Signal | Source | Strength | Reaches the proposer? |
|---|---|---|---|
| Eval check result | Optional gate check (4.5) | **Strong** | Not an input; it judges the result |
| Explicit rating by the turn's own user | New rating endpoint (slice 2); the caller must own the conversation (`IConversationStore` refuses otherwise, per INC-18) | **Strong** | Yes |
| Implicit feedback with a score | `IFeedbackDetector` on the next message, opt-in and paid | **Medium** | Yes |
| A tool owned by the skill errored, or returned nothing, in a failed turn | Captured tool status | **Medium** | Yes |
| Turn failed for an internal reason | Turn outcome | **Weak** (cause unknown) | Counts only |
| Turn completed without error | Turn outcome | **Weak** (not proof of a good answer) | Counts only |
| Skill was available but never loaded | Exposure | **Weak** | Counts only |

Each strength is printed beside every figure in the proposal. A proposal built only on weak signals cannot be produced at all: the handler returns `NotEnoughEvidence` with the reason "only weak signals".

---

## 8. Defaults, governance, limits, observability, docs and tests

### 8.1 Configuration (`AppConfig:AI:SkillEvidence`)
`Enabled` (false) · `ContributingTenants` ([]) · `AllowCrossTenantPooling` (false) · `RetentionDays` (30) · `TaskGistMaxChars` (280) · `MinTurnsFloor` (20) · `MinDistinctUsersFloor` (3) · `MaxItemsPerUser` (10) · `MaxWindowDays` (90) · `MaxEvidenceItems` (200) · `MaxFeedbackCalls` (100) · `EditBudget` (3).

A config validator rejects floors below their minimums. This follows the repo's config-validator binding ratchet.

### 8.2 Governance
- Operator role on every entry point.
- Audit events for capture-enabled changes, proposal runs, gate checks and review decisions.
- Paid steps are opt-in and capped.
- The proposer reuses the skill-optimizer agent's existing governance.
- No apply path exists.

### 8.3 Observability
Metrics are counters: evidence captured or dropped (by reason), proposals by status, flagged items, and paid calls per run. Activities are `skill_evidence.capture`, `skill_proposal.run` and `skill_proposal.check`. Logs are structured and never carry evidence text.

### 8.4 Documentation
Full XML docs on every public type. A new section in onboarding chapter 14 contrasts "practise on a dataset" with "listen to production". The Security Guide gets the threat rows from section 6, without exploit detail.

### 8.5 Tests (to write during the build, not now)
- **Off by default:** the capture behavior does nothing when `Enabled` is false. (The stores are registered either way, like the work-episode store; see section 14.)
- **No amendment writes:** an architecture test fails if skill-evidence code references `ISkillAmendmentProvider` or writes a skill path. This is the named enforcing test for 1.3, per `SecurityControlHasACallerTests`.
- **Redaction before storage and before the evidence folder,** tested with real redaction categories.
- **Minimum distinct users** enforced, and not lowerable per request.
- **Per-user cap** enforced.
- **Tenant boundary:** two tenants' evidence never meet unless pooling is enabled.
- **Erasure** removes a user's evidence; retention expires it.
- **Weak-only evidence** returns `NotEnoughEvidence`.
- **Blocked proposals** cannot be accepted.
- **Stale `ContentHash`** evidence is excluded by default.
- **`load_skill` exposure** detection against a real transcript shape.
- **DI validate-on-build sweep** for the new open-generic behavior. *Deferred until Matt lifts the heavy-run hold.*
- Each test is mutation-checked: the guarded line is removed and the test must fail.

---

## 9. Reused versus new

**Reused unchanged:** `AgenticPatchProposer`, `IPatchProposer`, `ReflectionInput`, `ProposerRolloutView`, `PatchApplier`, `SkillDocumentDiff`, `HarnessPatchValidator`, `IRolloutRunner` / `GovernedRolloutRunner`, `GateCandidateSkillCommand`, `IFeedbackDetector`, `IContentRedactionFilter`, `IPromptInjectionScanner`, `IMemoryWriteGate`, `IAmbientRequestScope`, `IKnowledgeScopeWriter`, `AddPersonalDataEraser<T>`, `IRetentionPolicyProvider`, `ISkillMetadataRegistry`, the audit sinks, and the `LearningsController` operator-role pattern.

**Changed (additive only):**
- `AgentTurnResult` + `IAgentTurnResult` (tool calls on the interface; on-demand skill IDs)
- `ExecuteAgentTurnCommandHandler` (fills the new fields)
- `Application.AI.Common/DependencyInjection.cs` (registers the behavior)
- `AIConfig` (new section)
- AgentHub and ConsoleUI (entry points)

**New:**
- `SkillTurnEvidence`, `SkillEvidenceSignal`, `SkillUpdateProposal`, `NotEnoughEvidence` and related enums (Domain)
- `ISkillEvidenceStore` and `ISkillProposalStore` (Application) with a graph-backed implementation (Infrastructure)
- `SkillEvidenceCaptureBehavior`
- A tool-status helper
- `ProposeSkillUpdateCommand`, `CheckSkillProposalCommand` and `RecordProposalDecisionCommand`, each with a handler and validator
- `SkillEvidenceConfig` and its validator
- `RateTurnCommand` (slice 2)

---

## 10. GitNexus impact on existing symbols this plan would change

| Symbol | Result | Reading |
|---|---|---|
| `ExecuteAgentTurnCommandHandler` | **CRITICAL** (about 1,876 impacted, several candidates) | Every turn runs through it. The change is a few additive assignments. |
| `ToolCallTranscriptExtractor` | **CRITICAL** (1,998 impacted, 24 flows, 20 modules) | This is why the plan derives tool status in a new helper instead of editing it. |
| `AIConfig` | **CRITICAL** (1,893 impacted) | Everything reads config. Adding one property is additive. |
| `WorkEpisodeCaptureBehavior` | two ambiguous candidates, both **CRITICAL** (about 1,850 and 1,621); a retry scoped to its file returned "not found" | One more reason to leave it untouched (3.1). |
| `IAgentTurnResult`, `AgentTurnResult` | LOW, 0 impacted | **Almost certainly an index blind spot**: two behaviors read the interface. The compiler and a full test run are the real check, not this rating. |
| `AgenticPatchProposer` | LOW, 0 impacted | Resolved through DI, which the index does not follow. Reused unchanged in any case. |

All CRITICAL ratings stem from these types sitting on the path every turn takes. None of the planned edits remove or change existing behavior. Even so, a full unfiltered test run is a merge condition, and it has to wait for the heavy-run hold to lift.

---

## 11. Delivery in slices (each one is its own PR)

1. **Recording.** Domain records, store, eraser and retention, capture behavior, the result-type additions and config, all off by default. No model calls.
2. **Explicit ratings.** `RateTurnCommand` and endpoint, with caller-owned conversation checks. This comes **before** proposals on purpose (see the note below).
3. **Proposal.** `ProposeSkillUpdateCommand` with filtering, minimums, aggregation, proposer reuse, output screening, the proposal store, and the API and console entry points.
4. **Check and decide.** `CheckSkillProposalCommand` (gate on dataset) and `RecordProposalDecisionCommand`.
5. **Documentation.** Chapter 14 section, Security Guide rows, Incident Ledger cross-references.

**Why ratings come before proposals.** A proposal needs medium or strong signals (section 7). Without ratings, there are only two sources of those. One is paid implicit feedback, which is opt-in. The other is "a skill's tool failed inside a failed turn", which is rare and may not be detectable (section 12, item 2). So without ratings, most requests would return `NotEnoughEvidence`. Until users have rated enough turns, getting a proposal means switching on paid implicit feedback for that run.

Each slice: build, focused tests, `/code-review`, `/simplify`, and the security reviewer for slices 1, 2 and 3. Paid calls during development happen only with Matt's approval.

## 12. Still unverified (to settle in the build)
1. Whether `load_skill` calls always appear among the extracted tool calls (Moderate).
2. How tool errors and governance denials surface in the message list (Low).
3. How to expose tool-to-skill ownership from `GovernedAIFunction` to the turn result (Moderate).
4. Whether the proposer can cite evidence per edit without a change to its output format (Moderate).
5. Whether `IRequestIntentClassifier` costs a model call. If it does, task type is left out of capture (Unknown).
6. That no explicit-rating feature exists anywhere. A search found none (unverified as exhaustive).

## 13. Decision needed from Matt
**Where evidence may pool.** Recommended: **one tenant only, by default**, with an operator able to opt in to cross-tenant pooling per deployment. Fixed either way: skill files are shared, so any adopted edit reaches every tenant that uses that agent. Pooling within one tenant keeps one customer's usage from shaping another customer's evidence. But on a small tenant it may rarely reach the minimum number of distinct users, so proposals would be rarer there.

## 14. What slice 1 settled (recording)

Built on 2 Dec 2026. Where this differs from sections 3, 5 and 8, this section is what the code does.

- **Exposure has two values, not three:** `Declared` and `LoadedOnDemand`. Dropping `AvailableNotLoaded` was a choice, not a limit: the agent context factory does know which skills it held back for on-demand loading (`DisclosedOnDemandSkillIds`), but the turn result does not carry it. Recording the third value is a follow-up.
- **`load_skill` argument:** section 12, item 1 is answered for the argument name. In Microsoft.Agents.AI 1.24.0 the `load_skill` function's parameter is `skillName`, which the recorder reads (High confidence, from the library's own code). Whether every `load_skill` call reaches the extracted tool calls is still unverified.
- **Tool status has three values:** `Returned`, `NoResult` and `Threw`. This answers section 12, item 2. A thrown call is recognisable because the transcript extractor now sets a `Threw` flag on the exchange; the fixed text it substitutes for the exception is never used to decide this, so a tool whose real output is the same words records `Returned`. A governance denial and a tool's own reported failure both reach the model as ordinary text, so both record `Returned`. Denials are recorded once per turn, as tool names from the governance trace (narrowed to an identifier shape like every other tool name), and are not paired with calls. `DurationMs` and `OwningSkillId` are not recorded yet.
- **Follow-up:** recording a tool's own reported failure, and pairing denials with calls, needs the admission pipeline's per-call execution reports. Neither is in slice 1.
- **Outcome:** `Succeeded`, `Cancelled`, `ConfigurationError` or `InternalError`. A timeout records `InternalError`, because the turn handler reports a timeout as an internal error.
- **Task gist:** redacted with every redaction category first, then shortened, so a secret cut at the boundary cannot escape a pattern that needs the whole value. A host with no redaction filter stores nothing. A host with no injection scanner, or whose scanner does not really inspect input, marks every record flagged. With prompt-injection detection switched off at startup the host registers a stand-in scanner that reports everything clean; every scanner now says whether it inspects input, and the capture step asks the scanner rather than reading the detection setting, because the setting can be reloaded after the scanner was chosen.
- **Limits:** `TaskGistMaxChars` (1 to 1000) and `RetentionDays` (1 to 365) are checked at startup, and again by the capture step on every turn, because a configuration reloaded while the host runs is never revalidated. A turn with an out-of-range value records nothing and logs a warning. The startup validator rejects an unknown store name even when the feature is off.
- **Retention:** each record carries `ExpiresAt`, `RetentionDays` (default 30) after the turn. This replaces section 5's expiry through `IRetentionPolicyProvider`. The graph store puts it on the node, so the retention sweep deletes the record after that, whether or not it has an owner; the knowledge graph's personal-knowledge sweep alone would never reach an owner-less record. The graph store's search also skips an expired record itself, because with compliance switched off there is no compliance layer to hide it and no sweep. Expired graph nodes not yet swept are still included in an owner's export, as for every node type. The in-memory store drops expired records on every save, search and export.
- **Stores:** a graph store and an in-memory store, registered whether or not the feature is on, matching the work-episode store. An unknown store name fails startup validation even with the feature off, and the store registration also refuses it when the feature is on. The graph store also needs `AI:Rag:GraphRag:ComplianceEnabled`: only the compliance layer's retention sweep deletes expired graph records, so with the feature on, the graph store and compliance off, startup fails. The graph store keeps one index node per tenant per skill: the graph stamps an index node with its first writer's tenant, so a single shared index node per skill would hide every later tenant's evidence. A search therefore sees only the index of the caller's own tenant: a caller in a tenant does not find records saved with no tenant, and a caller with no tenant finds only those. Slice 2's search must start from the right tenant's index. Skill content hashes are looked up during the background write; the skill registry is a singleton, so this is the same registry the turn used. Erasure and export reach graph records through the owner-stamped graph nodes; the in-memory store has its own eraser and exporter.
- **Open for slice 3:** the graph store's search is filtered by the caller's tenant and owner, because the graph's isolation layer applies to every read. A proposer running as one operator would see only that operator's records, which defeats pooling across users. Slice 3 has to design a deliberate, audited read path for proposals; it must not weaken the isolation layer for everyone.
- **Real use only:** a turn is recorded only when its entry point marks it as a real user's (`IAgentTurnRequest.IsUserTurn`, default off). The AgentHub chat, the AG-UI chat and bundle runs mark their turns; evaluation runs, skill-training rollouts and proposals, the test-chat screen, orchestrated tasks, plan steps and the console examples do not, because they share the turn pipeline but are not production use. A new entry point that forgets the mark loses evidence instead of recording practice runs as real ones. The compiler confirmed the five places that build a turn command.
- **Untenanted turns:** with `IncludeUntenantedTurns` on, a record from a turn with no tenant is stored with no tenant, which the graph treats as global (visible from every tenant). That is right for a single-tenant deployment, the case the setting exists for. A multi-tenant deployment should leave it off.
- **Deferred from section 8:** the observability counters and activity tags of 8.3, and the evidence floors, caps and `AllowCrossTenantPooling` setting of 8.1, belong to slices 2 and 3, where something reads the records.

