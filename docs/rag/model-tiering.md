# Model Tiering for RAG Cost Optimization

## Overview

The RAG pipeline includes several LLM-intensive operations that can be expensive at scale: contextual enrichment (per-chunk), RAPTOR summarization (recursive), CRAG evaluation (per-query), query classification, and RAG-Fusion variant generation. Not all of these need the most capable model.

RAG does not have its own router. Each of these operations asks the shared `IModelRouter` (`ModelRouter`, in `Infrastructure.AI/Routing`) for a chat client by operation name via `RouteOperationAsync`, using a pattern adapted from [claude-model-switcher](https://github.com/MCKRUZ/claude-model-switcher). Routing is configured under `AppConfig:AI:ModelRouting`, so bulk operations can use cheaper models while quality-critical operations use premium ones.

## How It Works

```
Operation Name         OperationOverrides          Tier          DeploymentName
─────────────────── ─► ──────────────────── ─► ─────────── ─► ───────────────
"raptor_summarization"  → "economy"             economy        "gpt-4o-mini"
"contextual_enrichment" → "economy"             economy        "gpt-4o-mini"
"crag_evaluation"       → "standard"            standard       "gpt-4o"
"query_classification"  → "economy"             economy        "gpt-4o-mini"
"rag_fusion"            → "economy"             economy        "gpt-4o-mini"
(no override)           → DefaultTier           standard       "gpt-4o"
```

1. A RAG component calls `IModelRouter.RouteOperationAsync` with its operation name (e.g., `"raptor_summarization"`)
2. The router looks up the tier name in `AppConfig:AI:ModelRouting:OperationOverrides`
3. It falls back to `DefaultTier` if no override exists, or if the override names a tier that isn't configured
4. It resolves the tier from `Tiers` (`ClientType`, `DeploymentName`, rate limit, cost)
5. It returns a routing decision carrying the chat client for that tier

**No shipped host includes the `AppConfig:AI:ModelRouting` section.** Until you add `Tiers`, every routed operation runs on `AgentFramework.DefaultDeployment` (a warning is logged). The `ModelTiering` block under `AI:Rag` in AgentHub's `appsettings.json` is not bound by anything; move its values into `AppConfig:AI:ModelRouting`.

### RAG operation names

| Operation | Component |
|-----------|-----------|
| `contextual_enrichment` | Contextual chunk enrichment (ingestion) |
| `raptor_summarization` | RAPTOR summaries (ingestion) |
| `query_classification` | Query classifier |
| `rag_fusion` | RAG-Fusion variant generation |
| `hyde_generation` | HyDE hypothetical document |
| `query_decomposition` | Multi-hop query decomposer |
| `crag_evaluation` | CRAG evaluator |
| `sufficiency_evaluation` | Multi-hop sufficiency evaluator |
| `faithfulness_evaluation` | Answer faithfulness evaluator |
| `quality_evaluation` | Retrieval quality evaluator |
| `reranking` | `cross_encoder` reranker (LLM scoring) |
| `graph_entity_extraction` | GraphRAG entity extraction |
| `graph_global_search` | GraphRAG global search |
| `feedback_detection` | Knowledge-graph feedback detector |

## Configuration

```json
{
  "AppConfig": {
    "AI": {
      "ModelRouting": {
        "DefaultTier": "standard",
        "OperationOverrides": {
          "contextual_enrichment": "economy",
          "raptor_summarization": "economy",
          "crag_evaluation": "standard",
          "query_classification": "economy",
          "rag_fusion": "economy"
        },
        "Tiers": [
          {
            "Name": "premium",
            "ClientType": "AzureOpenAI",
            "DeploymentName": "gpt-4o",
            "MaxTokensPerMinute": 30000,
            "EstimatedCostPer1KTokens": 0.01
          },
          {
            "Name": "standard",
            "ClientType": "AzureOpenAI",
            "DeploymentName": "gpt-4o",
            "MaxTokensPerMinute": 60000,
            "EstimatedCostPer1KTokens": 0.01
          },
          {
            "Name": "economy",
            "ClientType": "AzureOpenAI",
            "DeploymentName": "gpt-4o-mini",
            "MaxTokensPerMinute": 200000,
            "EstimatedCostPer1KTokens": 0.0006
          }
        ]
      }
    }
  }
}
```

Each tier also accepts an optional `FallbackChainName`. The section's other settings (`Enabled`, `HeuristicConfidenceThreshold`, `Escalation`, `HeuristicThresholds`, `RetrievalDefaults`) drive per-turn complexity routing of agent turns and the RAG retrieval decision gate, not per-operation routing.

## Tier Definitions

| Tier | Typical Model | Use Case | Cost Impact |
|------|--------------|----------|-------------|
| **Premium** | `gpt-4o` | Final answer generation, complex reasoning | Highest quality, highest cost |
| **Standard** | `gpt-4o` | CRAG evaluation, reranking decisions | Balanced |
| **Economy** | `gpt-4o-mini` | Bulk enrichment, RAPTOR summaries, classification | ~10x cheaper than premium |

## Cost Savings Example

For a corpus of 10,000 document chunks:

| Operation | Without Tiering | With Tiering | Savings |
|-----------|----------------|--------------|---------|
| Contextual enrichment (10K calls) | $15.00 (gpt-4o) | $1.50 (gpt-4o-mini) | 90% |
| RAPTOR summaries (500 clusters) | $2.50 (gpt-4o) | $0.25 (gpt-4o-mini) | 90% |
| Query classification (per query) | $0.003 (gpt-4o) | $0.0003 (gpt-4o-mini) | 90% |
| CRAG evaluation (per query) | $0.005 (gpt-4o) | $0.005 (gpt-4o) | 0% (quality-critical) |

Total ingestion savings: ~90% on bulk operations, with no quality loss on retrieval-time operations.

## Disabling Model Tiering

Leave `Tiers` empty (the shipped state): every routed operation then runs on `AgentFramework.DefaultDeployment`, and a warning is logged. `Enabled` does not switch per-operation routing off. It gates per-turn complexity routing of agent turns, and the RAG retrieval decision gate (when `false`, every query gets the full retrieval pipeline).

## Adding Custom Tiers

Add a new entry to the `Tiers` array and reference it in `OperationOverrides`:

```json
{
  "Tiers": [
    { "Name": "local", "DeploymentName": "phi-3-mini", "MaxTokensPerMinute": 1000000 }
  ],
  "OperationOverrides": {
    "raptor_summarization": "local"
  }
}
```

## Telemetry

The router itself sets no span tags. Some RAG components tag their own spans:

- `rag.model.operation` — the operation name (most LLM and ingestion steps)
- `rag.model.tier` — the tier selected (CRAG evaluation, contextual enrichment, HyDE, query classification, RAG-Fusion)

`rag.model.deployment` is defined in `RagConventions` but nothing records it yet.
