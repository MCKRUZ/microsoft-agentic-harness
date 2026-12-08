# RAG Pipeline — Architecture Overview

## Purpose

A modular, state-of-the-art Retrieval-Augmented Generation pipeline built as a pluggable template for the Microsoft Agentic Harness. Every component is behind an interface, registered via keyed DI, and swappable through configuration alone.

The pipeline has evolved through four phases into a fully autonomous retrieval system:

- **Phase A** — Adaptive complexity routing for cost-aware query handling
- **Phase B** — Multi-hop retrieval with faithfulness evaluation
- **Phase C** — Production graph backends and cross-session memory
- **Phase D** — Full autonomy with multi-source orchestration and quality gates

## Architecture Diagram

```
                         ┌─────────────────────────────────┐
                         │        IRagOrchestrator          │
                         │   (top-level entry point)        │
                         └──────────┬───────────────────────┘
                                    │
              ┌─────────────────────┼─────────────────────┐
              ▼                     ▼                     ▼
   ┌────────────────────┐  ┌──────────────┐   ┌──────────────────┐
   │ Complexity Routing  │  │  Multi-Source │   │   Quality Gates  │
   │ (Phase A)           │  │  Orchestrator │   │   (Phase D)      │
   │                     │  │  (Phase D)    │   │                  │
   │ TaskComplexity      │  │              │   │ RetrievalQuality │
   │ Classifier          │  │ Vector+BM25+ │   │ Evaluator        │
   │ RetrievalDecision   │  │ KnowledgeGraph│   │ CostTracker      │
   │ Gate                │  │ in parallel   │   │                  │
   └─────────┬──────────┘  └──────┬───────┘   └──────────────────┘
             │                     │
             ▼                     ▼
   ┌────────────────────┐  ┌──────────────┐
   │ Query Transform     │  │  GraphRAG    │
   │                     │  │  Service     │
   │ Classifier          │  │  (Phase C)   │
   │ RAG-Fusion          │  │              │
   │ HyDE                │  │ SQLite store │
   │ QueryDecomposer(B)  │  │ (graph.db)   │
   └─────────┬──────────┘  │ Leiden comm.  │
             │              └──────────────┘
             ▼
   ┌────────────────────┐
   │ Retrieval           │
   │                     │
   │ HybridRetriever     │
   │ (Dense + BM25 + RRF)│
   │ IterativeRetriever  │
   │ (Phase B multi-hop) │
   └─────────┬──────────┘
             │
       ┌─────┼─────┐
       ▼     ▼     ▼
   ┌──────┐ ┌───┐ ┌───┐
   │Vector│ │BM25│ │RRF│
   │Store │ │    │ │   │
   └──────┘ └───┘ └───┘
             │
             ▼
   ┌────────────────────┐
   │ Evaluation          │
   │                     │
   │ CragEvaluator       │
   │ SufficiencyEval (B) │
   │ FaithfulnessEval(B) │
   └─────────┬──────────┘
             │
             ▼
   ┌────────────────────┐
   │ Assembly             │
   │                     │
   │ Pointer Expansion   │
   │ Citation Tracking   │
   │ Context Assembly    │
   └─────────────────────┘
```

## Techniques Implemented

| Technique | Source | Component | Phase |
|-----------|--------|-----------|-------|
| **Structure-Aware Chunking** | Proxy-Pointer RAG | `MarkdownStructureExtractor` + `StructureAwareChunker` | Base |
| **Pointer-Based Expansion** | Proxy-Pointer RAG | `PointerChunkExpander` | Base |
| **Contextual Retrieval** | Anthropic (2024) | `ContextualChunkEnricher` | Base |
| **RAG-Fusion** | Multi-query | `RagFusionTransformer` | Base |
| **HyDE** | Hypothetical Document Embeddings | `HydeTransformer` | Base |
| **Hybrid Retrieval** | Dense + Sparse | `HybridRetriever` with RRF | Base |
| **Cross-Encoder Reranking** | BGE/ColBERT | `CrossEncoderReranker` | Base |
| **CRAG** | Corrective RAG | `CragEvaluator` | Base |
| **RAPTOR** | Hierarchical summaries | `RaptorSummarizer` | Base |
| **GraphRAG** | Microsoft (2024) | `ManagedCodeGraphRagService` | Base |
| **Model Tiering** | claude-model-switcher | `IModelRouter` (`ModelRouter`, `Infrastructure.AI/Routing`) | Base |
| **Adaptive Complexity Routing** | Cost-aware classification | `TaskComplexityClassifier` (`ITaskComplexityClassifier`) + `RetrievalDecisionGate` | A |
| **Multi-Hop Retrieval** | Iterative decomposition | `QueryDecomposer` + `IterativeRetriever` | B |
| **Sufficiency Evaluation** | Evidence completeness | `SufficiencyEvaluator` | B |
| **Faithfulness Evaluation** | Hallucination detection | `AnswerFaithfulnessEvaluator` | B |
| **Production Graph Backends** | embedded SQLite (GraphRAG backend, `KuzuGraphBackend`, named for a planned Kuzu integration) · Neo4j / PostgreSQL / in-memory (knowledge-graph store) | `IGraphDatabaseBackend` (`KuzuGraphBackend`) · `IKnowledgeGraphStore` implementations | C |
| **Leiden Community Detection** | Hierarchical clustering | `LeidenCommunityDetector` | C |
| **Cross-Session Memory** | Persistent agent knowledge | `CrossSessionMemoryStore` + `KnowledgeMemoryService` | C |
| **Feedback-Weighted Search** | Quality-informed reranking | `GraphFeedbackStore` + `LlmFeedbackDetector` | C |
| **Multi-Source Orchestration** | Parallel retrieval fusion | `MultiSourceOrchestrator` | D |
| **Retrieval Cost Tracking** | Budget enforcement | `RetrievalCostTracker` | D |
| **Quality Gates** | Per-stage evaluation | `RetrievalQualityEvaluator` | D |

## Layer Placement

```
Domain.AI/RAG/
├── Models/          DocumentChunk, RetrievalResult, QueryClassification,
│                    IterativeRetrievalResult, FaithfulnessEvaluation + more
└── Enums/           ChunkingStrategy, QueryType, RetrievalStrategy + 3 more

Domain.AI/Routing/
├── Models/          TaskComplexityAssessment, ModelTier, ModelRoutingDecision + more
└── Enums/           TaskComplexity, ClassificationSource + more

Domain.AI/Telemetry/Conventions/
└── RagConventions.cs

Domain.AI/KnowledgeGraph/
├── Models/          GraphNode, GraphEdge, GraphTriplet, Community, MemoryRecord,
│                    ProvenanceStamp, ErasureReceipt, FeedbackDetectionResult + more
└── Enums/           MemoryOperation, MemoryAuditAction

Domain.Common/Config/AI/RAG/
└── 20 config POCOs  RagConfig, IngestionConfig, RetrievalConfig,
                     FaithfulnessConfig, CrossSessionMemoryConfig,
                     GraphDatabaseConfig, GraphRagConfig + more

Domain.Common/Config/AI/Routing/
└── ModelRoutingConfig  (AppConfig:AI:ModelRouting — shared model routing)

Application.AI.Common/
├── Interfaces/RAG/  32 interfaces — IVectorStore, IReranker, IRagOrchestrator,
│                    IQueryClassifier, IRetrievalDecisionGate,
│                    IQueryDecomposer, IIterativeRetriever, ISufficiencyEvaluator,
│                    IAnswerFaithfulnessEvaluator, IMultiSourceOrchestrator + more
├── Interfaces/KnowledgeGraph/
│                    22 interfaces — IKnowledgeGraphStore, IGraphDatabaseBackend,
│                    ICrossSessionMemoryStore, IKnowledgeMemory, IFeedbackStore,
│                    IFeedbackDetector, ICommunityDetector, IProvenanceStamper,
│                    IErasureOrchestrator, IMemoryAuditSink + more
├── MediatRBehaviors/ RetrievalAuditBehavior
└── OpenTelemetry/   RagIngestionMetrics, RagRetrievalMetrics

Application.Core/
├── CQRS/RAG/
│   ├── IngestDocument/  Command + Handler + Validator
│   └── SearchDocuments/ Query + Handler + Validator
└── Workflows/
    ├── KnowledgeGraph/  KgIngestionWorkflow, entity extraction, provenance stamping
    ├── Rag/             GraphRagSearchExecutor
    └── Orchestration/   MultiAgentWorkflow, agent executor factory

Infrastructure.AI.RAG/                ← All RAG implementations
├── Ingestion/       Parsers, chunkers, enricher, RAPTOR, embeddings
├── Retrieval/       Vector stores (FAISS, Azure AI Search), BM25 (SQLite FTS5,
│                    Azure AI Search), hybrid retriever, iterative retriever (Phase B)
├── QueryTransform/  Classifier, RAG-Fusion, HyDE, router, QueryDecomposer (Phase B)
├── Evaluation/      CragEvaluator, SufficiencyEvaluator (B), FaithfulnessEvaluator (B)
├── Assembly/        Pointer expander, citation tracker, context assembler
├── GraphRag/        ManagedCodeGraphRagService (in-house), KuzuGraphBackend (SQLite, C), Leiden detector (C),
│                    CrossSessionMemoryStore (C), MemoryDecayService (C)
├── Orchestration/   RagOrchestrator (D), RagOrchestrator.MultiHop (D),
│                    MultiSourceOrchestrator (D), RetrievalDecisionGate (A/D),
│                    RetrievalCostTracker (D), vector + graph retrieval sources
├── WebSearch/       BingWebSearchProvider, WebSearchRetrievalSource
├── SqlDatabase/     Text-to-SQL generator, safe query executor, SQL retrieval source
├── Remote/          Remote cross-session memory store and decay service
└── Sqlite/          SQLite lock-wait and secure-delete helpers

Infrastructure.AI.KnowledgeGraph/     ← Knowledge graph subsystem (Phase C)
├── InMemory/        InMemoryGraphStore (development)
├── Neo4j/           Neo4jGraphStore (production)
├── PostgreSql/      PostgreSqlGraphStore (production)
├── Memory/          InMemorySessionCache, KnowledgeMemoryService
├── Feedback/        GraphFeedbackStore, LlmFeedbackDetector
├── Compliance/      ComplianceAwareGraphStore, RetentionEnforcementService,
│                    DefaultErasureOrchestrator, ConfigRetentionPolicyProvider
├── Provenance/      DefaultProvenanceStamper
├── Scoping/         TenantIsolatedGraphStore, KnowledgeScopeValidator
├── Audit/           StructuredLoggingAuditSink, NoOpAuditSink
├── Learnings/       GraphLearningsStore, InMemoryLearningsStore
└── Skills/          GraphSkillAmendmentProvider, GraphSkillEffectivenessTracker

Infrastructure.AI/Routing/            ← Shared model routing (not RAG-specific)
└── ModelRouter.cs, TaskComplexityClassifier.cs

Infrastructure.AI/Tools/
├── DocumentSearchTool.cs   (keyed DI: "document_search")
└── DocumentIngestTool.cs   (keyed DI: "document_ingest")

Presentation.AgentHub/Controllers/
└── DocumentsController.cs  (POST /api/documents/ingest, /search)
```

## DI Composition

All RAG and knowledge graph services are registered through extension methods in `DependencyInjection.cs`:

```csharp
// Infrastructure.AI.RAG/DependencyInjection.cs
public static IServiceCollection AddRagDependencies(this IServiceCollection services, AppConfig config)
{
    AddRagIngestion(services, config);           // Chunkers, enricher, RAPTOR, embeddings
    AddRagRetrieval(services, config);           // Vector stores, BM25, hybrid retriever
    AddRagQueryTransform(services, config);      // Classifier, RAG-Fusion, HyDE, router
    AddRagEvaluation(services, config);          // CRAG evaluator
    AddRagGraphDatabase(services, config);       // Phase C: Graph backend selection
    AddRagCrossSessionMemory(services, config);  // Phase C: Memory persistence
    AddRagGraphRag(services, config);            // Phase C: GraphRAG + Leiden
    AddRagComplexityRouting(services);           // Phase A: Retrieval decision gate (classifier is in Infrastructure.AI)
    AddRagMultiHop(services, config);            // Phase B: Iterative retriever + decomposer
    AddRagFaithfulness(services, config);        // Phase B: Faithfulness evaluator
    AddRagOrchestration(services, config);       // Phase D: Main orchestrator
    AddRagMultiSource(services, config);         // Phase D: Multi-source parallel retrieval
    AddRagQualityGates(services, config);        // Phase D: Quality evaluation gates
    AddRagWebSearch(services, config);           // Web search retrieval source
    AddRagSqlDatabase(services, config);         // SQL database retrieval source
    return services;
}

// Infrastructure.AI.KnowledgeGraph/DependencyInjection.cs
public static IServiceCollection AddKnowledgeGraphDependencies(this IServiceCollection services, AppConfig config)
{
    // Graph stores, memory, feedback, compliance, provenance, scoping, audit
}
```

## Configuration

RAG behavior is controlled via `AppConfig.AI.Rag` in `appsettings.json`; model routing for RAG's LLM calls lives in the shared `AppConfig.AI.ModelRouting` section:

| Config Section | Purpose | Docs |
|----------------|---------|------|
| `Rag.VectorStore` | Vector store provider, endpoint, embedding model | [swapping-providers.md](swapping-providers.md) |
| `Rag.Ingestion` | Chunking strategy, overlap, contextual enrichment | — |
| `Rag.Reranker` | Reranking strategy (Azure Semantic, Cross-Encoder, None) | [swapping-providers.md](swapping-providers.md) |
| `Rag.Crag` | Accept/refine/reject thresholds for corrective RAG | — |
| `AI.ModelRouting` | Shared model routing: tiers, per-operation overrides, retrieval defaults for complexity routing | [model-tiering.md](model-tiering.md) |
| `Rag.Retrieval` | Result count and retrieval defaults | — |
| `Rag.QueryTransform` | RAG-Fusion, HyDE, automatic query classification | — |
| `Rag.MultiHop` | Multi-hop iterative retrieval | — |
| `Rag.MultiSource` | Multi-source orchestration (fanning out across sources) | — |
| `Rag.QualityGate` | Minimum retrieval-quality thresholds | — |
| `Rag.WebSearch` | Web search retrieval source | — |
| `Rag.SqlDatabase` | SQL database retrieval source (off by default) | — |
| `Rag.AgenticRetrieval` | Optional Azure AI Search agentic-retrieval backend (off by default) | — |
| `Rag.ScopedCollections` | Per-tenant document collections (off by default) | — |
| `Rag.Documents` | Record of when each document was last loaded, optional age limit (off by default) | — |
| `Rag.Faithfulness` | Hallucination detection thresholds, citation requirements | — |
| `Rag.CrossSessionMemory` | Decay rates, retention policies, sync intervals | — |
| `Rag.GraphDatabase` | GraphRAG backend: embedded SQLite file `graph.db` via `KuzuGraphBackend`, named for a planned Kuzu integration (`Provider` `kuzu` only, `DataDirectory`); `Enabled` (default `true`) gates `IGraphRagService` | [graphrag-setup.md](graphrag-setup.md) |
| `Rag.GraphRag` | Knowledge-graph store (`GraphProvider`: `in_memory`/`postgresql`/`neo4j`), community level, index-on-ingest, tenant isolation | [graphrag-setup.md](graphrag-setup.md) |

## Agent Integration

RAG tools are registered as keyed `ITool` singletons:

- **`document_search`** — operations: `search`, `search_global`, `search_with_citations`
- **`document_ingest`** — operation: `ingest`

Skills can declare these tools in their `SKILL.md` frontmatter:

```yaml
allowed-tools: ["document_search"]
```

The agent's orchestration loop invokes the tool via the standard `IToolConverter` → `AITool` bridge. The `IRagOrchestrator` handles the full pipeline:

```
classify (complexity) → route (tier) → transform (decompose/fuse/HyDE)
    → retrieve (single-hop or multi-hop, multi-source)
        → rerank → evaluate (CRAG + sufficiency + faithfulness)
            → expand (pointers) → assemble (citations + budget)
```

## Telemetry

Pipeline stages emit OpenTelemetry spans and metrics named by constants in `RagConventions.cs` (`Domain.AI/Telemetry/Conventions`). Metrics recorded today:

| Metric | Description |
|--------|-------------|
| `rag.ingest.chunks_produced` | Chunks generated per ingested document |
| `rag.ingest.tokens_embedded` | Tokens sent to the embedding model |
| `rag.ingestion.documents` / `rag.ingestion.duration` | Documents ingested, ingestion duration |
| `rag.retrieval.queries` | Retrieval queries handled by the orchestrator |
| `rag.retrieval.duration` | Retrieval duration histogram |
| `rag.retrieval.chunks_returned` / `rag.retrieval.hits` | Chunks returned, queries that found results |
| `rag.ingest.errors` / `rag.retrieval.errors` | Ingestion and search failures |

Span attributes include `rag.crag.action` and `rag.crag.score` (the CRAG verdict), `rag.model.operation`, and `rag.model.tier` on the components that record their routed tier. `RagConventions` also defines metric names that nothing records yet (cost such as `rag.cost.per_execution`, `rag.quality.*`, `rag.grounding.score`, `rag.multi_source.*`, `rag.crag.evaluations`); wire them before charting them.

No shipped Grafana dashboard charts RAG metrics yet; build panels from the names above.
