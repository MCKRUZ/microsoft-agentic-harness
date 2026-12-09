# Swapping RAG Providers

Every RAG component is behind an interface and registered via keyed DI. You can swap implementations through configuration alone — no code changes required for pre-built providers, and a single class + DI registration for custom ones.

## Vector Store

**Interface:** `IVectorStore`
**Config key:** `AppConfig.AI.Rag.VectorStore.Provider`

### Built-in providers

| Provider | Config value | NuGet | Use case |
|----------|-------------|-------|----------|
| Azure AI Search | `azure_ai_search` | `Azure.Search.Documents` | Production — managed, scalable |
| FAISS | `faiss` | (in-memory) | Local dev — zero infrastructure |

Config values are the exact lowercase DI keys shown above.

### Switching

```json
{
  "AppConfig": {
    "AI": {
      "Rag": {
        "VectorStore": {
          "Provider": "azure_ai_search",
          "Endpoint": "https://my-search.search.windows.net",
          "ApiKey": "",
          "IndexName": "documents",
          "EmbeddingModel": "text-embedding-3-large",
          "EmbeddingDimensions": 3072
        }
      }
    }
  }
}
```

For local development, use FAISS (the default):

```json
{
  "VectorStore": {
    "Provider": "faiss",
    "IndexName": "local-index",
    "EmbeddingModel": "text-embedding-3-large",
    "EmbeddingDimensions": 3072
  }
}
```

**ApiKey:** Never put API keys in `appsettings.json`. Use `dotnet user-secrets` for dev, Azure Key Vault for production.

### Adding a custom provider

1. Implement `IVectorStore` in `Infrastructure.AI.RAG/Retrieval/`:

```csharp
public class PineconeVectorStore : IVectorStore
{
    public Task IndexAsync(
        IReadOnlyList<DocumentChunk> chunks, string? collectionName = null,
        CancellationToken cancellationToken = default) { ... }
    public Task<IReadOnlyList<RetrievalResult>> SearchAsync(
        ReadOnlyMemory<float> queryEmbedding, int topK, string? collectionName = null,
        CancellationToken cancellationToken = default) { ... }
    public Task<int> DeleteAsync(
        string documentId, string? collectionName = null,
        CancellationToken cancellationToken = default) { ... }
    public Task<int> DeleteFromAllCollectionsAsync(
        string documentId, CancellationToken cancellationToken = default) { ... }
}
```

2. Register it under a keyed name (the default `IVectorStore` resolves the key named by `Provider`):

```csharp
services.AddKeyedSingleton<IVectorStore>("pinecone", (sp, _) =>
    new PineconeVectorStore(sp.GetRequiredService<IOptionsMonitor<AppConfig>>()));
```

3. Set `"Provider": "pinecone"` in config.

## BM25 Store

**Interface:** `IBm25Store`

| Provider | Class | Use case |
|----------|-------|----------|
| Azure AI Search | `AzureAISearchBm25Store` | Production — uses Search full-text |
| SQLite FTS5 | `SqliteFts5Store` | Local dev — file-based, zero setup |

The BM25 store follows the same `VectorStore.Provider` value: `azure_ai_search` uses the Azure AI Search full-text index; any other value (including `faiss` or a custom provider) uses SQLite FTS5.

## Reranker

**Interface:** `IReranker`
**Config key:** `AppConfig.AI.Rag.Reranker.Strategy`

| Strategy | Config value | Description |
|----------|-------------|-------------|
| Azure Semantic | `azure_semantic` | Uses Azure AI Search semantic ranker |
| Cross-Encoder | `cross_encoder` | LLM relevance scoring through `IModelRouter` (operation `reranking`) |
| None | `none` | Identity pass-through (skip reranking) |

```json
{
  "Reranker": {
    "Strategy": "cross_encoder"
  }
}
```

## Chunking Strategy

**Interface:** `IChunkingService`
**Config key:** `AppConfig.AI.Rag.Ingestion.DefaultStrategy`

| Strategy | Config value | Description |
|----------|-------------|-------------|
| Structure-Aware | `structure_aware` (default) | Splits by document structure (headings), preserves breadcrumbs |
| Semantic | `semantic` | Embedding-similarity based splits |
| Fixed Size | `fixed_size` | Token-count windows with overlap |

Override per-document via `IngestDocumentCommand.OverrideStrategy` (a `ChunkingStrategy` enum value).

## Embedding Model

**Interface:** `IEmbeddingGenerator<string, Embedding<float>>` (from `Microsoft.Extensions.AI`)

The embedding deployment is `AI:Embedding:Deployment`, falling back to `VectorStore.EmbeddingModel`; `VectorStore.EmbeddingDimensions` must match the index. The `EmbeddingService` wraps any `IEmbeddingGenerator` with batching, retry, and OTel spans.

The default `IEmbeddingGenerator` is registered by `Infrastructure.AI`, not by the RAG DI. To use a different embedder (e.g., a local ONNX model), register your own `IEmbeddingGenerator<string, Embedding<float>>` after `Infrastructure.AI`'s dependencies are added — the last registration wins.

## Knowledge-Graph Store

**Interface:** `IKnowledgeGraphStore`
**Config key:** `AppConfig.AI.Rag.GraphRag.GraphProvider`

| Provider | Config value | Description |
|----------|-------------|-------------|
| In-memory | `in_memory` | Development (default; `managed_code` is a legacy alias) |
| PostgreSQL | `postgresql` | Persistent store; needs `GraphRag.ConnectionString` |
| Neo4j | `neo4j` | Persistent store; needs `GraphRag.ConnectionString` |

This is not the GraphRAG backend. `IGraphRagService` is the in-house `ManagedCodeGraphRagService`, which keeps its graph in an embedded SQLite file (`graph.db`) through `KuzuGraphBackend`, named for a planned Kuzu integration (`Rag.GraphDatabase`). To replace it, register your own `IGraphRagService` (see [graphrag-setup.md](graphrag-setup.md)).

See [graphrag-setup.md](graphrag-setup.md) for detailed setup instructions.
