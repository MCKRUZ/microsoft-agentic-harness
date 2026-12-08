# Infrastructure.AI.RAG

## What This Project Is

Infrastructure.AI.RAG implements a complete RAG (Retrieval-Augmented Generation) pipeline that gives AI agents access to organizational knowledge. When a user asks "What are our Q3 deployment guidelines?", the RAG pipeline finds the relevant documents, extracts the most pertinent passages, validates they actually answer the question, and assembles them into a context package the LLM can use to generate an accurate, cited response -- all without the LLM needing to have been trained on that specific information.

The problem it solves: LLMs have a knowledge cutoff date and no access to private/proprietary information. RAG bridges this gap by retrieving relevant documents at query time and injecting them into the LLM's context. This project implements every stage of that pipeline with production-grade features: multiple chunking strategies, hybrid retrieval (semantic + keyword), multiple reranking options, quality evaluation with refinement loops, and citation tracking.

This project depends on Application.AI.Common (for RAG interfaces and knowledge graph contracts) and Domain.Common (for configuration). It is referenced by Infrastructure.AI (which wraps the orchestrator in a `DocumentSearchTool`) and Presentation hosts that register the DI extensions.

**Analogy:** RAG is a research librarian for the AI agent. Given a question, it searches the library (vector + keyword indices), evaluates whether the found documents actually answer the question (CRAG), fetches related materials (pointer expansion), and prepares a reading package with page references (citations) -- all in milliseconds.

## Architecture Context

```
Application.AI.Common/Interfaces/RAG/
  IRagOrchestrator      IHybridRetriever     IReranker
  IVectorStore          IBm25Store           IChunkingService
  IEmbeddingService     ICragEvaluator       IRagContextAssembler
  IQueryClassifier      IQueryTransformer    IGraphRagService
  IPointerExpander      IFeedbackWeightedScorer
Application.AI.Common/Interfaces/Routing/
  IModelRouter (shared model routing; implemented in Infrastructure.AI/Routing)
       |
       v
+-------------------------------------------------------+
|              Infrastructure.AI.RAG                      |
|                                                        |
|  Orchestration/  <-- Single entry point (SearchAsync)  |
|  Ingestion/      <-- Document parsing + chunking       |
|  Retrieval/      <-- Vector + BM25 + reranking         |
|  QueryTransform/ <-- Classification + transformation   |
|  Evaluation/     <-- CRAG quality control              |
|  Assembly/       <-- Context assembly + citations      |
|  GraphRag/       <-- Knowledge graph integration       |
|  Remote/         <-- Remote memory-hosting stand-ins   |
|  SqlDatabase/    <-- SQL retrieval source              |
|  Sqlite/         <-- Shared SQLite helpers             |
|  WebSearch/      <-- Web search retrieval source       |
+-------------------------------------------------------+
         ^
         |
  services.AddRagDependencies(appConfig);
```

## Key Concepts

### The RAG Pipeline (End to End)

When `IRagOrchestrator.SearchAsync(query)` is called, here is exactly what happens:

```
Step 0: DECIDE how much retrieval (only when AppConfig:AI:ModelRouting:Enabled
  is true; it defaults to false, so every query gets the full pipeline)
  RetrievalDecisionGate picks a path from query complexity (it may skip
  retrieval entirely); that routed path replaces steps 1-2
       |
Step 1: CLASSIFY the query
  LlmQueryClassifier asks the LLM for a QueryType; a fixed map picks the
  RetrievalStrategy (GraphRag for GlobalThematic; every other strategy takes
  the multi-source path by default, or the vector pipeline when
  MultiSource.Enabled is false)
       |
Step 2: TRANSFORM the query (if needed)
  MultiHop/Comparative + EnableRagFusion (default true): RagFusionTransformer
    generates FusionVariantCount (default 3) variants, plus the original
    (variants are retrieved only when EnableFusionRetrieval is true; default false)
  OR low classifier confidence (< 0.7) + EnableHyde (default false):
    HydeTransformer generates a hypothetical answer document
       |
Step 3: RETRIEVE candidates
  Default (MultiSource.Enabled = true): MultiSourceOrchestrator queries every
    source in MultiSource.EnabledSources in parallel: "vector" (HybridRetriever)
    and "graph" (only when GraphDatabase is enabled). This path ignores the
    Step 2 variants and has no Refine retry or web fallback (see below)
  Vector pipeline (MultiSource.Enabled = false): HybridRetriever runs dense
    (vector) and sparse (BM25) searches in parallel, merged via Reciprocal
    Rank Fusion (RRF)
       |
Step 4: RERANK results
  AzureSemanticReranker, CrossEncoderReranker, or NoOpReranker
  Optionally (GraphRag:FeedbackEnabled, default false): FeedbackWeightedScorer
    blends knowledge graph feedback
       |
Step 5: EVALUATE quality (CRAG loop)
  CragEvaluator scores relevance: Accept / Refine / Reject
    (WebFallback / EvaluationUnavailable: see CRAG Evaluation below)
  If "Refine": modify query and retry from Step 3 (max 2 retries);
    once retries run out, assemble the best results with weak chunks filtered
  If "Reject": return empty context with explanation
       |
Step 6: ASSEMBLE context
  RagContextAssembler enforces token budget, expands pointer chunks
  (sibling/parent), and tracks citations
       |
  Return: RagAssembledContext (text + citations + metadata)
```

### Ingestion Subsystem

**What it is:** The pipeline that turns raw documents into indexed, searchable chunks.

**Why it exists:** Documents must be broken into appropriately-sized pieces, enriched with context, embedded as vectors, and stored in searchable indices before retrieval can work.

#### Chunking Strategies (3 options, keyed DI)

| Strategy | Key | How It Works | Best For |
|----------|-----|-------------|----------|
| Structure-Aware | `"structure_aware"` | Splits on Markdown headings, preserves section boundaries | Documentation with clear heading hierarchy |
| Fixed-Size | `"fixed_size"` | Token-window chunking with configurable overlap | Unstructured text, code |
| Semantic | `"semantic"` | Detects topic boundaries using embedding similarity | Long-form content with topic shifts |

The default strategy is configured in `AppConfig.AI.Rag.Ingestion.DefaultStrategy`. `ChunkingStrategyResolver` handles runtime selection.

#### Contextual Enrichment

`ContextualChunkEnricher` implements the Anthropic contextual retrieval pattern: each chunk is enriched with surrounding context (the document title, section heading, and a brief summary of what comes before/after). This dramatically improves retrieval accuracy because the chunk carries its own context.

#### RAPTOR Summarization

`RaptorSummarizer` builds hierarchical summaries: groups of chunks are summarized into higher-level "cluster summaries," which are themselves indexed. This enables retrieval at different abstraction levels -- a query about high-level architecture finds cluster summaries, while a query about a specific API finds leaf chunks.

#### Embedding Service

`EmbeddingService` converts text to vector representations using the registered `IEmbeddingGenerator<string, Embedding<float>>` (Microsoft.Extensions.AI) for the configured embedding model. The LLM-backed stages (classification, query transformation, CRAG, enrichment, RAPTOR, GraphRAG) get their chat client from the shared `IModelRouter` (`Infrastructure.AI/Routing`, configured under `AppConfig:AI:ModelRouting`); no shipped host includes that section, so until you add `Tiers` every routed operation runs on `AgentFramework.DefaultDeployment`.

### Retrieval Subsystem

#### Hybrid Retriever (Dense + Sparse Fusion)

**What it is:** Combines semantic vector search with keyword-based BM25 search using Reciprocal Rank Fusion.

**Why it exists:** Vector search excels at semantic similarity ("similar meaning") but misses exact keywords. BM25 excels at exact term matching but misses semantic relationships. Hybrid retrieval captures both dimensions.

**How RRF works:**
```
For each result appearing in dense or sparse lists:
  fused_score = 1/(k + rank_in_dense) + 1/(k + rank_in_sparse)

Where k=60 (configurable via RrfK). Higher k flattens rank differences.
```

Both searches run concurrently via `Task.WhenAll`. If one fails, the other provides results gracefully.

#### Vector Stores (2 backends, keyed DI)

| Backend | Key | Technology | Best For |
|---------|-----|-----------|----------|
| Azure AI Search | `"azure_ai_search"` | Azure Cognitive Search vector index | Production cloud deployments |
| FAISS | `"faiss"` | Facebook AI Similarity Search (local) | Development, testing, edge deployments |

`"faiss"` is the default, so a host that omits `AppConfig:AI:Rag:VectorStore` runs on in-process stores it actually has. `"azure_ai_search"` (spelled exactly) needs `Endpoint`, and `Endpoint` is refused with `"faiss"`: `RagConfigValidator` stops the host at startup on either half alone (#1012), which would leave the chunks in an index that erasure never reaches while the receipt read `Full`. A provider you register yourself may read `Endpoint`.

#### BM25 Stores (2 backends, keyed DI)

| Backend | Key | Technology | Best For |
|---------|-----|-----------|----------|
| Azure AI Search | `"azure_ai_search"` | Azure Cognitive Search full-text | Production (same index as vector) |
| SQLite FTS5 | `"faiss"` (local fallback) | SQLite full-text search | Local development |

#### Rerankers (3 options, keyed DI)

| Reranker | Key | How It Works | When to Use |
|----------|-----|-------------|-------------|
| Azure Semantic | `"azure_semantic"` | Azure AI Search semantic ranker | Production Azure deployments |
| Cross-Encoder | `"cross_encoder"` | LLM scores query-document relevance | High accuracy, higher latency |
| No-Op | `"none"` | Passthrough (skip reranking) | Low-latency scenarios, testing |

### Query Transform Subsystem

#### Query Classification

`LlmQueryClassifier` asks the LLM to categorize the query as a `QueryType`; a fixed map (`DefaultStrategyMap`) then picks the `RetrievalStrategy`:
- `SimpleLookup`, `Adversarial` -> `HybridVectorBm25` (also the fallback)
- `MultiHop`, `Comparative` -> `MultiQueryFusion`
- `GlobalThematic` -> `GraphRag` (knowledge graph search)

`RetrievalStrategy` also has `RaptorTree`, but the map never selects it. Only `GraphRag` changes the retrieval path. Every other strategy runs the multi-source path when `MultiSource.Enabled` is true (the default; the path also needs `ITaskComplexityClassifier`, which `Infrastructure.AI` registers), otherwise the vector pipeline. Query transformation, the Refine retry loop and web fallback below belong to the vector pipeline only: the multi-source path retrieves for the original query, then reranks, scores with CRAG once, and either rejects, filters weak chunks (Refine or EvaluationUnavailable), or assembles.

#### Query Transformation

Two transformer strategies, chosen by `QueryRouter`:

**RAG Fusion** (`"rag_fusion"`): Used for `MultiHop` and `Comparative` queries when `QueryTransform.EnableRagFusion` is true (the default). Generates `QueryTransform.FusionVariantCount` variations (default 3), returned together with the original query, to increase recall. The orchestrator retrieves for every variant and fuses them with RRF only when `QueryTransform.EnableFusionRetrieval` is true; it defaults to false, so by default only the original query is retrieved. Example: "deployment guidelines" might generate "release process documentation", "production deployment checklist", "CI/CD pipeline requirements".

**HyDE** (`"hyde"` -- Hypothetical Document Embeddings): Generates a hypothetical answer document, embeds it, and uses that embedding for retrieval. Works well when the answer's vocabulary differs significantly from the question's. Used only when no fusion applies, the classifier's confidence is below 0.7, and `QueryTransform.EnableHyde` is true (default false). Note: HyDE returns a single query (the hypothetical document), and `RagOrchestrator` fans out only when it receives more than one, so the HyDE output does not currently reach retrieval.

### CRAG Evaluation (Quality Control)

**What it is:** Corrective RAG -- an LLM-based quality gate that evaluates whether retrieved documents actually answer the question.

**Why it exists:** Retrieval can return semantically similar but irrelevant content. CRAG prevents the agent from generating hallucinated responses based on tangentially-related passages.

**How it works:**
1. `CragEvaluator.EvaluateAsync(query, candidates)` asks the LLM to score relevance.
2. Five possible outcomes (`CorrectionAction`):
   - **Accept** (score >= `Crag.AcceptThreshold`, default 0.7): Results are good, proceed to assembly.
   - **Refine** (score >= `Crag.RefineThreshold`, default 0.4, but below accept): Results are partial, modify query and retry (max 2 times). When the retries run out, the best results are assembled with weak chunks filtered out.
   - **Reject** (score below `Crag.RefineThreshold`): Results are irrelevant, return empty context with explanation.
   - **WebFallback**: replaces Reject when `Crag.AllowWebFallback` is true (default false). Web results are merged in only if the web search retrieval source is registered and listed in `MultiSource.EnabledSources`; otherwise the best local results are assembled with weak chunks filtered.
   - **EvaluationUnavailable**: the evaluation call failed or its response could not be parsed. This is not a relevance judgment; the best results are assembled with weak chunks filtered.
3. Weak chunks are identified by ID for filtering.

### Assembly Subsystem

#### Context Assembler

`RagContextAssembler` takes reranked results and produces the final context:
1. Enforces a token budget (default 4096 tokens) -- stops adding chunks when budget is exceeded.
2. Calls `PointerChunkExpander` to include sibling and parent chunks for additional context.
3. Uses `CitationTracker` to generate source attributions for each included passage.
4. Returns `RagAssembledContext` with assembled text, total tokens, truncation flag, and citations.

#### Pointer Expansion

`PointerChunkExpander` retrieves neighboring chunks (siblings in the same section, parent chunks from higher in the document hierarchy) to provide fuller context around highly-relevant passages.

### GraphRAG Integration

`ManagedCodeGraphRagService` provides an alternative retrieval path that uses the knowledge graph for entity-relationship-based search and community-level summarization. When the query classifier routes to `RetrievalStrategy.GraphRag`, the orchestrator bypasses vector retrieval entirely and delegates to `GlobalSearchAsync`.

## Data Flow (Vector Pipeline)

```
SearchAsync("What are deployment guidelines?")
       |
       v
[LlmQueryClassifier] --> Type: MultiHop -> Strategy: MultiQueryFusion
       |
       v
[RagFusionTransformer] --> original + 3 variants
                           (retrieved only when EnableFusionRetrieval)
       |
       v
[HybridRetriever.RetrieveAsync()]
  |                    |
  v                    v
[VectorStore]      [Bm25Store]
  |                    |
  v                    v
[30 dense results] [30 sparse results]
       |
       v
[Reciprocal Rank Fusion] --> 10 fused results
       |
       v
[AzureSemanticReranker] --> 10 reranked results
       |
       v
[FeedbackWeightedScorer] --> scores adjusted by history (only when FeedbackEnabled)
       |
       v
[CragEvaluator] --> Accept (score: 0.87)
       |
       v
[RagContextAssembler]
  - Token budget: 4096
  - Pointer expansion: siblings + parents
  - Citation tracking
       |
       v
RagAssembledContext {
  AssembledText: "## Deployment Guidelines\n...",
  TotalTokens: 3847,
  WasTruncated: false,
  Citations: [{Source: "deployment-guide.md", Section: "Prerequisites", ...}]
}
```

## Project Structure

```
Infrastructure.AI.RAG/
├── Orchestration/
│   ├── RagOrchestrator.cs             Single entry point coordinating all stages
│   ├── RagOrchestrator.MultiHop.cs    Multi-hop pipeline (partial)
│   ├── RetrievalDecisionGate.cs       Complexity-based retrieval path
│   ├── MultiSourceOrchestrator.cs     Parallel retrieval across sources
│   ├── VectorRetrievalSource.cs       Hybrid retriever as a retrieval source ("vector")
│   ├── GraphRetrievalSource.cs        GraphRAG local search as a retrieval source
│   └── RetrievalCostTracker.cs        Aggregated retrieval cost tracking
├── Ingestion/
│   ├── MarkdownDocumentParser.cs      Document parsing (IDocumentParser)
│   ├── MarkdownStructureExtractor.cs  Heading/section detection
│   ├── StructureAwareChunker.cs       Chunking by document structure
│   ├── FixedSizeChunker.cs            Token-window chunking
│   ├── SemanticChunker.cs             Embedding-based boundary detection
│   ├── ChunkingStrategyResolver.cs    Runtime strategy selection
│   ├── ContextualChunkEnricher.cs     Anthropic contextual retrieval pattern
│   ├── RaptorSummarizer.cs            Hierarchical cluster summaries
│   └── EmbeddingService.cs            Vector embedding generation
├── Retrieval/
│   ├── HybridRetriever.cs             Dense + sparse with RRF
│   ├── AzureAISearchVectorStore.cs    Azure AI Search vector backend
│   ├── FaissVectorStore.cs            FAISS local vector backend
│   ├── AzureAISearchBm25Store.cs      Azure AI Search BM25 backend
│   ├── SqliteFts5Store.cs             SQLite FTS5 local backend
│   ├── VectorStoreFactory.cs          Dynamic provider resolution
│   ├── AzureKnowledgeBaseRetriever.cs Azure AI Search agentic retrieval
│   ├── AzureSearchOwnerErasure.cs     Erase an owner's or document's chunks
│   ├── AzureSearchOwnerExport.cs      Export an owner's chunks
│   ├── IterativeRetriever.cs          Multi-hop retrieval over sub-queries
│   ├── AzureSemanticReranker.cs       Azure semantic reranking
│   ├── CrossEncoderReranker.cs        LLM cross-encoder reranking
│   ├── NoOpReranker.cs                Passthrough (no reranking)
│   └── FeedbackWeightedScorer.cs      Knowledge graph feedback blending
├── QueryTransform/
│   ├── LlmQueryClassifier.cs          Strategy classification via LLM
│   ├── RagFusionTransformer.cs        Multi-query generation
│   ├── HydeTransformer.cs             Hypothetical document generation
│   ├── QueryDecomposer.cs             Sub-query decomposition
│   └── QueryRouter.cs                 Classification + transformation orchestrator
├── Evaluation/
│   ├── CragEvaluator.cs               CRAG quality gate
│   ├── CragResponse.cs                Structured CRAG model response
│   ├── AnswerFaithfulnessEvaluator.cs Answer-vs-context faithfulness check
│   ├── SufficiencyEvaluator.cs        Sub-query sufficiency scoring
│   ├── RetrievalQualityEvaluator.cs   Ragas-inspired retrieval metrics
│   └── QueryTypeRouterProbe.cs        Eval probe for the query-type router
├── Assembly/
│   ├── RagContextAssembler.cs         Token budget + expansion + citations
│   ├── PointerChunkExpander.cs        Sibling/parent chunk retrieval
│   └── CitationTracker.cs             Source attribution tracking
├── GraphRag/
│   ├── ManagedCodeGraphRagService.cs  Knowledge graph retrieval bridge
│   ├── KuzuGraphBackend*.cs           Embedded graph backend (provider "kuzu"; SQLite-backed today)
│   ├── LeidenCommunityDetector*.cs    Community detection
│   ├── CrossSessionMemoryStore*.cs    Cross-session memory cache
│   ├── MemoryDecayService.cs          Memory weight decay + pruning
│   └── MemoryDecayScheduler.cs        Background decay runner
├── Remote/
│   ├── RemoteCrossSessionMemoryStore.cs  Stand-in when remote memory hosting is on
│   └── RemoteMemoryDecayService.cs       Stand-in when remote memory hosting is on
├── SqlDatabase/
│   ├── SqlDatabaseRetrievalSource.cs  Template match first, optional LLM text-to-SQL
│   ├── JsonSqlQueryTemplateStore.cs   SQL templates from JSON
│   ├── SqlQueryTemplateMatcher.cs     LLM template matching
│   ├── TextToSqlGenerator.cs          SELECT-only LLM SQL generation
│   └── SafeSqlQueryExecutor.cs        Read-only, row-limited execution
├── Sqlite/
│   ├── SqliteLockWait.cs              Write-lock waiting inside SQLite
│   └── SqliteSecureDelete.cs          Zero-fill deleted content
├── WebSearch/
│   ├── BingWebSearchProvider.cs       Bing Search API v7 client
│   └── WebSearchRetrievalSource.cs    Web search as a retrieval source
├── DependencyInjection*.cs            15 registration subsections across 5 partial files
└── Infrastructure.AI.RAG.csproj
```

## Key Types Reference

| Type | Purpose | Implements | Lifetime |
|------|---------|-----------|----------|
| **Orchestration** | | | |
| `RagOrchestrator` | Top-level pipeline coordinator | `IRagOrchestrator` | Singleton |
| **Ingestion** | | | |
| `MarkdownDocumentParser` | Document parsing | `IDocumentParser` | Singleton |
| `StructureAwareChunker` | Heading-based chunking | `IChunkingService` (keyed: "structure_aware") | Singleton |
| `FixedSizeChunker` | Token-window chunking | `IChunkingService` (keyed: "fixed_size") | Singleton |
| `SemanticChunker` | Embedding-based chunking | `IChunkingService` (keyed: "semantic") | Singleton |
| `ContextualChunkEnricher` | Chunk context enrichment | `IContextualEnricher` | Singleton |
| `RaptorSummarizer` | Hierarchical summarization | `IRaptorSummarizer` | Singleton |
| `EmbeddingService` | Vector embedding | `IEmbeddingService` | Singleton |
| **Retrieval** | | | |
| `HybridRetriever` | Dense + sparse fusion | `IHybridRetriever` | Singleton |
| `AzureAISearchVectorStore` | Azure vector search | `IVectorStore` (keyed: "azure_ai_search") | Singleton |
| `FaissVectorStore` | Local vector search | `IVectorStore` (keyed: "faiss") | Singleton |
| `AzureAISearchBm25Store` | Azure keyword search | `IBm25Store` (keyed: "azure_ai_search") | Singleton |
| `SqliteFts5Store` | Local keyword search | `IBm25Store` (keyed: "faiss") | Singleton |
| `AzureSemanticReranker` | Azure semantic reranking | `IReranker` (keyed: "azure_semantic") | Singleton |
| `CrossEncoderReranker` | LLM-based reranking | `IReranker` (keyed: "cross_encoder") | Singleton |
| `NoOpReranker` | Passthrough | `IReranker` (keyed: "none") | Singleton |
| `FeedbackWeightedScorer` | Feedback blending | `IFeedbackWeightedScorer` | Singleton |
| **Query Transform** | | | |
| `LlmQueryClassifier` | Strategy classification | `IQueryClassifier` | Singleton |
| `RagFusionTransformer` | Multi-query expansion | `IQueryTransformer` (keyed: "rag_fusion") | Singleton |
| `HydeTransformer` | Hypothetical document | `IQueryTransformer` (keyed: "hyde") | Singleton |
| `QueryRouter` | Classification + transformation | -- | Singleton |
| **Evaluation + Assembly** | | | |
| `CragEvaluator` | Quality evaluation | `ICragEvaluator` | Singleton |
| `PointerChunkExpander` | Chunk neighborhood expansion | `IPointerExpander` | Singleton |
| `RagContextAssembler` | Final context assembly | `IRagContextAssembler` | Singleton |
| **GraphRAG** | | | |
| `ManagedCodeGraphRagService` | Graph-based retrieval | `IGraphRagService` | Singleton |

## Configuration

```jsonc
{
  "AppConfig": {
    "AI": {
      "Rag": {
        "Ingestion": {
          "DefaultStrategy": "structure_aware",    // "structure_aware" | "fixed_size" | "semantic"
          "TargetTokens": 512,                     // Token target per chunk
          "OverlapTokens": 64                      // Overlap tokens between chunks
        },
        "Retrieval": {
          "TopK": 10,                              // Number of results to return
          "RrfK": 60,                              // RRF fusion constant (higher = flatter)
          "EnableHybrid": true                     // false = dense-only retrieval
        },
        "VectorStore": {
          "Provider": "azure_ai_search",           // "faiss" (default) | "azure_ai_search"
          "Endpoint": "https://my-search.search.windows.net", // required with "azure_ai_search", refused with "faiss"
          "ApiKey": "...",
          "IndexName": "rag-index"
        },
        "Reranker": {
          "Strategy": "azure_semantic"             // "azure_semantic" | "cross_encoder" | "none"
        },
        "GraphRag": {
          "GraphProvider": "in_memory",             // Backend for knowledge graph
          "FeedbackEnabled": true,                 // Default false; true enables feedback-weighted scoring
          "FeedbackAlpha": 0.1                     // EMA learning rate
        }
      }
    }
  }
}
```

## Common Tasks

### How to Add a New Vector Store Backend

1. Create a class implementing `IVectorStore` in `Retrieval/`:
```csharp
public sealed class MyVectorStore : IVectorStore
{
    public Task IndexAsync(
        IReadOnlyList<DocumentChunk> chunks,
        string? collectionName, CancellationToken ct) { ... }

    public Task<IReadOnlyList<RetrievalResult>> SearchAsync(
        ReadOnlyMemory<float> queryEmbedding, int topK,
        string? collectionName, CancellationToken ct) { ... }

    public Task<int> DeleteAsync(
        string documentId, string? collectionName, CancellationToken ct) { ... }

    public Task<int> DeleteFromAllCollectionsAsync(
        string documentId, CancellationToken ct) { ... }
}
```

2. Register with keyed DI in `DependencyInjection.cs`:
```csharp
services.AddKeyedSingleton<IVectorStore>("my_backend", (sp, _) =>
    new MyVectorStore(...));
```

3. Set `VectorStore.Provider` to `"my_backend"` in config.

### How to Add a New Chunking Strategy

1. Create a class implementing `IChunkingService` in `Ingestion/`.
2. Register with keyed DI: `services.AddKeyedSingleton<IChunkingService>("my_strategy", ...)`.
3. Set `Ingestion.DefaultStrategy` to `"my_strategy"` in config.

### How to Debug Low Retrieval Quality

1. Check the OTel span `rag.orchestrator.search` for `rag.retrieval.strategy` (which strategy was selected), and its child span `rag.orchestrator.vector_pipeline` for:
   - `rag.retrieval.chunks_returned` -- how many candidates were found
   - `rag.crag.action` -- whether CRAG accepted or rejected
   - `rag.crag.score` -- the relevance score
2. If CRAG keeps rejecting: check that the vector index contains the expected documents.
3. If retrieval returns 0 results: check `EmbeddingService` is configured and the index name matches.
4. Use `RagRetrievalMetrics.Hits` vs `Queries` ratio to track overall hit rate.

## Dependencies

**Project References:**
- `Application.AI.Common` -- All RAG interfaces (15+ types) plus `IKnowledgeGraphStore`, `IProvenanceStamper`, `IFeedbackStore` from knowledge graph

**NuGet Packages:**
- `Azure.Search.Documents` -- Azure AI Search client (vector + BM25 + semantic ranking)
- `Microsoft.Data.Sqlite` -- SQLite FTS5 for local BM25 search
- `Microsoft.Extensions.Logging` -- Structured logging with pipeline stage context
- `Microsoft.Extensions.Options` -- `IOptionsMonitor<AppConfig>` for runtime config

## Testing

- **Test project:** `Infrastructure.AI.RAG.Tests`
- **Run:** `dotnet test --filter "FullyQualifiedName~Infrastructure.AI.RAG.Tests"`
- **Mock guidance:**
  - Mock `IEmbeddingService` to return deterministic vectors
  - Mock `IModelRouter` so `RouteOperationAsync` returns a `ModelRoutingDecision` carrying a mock `IChatClient`
  - Use `FaissVectorStore` and `SqliteFts5Store` as real implementations for integration tests (no external dependencies)
  - Use `NoOpReranker` when testing retrieval logic in isolation
  - Mock `SearchClient` for Azure AI Search tests (the DI creates a placeholder when not configured)
