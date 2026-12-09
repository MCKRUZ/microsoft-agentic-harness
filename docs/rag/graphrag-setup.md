# GraphRAG Setup Guide

## Overview

GraphRAG handles **global and thematic queries** — questions like "What are the main strategic themes across these documents?" that require synthesizing information from many sources rather than finding a single relevant passage.

The harness implements GraphRAG in-house: `ManagedCodeGraphRagService` (despite the name, no external package) does LLM entity extraction, keeps the graph in an embedded SQLite file (`graph.db`) through `KuzuGraphBackend` (named for a planned Kuzu integration), and runs its own Leiden community detection. No Python service or external process needed.

## How GraphRAG Works

```
Documents ──► Entity Extraction ──► Knowledge Graph ──► Community Detection
                (NER + Relations)     (Nodes + Edges)    (Leiden algorithm)
                                                              │
                                                              ▼
                                                     Community Summaries
                                                              │
                                    ┌─────────────────────────┤
                                    ▼                         ▼
                              Global Search              Local Search
                        (community-level synthesis)  (entity-neighborhood)
```

1. **Entity Extraction:** LLM-based NER extracts entities, relationships, and claims from each document chunk
2. **Graph Construction:** Entities become nodes, relationships become edges
3. **Community Detection:** Hierarchical Leiden algorithm groups related entities into communities at multiple levels
4. **Community Summarization:** LLM generates a summary for each community
5. **Search:**
   - **Global Search:** Queries all community summaries, synthesizes across the full corpus
   - **Local Search:** Starts from matched entities, traverses their neighborhood in the graph

## Configuration

```json
{
  "AppConfig": {
    "AI": {
      "Rag": {
        "GraphDatabase": {
          "Enabled": true,
          "Provider": "kuzu",
          "DataDirectory": "./data/graph"
        },
        "GraphRag": {
          "GraphProvider": "in_memory",
          "ConnectionString": "",
          "CommunityLevel": 2,
          "MaxEntityExtractionTokens": 4096,
          "IndexOnIngest": false
        }
      }
    }
  }
}
```

### Settings

| Setting | Default | Description |
|---------|---------|-------------|
| `GraphDatabase.Enabled` | `true` | Registers the graph backend (`KuzuGraphBackend`) and `IGraphRagService`. When `false`, GraphRAG searches return a "GraphRAG unavailable" context |
| `GraphDatabase.Provider` | `kuzu` | GraphRAG backend; `kuzu` is the only registered value, and it selects the SQLite-backed `KuzuGraphBackend` |
| `GraphDatabase.DataDirectory` | `./data/graph` | Where the SQLite file `graph.db` is stored |
| `GraphRag.Enabled` | `false` | Read only by the `/health/subsystems` report; it does not switch GraphRAG on or off |
| `GraphRag.GraphProvider` | `managed_code` (alias of `in_memory`) | The separate knowledge-graph store (`IKnowledgeGraphStore`): `in_memory`, `postgresql` or `neo4j` |
| `GraphRag.ConnectionString` | `""` | Required when `GraphProvider` is `postgresql` or `neo4j` |
| `GraphRag.CommunityLevel` | `2` | Depth of community hierarchy (1 = coarse, 5 = fine-grained) |
| `GraphRag.MaxEntityExtractionTokens` | `4096` | Max tokens per entity extraction LLM call |
| `GraphRag.IndexOnIngest` | `false` | Build the corpus graph during document ingestion |

## Storage

GraphRAG's graph lives in an embedded SQLite file, `graph.db`, under `Rag.GraphDatabase.DataDirectory` (default `./data/graph`), opened in WAL mode by `KuzuGraphBackend`. The class is named for a planned Kuzu integration; no Kuzu package ships. The graph persists across restarts without an external server, and there is no package to add.

PostgreSQL and Neo4j are options for the separate knowledge-graph store (`IKnowledgeGraphStore`, chosen by `GraphRag.GraphProvider`), not for GraphRAG's own graph. Both need `GraphRag.ConnectionString`; keep it in user-secrets or Key Vault, not `appsettings.json`.

## Query Routing

The `IRagOrchestrator` automatically routes queries to GraphRAG when:

1. Query classification is on (`Rag.QueryTransform.EnableClassification`, default `true`) and `IQueryClassifier` classifies the query as `QueryType.GlobalThematic`
2. `Rag.GraphDatabase.Enabled` is `true` (the default); otherwise the search returns a "GraphRAG unavailable" context instead of failing

You can also force GraphRAG via the `document_search` tool's `search_global` operation.

## Model Tiering

Entity extraction and global search are LLM-intensive operations. They route through the shared `IModelRouter`:

- Entity extraction maps to operation `"graph_entity_extraction"`
- Global search maps to operation `"graph_global_search"`

Map them to a tier in `AppConfig:AI:ModelRouting:OperationOverrides`. Without an override they use `DefaultTier`; with no `Tiers` configured (the shipped state) they run on `AgentFramework.DefaultDeployment`. See [model-tiering.md](model-tiering.md).

## Indexing a Corpus

GraphRAG indexing during ingestion is off by default. Set `GraphRag.IndexOnIngest` to `true` (it requires `GraphDatabase.Enabled` and cannot be combined with `ScopedCollections`); the `IngestDocumentCommandHandler` then calls `IGraphRagService.IndexCorpusAsync()` with the document's chunks.

There is no endpoint or `document_ingest` operation that rebuilds the graph. To rebuild it, re-ingest your documents with `IndexOnIngest` on.

## Adding a Custom GraphRAG Provider

1. Implement `IGraphRagService`
2. Register it as an unkeyed singleton after `AddRagDependencies()`, so it replaces the built-in registration (the last registration wins):

```csharp
services.AddSingleton<IGraphRagService, MyCustomGraphRagService>();
```

There is no `GraphProvider` value for this; `GraphProvider` selects the knowledge-graph store.

The interface requires three methods:
- `IndexCorpusAsync` — extract entities and relationships from chunks, update graph
- `GlobalSearchAsync` — community-level synthesis across the full corpus
- `LocalSearchAsync` — entity-neighborhood retrieval for specific queries
