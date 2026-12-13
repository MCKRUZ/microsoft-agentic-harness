# Presentation.ConsoleUI

An interactive terminal application that demonstrates the Agentic Harness through 23 runnable examples -- from single-agent conversations to multi-agent and Magentic orchestration, RAG and knowledge-graph demos, governance, skills, observability, skill training, and Azure AI Foundry persistent agents. Built with Spectre.Console for rich terminal UI (menus, tables, colored output).

When you run it, you see a selection menu with categorized choices. Pick an example and it runs end to end: the agent examples call your configured AI backend and exercise the full stack (Domain models, Application CQRS handlers, Infrastructure AI services, tool execution), while the subsystem examples run one service in-process. This is the fastest way to verify the harness works without needing a browser.

## Architecture Context

```
┌──────────────────────────────────────────────────────────────────────┐
│  Presentation.ConsoleUI  (Composition Root -- Console Mode)          │
│                                                                      │
│  Program.cs                                                          │
│    services.GetServices(includeHealthChecksUI: false)                │
│    AddConsoleServices(services)   (23 examples + App)                │
│    services.BuildValidatedServiceProvider()                          │
│      (ValidateScopes + ValidateOnBuild)                              │
│    → Start hosted services (skill seeding, MCP connections)          │
│    → OpenSessionAsync: resolve App in one session-wide scope         │
│    → Route to example (--example) or interactive menu                │
│                                                                      │
│  ┌────────────────────────────────────────────────────────────────┐  │
│  │  App.cs (Spectre.Console interactive menu)                     │  │
│  │                                                                │  │
│  │  [Agents]            Research | Orchestrator | Magentic        │  │
│  │                      Persistent | A2A | A2A SRE-to-Workspace   │  │
│  │  [RAG & Retrieval]   RAG Pipeline | Multi-Source               │  │
│  │  [Knowledge Graph]   Memory | Compliance                       │  │
│  │  [Governance &       Response Sanitization | Escalation &      │  │
│  │   Safety]            Approvals | Pipeline Behaviors            │  │
│  │  [Skills & Tools]    Skills Discovery | Tool Converter |       │  │
│  │                      MCP Tools | Sandbox Capabilities          │  │
│  │  [Observability]     Drift | Learnings Log | Budget & Health   │  │
│  │  [Optimization]      Meta-Harness Optimizer | Skill Training   │  │
│  │  [Setup]             User Secrets | Show Configuration         │  │
│  │  Exit                                                          │  │
│  └────────────────────────────────────────────────────────────────┘  │
└──────────────────────────────────────────────────────────────────────┘
                              │
         MediatR dispatch (ExecuteAgentTurnCommand, RunConversationCommand, etc.)
                              │
                              ▼
         Application.Core → Infrastructure.AI → Azure OpenAI / MCP / Tools
```

Unlike AgentHub (which uses `IHost` and ASP.NET Core), ConsoleUI uses a bare `ServiceCollection` + `ServiceProvider`. It manually starts hosted services (skill seeding, etc.) since there's no generic host to do it automatically, and resolves `App` inside one session-wide service scope, because some examples need scoped services and the provider is built with `ValidateScopes`.

## Key Concepts

### The Examples

There are 23 examples, grouped in the menu as shown above; each can also be run directly with `--example <name>` (see [Command-Line Interface](#command-line-interface)). The agent examples (Research, Orchestrator, Magentic, Persistent, A2A) call your configured AI backend; most of the others exercise one subsystem in-process, and Skill Training runs on deterministic stubs.

#### Research Agent (Start Here)

The simplest demonstration. A standalone research agent with tool access runs a conversation: user message in, tool calls executed, synthesized answer back. Shows the basic orchestration loop via `ExecuteAgentTurnCommand`.

```bash
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example research
```

#### Orchestrator Agent (Multi-Agent)

The flagship demo. Sends `RunOrchestratedTaskCommand`: one run of the orchestrator agent, which answers what it can itself and hands self-contained pieces to `research-agent` with the `delegate_task` tool. The run may delegate only to the agents the command lists, and each delegation is shown afterwards with its result.

#### RAG Pipeline Demo

End-to-end Retrieval-Augmented Generation: ingest a document (chunking, embedding), then query it with hybrid retrieval (dense + sparse), reranking, and CRAG evaluation.

#### MCP Tools Discovery

Connects to configured MCP servers, lists their tools, and tests connectivity. Shows `McpConnectionManager` transport setup and graceful degradation.

#### Tool Converter Demo

Resolves `ITool` instances from DI by key, converts each to `AITool` with JSON function-calling schemas, and displays the result. Demonstrates the bridge from keyed DI tools to LLM-visible function definitions.

#### Persistent Agent (Azure AI Foundry)

Creates or looks up a server-side persistent agent with threads that survive across sessions. Demonstrates `ChatClientFactory`'s AI Foundry path.

#### A2A Agent-to-Agent

Displays the local agent's capability card, discovers remote agents via `.well-known/agent.json`, and delegates a task over HTTP. Shows the full Agent-to-Agent discovery-and-delegation protocol.

#### Setup User Secrets

Interactive wizard that configures `dotnet user-secrets` for the harness. You pick from eight categories (AI provider, Azure AI Foundry, the GitHub, Jira, Azure DevOps and Slack connectors, observability, and Azure infrastructure), and it runs `dotnet user-secrets set ... --project src/Content/Presentation/Presentation.ConsoleUI`, a path relative to the repository root, so start the console from the repo root.

#### Meta-Harness Optimizer

An advanced demo that uses an agent to analyze and optimize the harness's own configuration, demonstrating self-referential agent capabilities.

#### Magentic Orchestration

Builds a workflow with a manager agent and two participants, runs it through `IMagenticOrchestrator`, and prints the round and reset counts and the completion reason.

#### A2A SRE-to-Workspace

An SRE agent sends a search-tickets request to a Workspace agent over the harness's A2A surface. Both agents run in the same process; the message envelope has the same shape as the cross-process transport.

#### Multi-Source Retrieval

Runs queries through `IMultiSourceOrchestrator`, from a vector-only query to vector, graph and web sources in parallel (you pick the scenario from a menu), and shows retrieval cost tracking (`IRetrievalCostTracker`).

#### Knowledge Graph Memory

The `IKnowledgeMemory` lifecycle: Remember, Recall, Forget and Improve, with the session cache and feedback-weighted learning.

#### Knowledge Graph Compliance

Provenance stamping, knowledge-scope validation, right-to-erasure (`IErasureOrchestrator`) and retention policies. Cross-tenant isolation of the graph store itself is opt-in (`AppConfig:AI:Rag:GraphRag:MultiTenantIsolation`, default `false`).

#### Response Sanitization

Calls the response sanitizers directly on sample output to show credential redaction, prompt-injection scrubbing and exfiltration-URL detection, and how the composite sanitizer combines their findings.

#### Escalation & Approvals

Multi-approval escalations with AnyOf, AllOf and Quorum strategies: creating an approval, submitting decisions, cancelling, and listing pending escalations.

#### Pipeline Behaviors

Prints a hand-written, illustrative list of MediatR pipeline behaviors (it is not read from the registered pipeline and is incomplete), then calls the response sanitizers directly on sample credential leaks, injection and exfiltration.

#### Skills Discovery & Budget

Lists the discovered skills as metadata, previews the full instructions of two of them, and tracks a context budget (`IContextBudgetTracker`).

#### Sandbox Capabilities

Calls `ICapabilityEnforcer` directly to show capability-based tool permissions and permission-profile resolution, where a deny overrides an allow.

#### Drift Detection

EWMA-based quality drift monitoring: a baseline, normal operation, then degradation through the severity levels None, Warn, Alert and Escalate.

#### Learnings Log

Saves learnings, searches them by category, updates feedback weights, soft-deletes entries, and shows the decay tiers.

#### Budget & Health Tracking

Budget tracking states (Clear, Warning, Critical), session health scoring (Green, Yellow, Red), and agent configuration reporting.

#### Skill Training (SkillOpt)

Runs the skill-training loop end to end with deterministic stubs for `IRolloutRunner` and `IPatchProposer`, so no model is called. It validates `TrainSkillCommand` itself before calling the handler directly.

### Command-Line Interface

```bash
# Interactive menu (default)
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI

# Direct example execution (no menu)
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example research
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example orchestrator
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example rag-pipeline
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example mcp-tools
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example tool-converter
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example persistent-agent
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example a2a
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example setup-secrets
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example optimize
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example knowledge-graph-memory
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example knowledge-graph-compliance
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example governance-sanitization
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example escalation-approvals
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example skills-discovery
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example drift-detection
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example learnings-log
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example observability-budget
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example multi-source-retrieval
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example sandbox-capabilities
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example pipeline-behaviors
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example skill-training
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example magentic
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example a2a-sre-workspace
```

Example names are case-insensitive; an unknown name prints "Unknown example: <name>".

### Configuration Display

The "Show Configuration" menu option renders a formatted table showing current `AppConfig` values: default deployment, AI Foundry endpoint, A2A enabled, MCP server name, MCP server count, logs path, and cache type.

## Project Structure

```
Presentation.ConsoleUI/
├── Common/
│   └── Helpers/
│       └── ConsoleHelper.cs             Spectre.Console utilities (headers, panels, errors)
├── Examples/
│   ├── ResearchAgentExample.cs          Single/multi-turn standalone agent
│   ├── OrchestratorExample.cs           One orchestrator run that delegates to listed agents
│   ├── RagPipelineExample.cs            Document ingestion + hybrid retrieval
│   ├── McpToolsExample.cs              MCP server connectivity + tool listing
│   ├── ToolConverterExample.cs          ITool → AITool conversion pipeline
│   ├── PersistentAgentExample.cs        Azure AI Foundry persistent agents
│   ├── A2AExample.cs                    Agent-to-Agent discovery + delegation
│   ├── SetupSecretsExample.cs           User secrets configuration wizard
│   ├── OptimizeExample.cs               Meta-harness self-optimization
│   ├── MagenticOrchestrationExample.cs  Magentic manager + participants
│   ├── A2ASreToWorkspaceExample.cs      In-process A2A SRE → Workspace call
│   ├── MultiSourceRetrievalExample.cs   Parallel multi-source retrieval + cost
│   ├── KnowledgeGraphMemoryExample.cs   Remember / Recall / Forget / Improve
│   ├── KnowledgeGraphComplianceExample.cs Provenance, erasure, retention
│   ├── GovernanceSanitizationExample.cs Response sanitizers
│   ├── EscalationApprovalsExample.cs    AnyOf / AllOf / Quorum approvals
│   ├── PipelineBehaviorsExample.cs      Illustrative behavior list + sanitizers
│   ├── SkillsDiscoveryExample.cs        Skill metadata + context budget
│   ├── SandboxCapabilitiesExample.cs    Capability enforcement + profiles
│   ├── DriftDetectionExample.cs         EWMA drift severity levels
│   ├── LearningsLogExample.cs           Learnings save / search / decay
│   ├── ObservabilityBudgetExample.cs    Budget states + session health
│   └── SkillTrainingExample.cs          Skill-training loop on stubs
├── App.cs                               Interactive Spectre.Console menu + config viewer
├── Program.cs                           Entry point, DI composition, CLI routing
├── appsettings.json                     Default configuration
└── appsettings.Development.json         Development overrides
```

## Key Types Reference

| Type | Purpose | Entry Point |
|------|---------|-------------|
| `Program` | Composition root, CLI argument parsing, hosted service startup | `Main(args)` |
| `App` | Interactive menu loop with Spectre.Console prompts | `RunAsync()` / `RunExampleAsync(name)` |
| `ResearchAgentExample` | Simplest agent demo | `--example research` |
| `OrchestratorExample` | Multi-agent orchestration | `--example orchestrator` |
| `RagPipelineExample` | RAG ingest + search | `--example rag-pipeline` |
| `McpToolsExample` | MCP server discovery | `--example mcp-tools` |
| `ConsoleHelper` | Rich terminal output (headers, error panels, tables) | All examples |

## Configuration

Uses the same `appsettings.json` structure as AgentHub. Key settings:

```json
{
  "AppConfig": {
    "AI": {
      "AgentFramework": {
        "DefaultDeployment": "gpt-4o",
        "ClientType": "AzureOpenAI",
        "Endpoint": "-- set via user-secrets --",
        "ApiKey": "-- set via user-secrets --"
      },
      "Agents": { "BasePath": "agents" },
      "Skills": { "BasePath": "skills" },
      "McpServers": {
        "Servers": {
          "my-server": { "Type": "Http", "Url": "http://localhost:<port>/<path>" }
        }
      }
    },
    "Logging": { "PipeName": "AgenticHarnessLogs.ConsoleUI" }
  }
}
```

**User Secrets ID:** `agentic-harness-console-ui` (shared with AgentHub)

```bash
# First-time setup
dotnet user-secrets set "AppConfig:AI:AgentFramework:Endpoint" "https://your-endpoint.openai.azure.com/" --id agentic-harness-console-ui
dotnet user-secrets set "AppConfig:AI:AgentFramework:ApiKey" "your-api-key" --id agentic-harness-console-ui
```

## How to Run

```bash
# Prerequisites: .NET 10 SDK, configured user secrets

# Interactive mode
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI

# Direct example
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example research

# Run the setup wizard first if secrets aren't configured
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI -- --example setup-secrets
```

**Output goes to terminal** -- rich Spectre.Console formatting with colors, panels, and tables.

**Logs go to named pipe** -- start LoggerUI in a separate terminal to see detailed structured logs:
```bash
dotnet run --project src/Content/Presentation/Presentation.LoggerUI
```

## Common Tasks

### Adding a New Example

1. Create `Examples/MyNewExample.cs` implementing a `RunAsync()` method
2. Register it in `Program.AddConsoleServices`: `services.AddTransient<MyNewExample>()` (the composition tests check every example is registered and resolves)
3. Inject it into `App.cs` constructor
4. Add menu entry in `MainMenuAsync()` and case in the switch
5. Add CLI routing in `RunExampleAsync()` and `Program.Main()` docs

### Debugging Agent Behavior

1. Run LoggerUI in a second terminal for structured logs
2. Use the Research Agent example -- simplest agent loop with full tracing
3. Check `traces/executions/` folder for execution manifests (JSON trace output)

## Dependencies

**Project References:**
- `Presentation.Common` -- composition root (`GetServices()`)
- `Application.AI.Common`, `Application.Common`, `Application.Core` -- agent factories, CQRS
- `Domain.AI`, `Domain.Common` -- domain models, configuration

**NuGet Packages:**
- `Spectre.Console` -- rich terminal UI (menus, tables, panels, colored markup)
- `Microsoft.Extensions.Configuration.UserSecrets` -- developer secrets

## Testing

**Test project:** `Tests/Presentation.ConsoleUI.Tests`

```bash
dotnet test src/AgenticHarness.slnx --filter "FullyQualifiedName~Presentation.ConsoleUI"
```

**Coverage areas:**
- Composition: the `App` menu and every example are registered and resolve inside the console's session scope
- The shipped `agents` folder holds the agents the examples use
- Skill Training example: validates `TrainSkillCommand` before dispatching to the handler
- Package skew: every cross-assembly call resolves against the version the host loads
