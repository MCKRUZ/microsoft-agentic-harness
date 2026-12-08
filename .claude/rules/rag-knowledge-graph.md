---
paths: src/Content/**/Infrastructure.AI.RAG/**/*.cs, src/Content/**/Infrastructure.AI.KnowledgeGraph/**/*.cs, src/Content/**/Governance/**/*.cs, src/Content/**/SkillTraining/**/*.cs
---
# RAG & Knowledge Architecture

The harness includes a full RAG pipeline (`Infrastructure.AI.RAG`) and a production knowledge graph layer (`Infrastructure.AI.KnowledgeGraph`) inspired by [Cognee](https://github.com/topoteretes/cognee).

## RAG Capabilities
- **Ingestion**: 3 chunking strategies (structure-aware, fixed-size, semantic), contextual enrichment (Anthropic pattern), RAPTOR hierarchical summarization
- **Retrieval**: Hybrid dense+sparse via Reciprocal Rank Fusion, query transformation (RAG Fusion, HyDE), query classification/routing
- **Quality**: CRAG evaluation with refinement loops, configurable accept/refine/reject thresholds
- **Assembly**: Token budget enforcement, pointer expansion (sibling/parent), citation tracking
- **Reranking**: Azure Semantic, Cross-Encoder, NoOp (strategy-keyed DI)
- **Stores**: Azure AI Search + FAISS (vector), Azure AI Search + SQLite FTS5 (BM25)
- **Retrieval Decision Gate**: `RetrievalDecisionGate` + `TaskComplexityClassifier` choose a lighter or full pipeline per query, only when `AppConfig:AI:ModelRouting:Enabled` is true; otherwise every query gets the full pipeline
- **Multi-Hop** (Phase B): Query decomposition, iterative retrieval with sufficiency evaluation, answer faithfulness evaluation for hallucination detection
- **Full Autonomy** (Phase D): Multi-source parallel orchestration (vector + BM25 + graph), retrieval cost tracking, quality gates at each pipeline stage

## Knowledge Graph (Implemented — from Cognee analysis)
1. **Production Graph Backend** — Neo4j, PostgreSQL and in-memory graph stores behind `IKnowledgeGraphStore`; GraphRAG keeps its graph in `KuzuGraphBackend`, an `IGraphDatabaseBackend` that is SQLite today despite the name (provider `kuzu`, the only one registered). Entity extraction, Leiden community detection (`LeidenCommunityDetector`)
2. **Feedback-Weighted Search** — `GraphFeedbackStore` + `LlmFeedbackDetector` track retrieval quality on graph nodes/edges. Future retrievals blend semantic relevance with historical feedback weights
3. **Cross-Session Knowledge Persistence** — `Remember()`/`Recall()`/`Forget()`/`Improve()` via `IKnowledgeMemory`. `InMemorySessionCache` (scoped) holds session reads; a search finds no production caller of its `FlushToGraphAsync`. `MemoryDecayService` applies one `DecayRate` (default 0.05) and prunes below `PruneThreshold` (default 0.01)
4. **Entity-Level Provenance** — `DefaultProvenanceStamper` stamps every node/edge with source pipeline, task, and timestamp. `ComplianceAwareGraphStore` stamps and filters expiry; `RetentionEnforcementService` removes expired nodes and personal knowledge past `PersonalKnowledgeRetention` through `IErasureOrchestrator.ExpireNodesAsync`, which never purges the source document (erasure does). `DefaultErasureOrchestrator` erases a person's graph data as one step of right-to-erasure, which `PersonalDataErasureCoordinator` runs across every `IPersonalDataEraser` store and reports as an `ErasureReceipt` with a line per store (stores that cannot be searched per person are listed via `AddRetainedPersonalData`)
5. **Multi-Tenant Knowledge Isolation** — `TenantIsolatedGraphStore` enforces per-record boundaries by **tenant AND owner** via `IKnowledgeScopeValidator`: a record is visible only when its tenant matches (or is global/null) and its owner matches (or is shared-in-tenant/null). Identity is captured at the entry point (`KnowledgeScopeMiddleware`/`KnowledgeScopeHubFilter`) and flows ambiently (`AsyncLocal`) into child scopes + post-turn background writes; `ComplianceAwareGraphStore` stamps `TenantId` on write (owner stays writer-authoritative). Memory is scope-namespaced (`memory:{tenant}:{user}:{key}`). Enforced across **all three backends** — in-memory, Neo4j, and PostgreSQL all persist and filter `OwnerId`/`TenantId` (Postgres self-initializes its schema)

## Governance Subsystems
- **Drift Detection**: EWMA-based quality monitoring against baselines, three severity levels, DriftEscalationBridge
- **Learnings**: CQRS-based knowledge capture with exponential decay, scheduled pruning, drift integration
- **Escalation**: Multi-approval workflows (AllOf/AnyOf/Quorum), JSONL audit, AG-UI notifications
- **Autonomy Tiers**: Restricted/Supervised/Autonomous, enforced by `IToolInvocationGovernor` (armed on bundle runs, or when `EnforceToolInvocation` is true); response sanitization runs in the tool admission pipeline
- **Resilience**: Polly circuit breakers, provider fallback chains, health state tracking

## Skill Training (SkillOpt port)
Single-skill-document optimizer modeled on [microsoft/SkillOpt](https://github.com/microsoft/SkillOpt). 6-stage loop (rollout → reflect → aggregate → select → apply → gate) in `Application.AI.Common/CQRS/SkillTraining/TrainSkill/`. Bounded `Edit{Op,Target,Content}` operations (Append/InsertAfter/Replace/Delete) against the SKILL.md, validated by a gate that uses Hard/Soft/Mixed metric projection and strict-greater accept semantics. Epoch boundary runs SlowUpdate (paired longitudinal forgetting detection) and MetaSkillUpdate (cross-epoch strategy memory via `IKnowledgeMemory`). Pure components (`PatchApplier`, `GateEvaluator`, `PatchAggregator`, `TopKEditSelector`, 3 LR schedulers) are stateless. `IPatchProposer` + `IRolloutRunner` are registered in Application as `NotConfigured*` fail-fast placeholders, which Infrastructure replaces with `AgenticPatchProposer` (a governed agent session over on-disk evidence) and `GovernedRolloutRunner` (real agent turns over an eval dataset). The starting skill is scored on validation before step 1, so a candidate must beat it; validation draws stay fixed for the run while training draws change each step.

### Skill Training standing rules (Incident Ledger, onboarding chapter 19)
- To remove text in a `Patch`, use the `Delete` op; `PatchApplier` rejects `Replace` with empty `Content` as a failed edit, and `Delete` keeps the intent in the audit trail (INC-13)
- Skill-training handlers return stable scrubbed codes (`skill_training.*`) in `Result.Fail`, never raw exception text, and log the full exception through structured logging; HTTP-backed proposers can leak SAS tokens in exception messages (INC-14)
- Never persist projected gate scores across checkpoint reloads: the float→text→float round trip can flip Accept/Reject by 1 ULP; re-project on each call via `IGateEvaluator.SelectGateScore` (INC-15)
- `NotConfiguredPatchProposer` / `NotConfiguredRolloutRunner` throw on first use; a consumer that runs `TrainSkillCommand` without registering real implementations gets an `InvalidOperationException` at runtime, not a silent no-op (INC-16)
