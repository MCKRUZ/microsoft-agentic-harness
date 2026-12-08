# Infrastructure.AI.MCP

## What This Project Is

Infrastructure.AI.MCP is the MCP (Model Context Protocol) client that allows the agentic harness to consume tools from external MCP servers. MCP is a standard protocol (developed by Anthropic) that lets AI agents discover and invoke tools hosted by separate processes or remote services. This project manages connections to those external servers, discovers their available tools, and makes them available to agents as if they were built-in.

The problem it solves: AI agents are more useful when they can access tools beyond what's compiled into the harness -- code search engines, database query interfaces, deployment pipelines, documentation servers, or any specialist service. Without MCP client support, each integration would require custom code. With MCP, any compliant server is automatically consumable.

This project depends on Application.AI.Common (for `IMcpToolProvider` and `IMcpResourceProvider` interfaces) and uses the `ModelContextProtocol` NuGet package for protocol implementation. It is referenced by Presentation hosts that register the DI extensions.

**Analogy:** If the agent is a developer, the MCP client is like their package manager -- it connects to external registries (MCP servers), discovers what's available, and makes those capabilities usable in the local environment.

## Architecture Context

```
External MCP Servers                Application.AI.Common
  (stdio, HTTP, SSE)                   IMcpToolProvider
       |                               IMcpResourceProvider
       v                                    |
+-----------------------------------------------+
|           Infrastructure.AI.MCP                |
|                                                |
|  McpConnectionManager (lifecycle management)   |
|       |                                        |
|       v                                        |
|  IMcpToolProvider = CachingMcpToolProvider     |
|    -> BehaviorRecordingMcpToolProvider         |
|    -> ScanningMcpToolProvider                  |
|    -> McpToolProvider (tool discovery)         |
|  TraceResourceProvider (trace:// resources)    |
+-----------------------------------------------+
         ^
         |
  services.AddMcpClientDependencies();
```

The connection manager handles three transport types:
- **Stdio:** Spawns a child process and communicates via stdin/stdout (local tools like `npx @tool/server`). Stdio servers owned by an Execution API bundle run inside the harness sandbox instead (`SandboxedStdioClientTransport`)
- **HTTP** and **SSE:** Both build the same `HttpClientTransport` against the configured `Url`, using the MCP SDK's default transport mode; the code does not treat the two values differently

## Key Concepts

### McpConnectionManager

**What it is:** A singleton that manages the complete lifecycle of MCP client connections -- creation, caching, reconnection, and disposal.

**Why it exists:** MCP connections are expensive to establish (process spawn, handshake, capability negotiation). Connections must be reused across multiple tool invocations within a session, and cleaned up when the application shuts down. The manager handles thread-safe lazy initialization and graceful teardown.

**How it works:**
1. On first access for a server name, acquires a per-server semaphore (prevents duplicate connections).
2. Looks up the server definition from `McpServersConfig.Servers[name]`.
3. Creates the appropriate transport (Stdio, HTTP, or SSE) from the definition.
4. Calls `McpClient.CreateAsync()` with configured timeout and client metadata.
5. Caches the connected client in a `ConcurrentDictionary`.
6. Returns the cached client on subsequent calls. The shared caches are keyed by server name only, so every caller in the process shares one session per server; that is safe only because no credential attached to a cached session is per-caller. Adding per-caller MCP credentials means widening the cache key first (see the `McpConnectionManager` entry in the root `CLAUDE.md`).
7. Implements `IAsyncDisposable` to close all connections on shutdown.

**Error handling:** Failed connections throw `McpConnectionException` with the server name and transport type, enabling structured error reporting. Disabled servers are explicitly rejected, and so is a server whose auth type is set but whose credential fields are incomplete.

**Stale connections:** `GetClientAsync` has no health check, so a cached client whose remote has restarted still looks fine. When tool discovery fails on a client that was already obtained, `McpToolProvider` calls `McpConnectionManager.ReconnectAsync`, which evicts the stale client and connects once more.

```csharp
// Internal usage by McpToolProvider:
var client = await _connectionManager.GetClientAsync("filesystem-server", ct);
var tools = await client.ListToolsAsync(ct);
```

### McpToolProvider

**What it is:** The innermost tool provider: it talks to the servers. Consumers resolve `IMcpToolProvider`, which is `CachingMcpToolProvider` wrapping `BehaviorRecordingMcpToolProvider` wrapping `ScanningMcpToolProvider` wrapping this class (see [Key Types Reference](#key-types-reference)).

**Why it exists:** The connection manager deals in raw MCP clients. The tool provider translates MCP's tool list into `AITool` instances that the Microsoft.Extensions.AI framework understands, handles failures gracefully (skipping unavailable servers rather than crashing), and provides convenience methods for multi-server discovery.

**How it works:**
1. `GetToolsAsync(serverName)` -- connects to one server, lists its tools, returns as `IList<AITool>`.
2. `GetAllToolsAsync()` -- connects to ALL configured/enabled servers in parallel, returns a dictionary of server name to tool list. Unavailable servers are logged and skipped.
3. `GetToolByNameAsync(name)` -- searches all servers for a specific tool by name (used for on-demand resolution).
4. `IsServerAvailableAsync(serverName)` -- can we get a client? (It does not use the reconnect path, so a stale cached client still reports available.)

**Observability:** Every tool discovery operation records OpenTelemetry metrics via `McpServerMetrics`:
- `McpServerMetrics.Requests` (counter with server name, operation, status tags)
- `McpServerMetrics.RequestDuration` (histogram of connection + listing time)

```csharp
// Used by the agent orchestration layer:
var allTools = await _mcpToolProvider.GetAllToolsAsync(ct);
// Returns: { "filesystem": [read, write, search], "git": [status, commit, diff] }
```

### TraceResourceProvider

**What it is:** An MCP resource provider that exposes optimization run trace files via `trace://` URIs.

**Why it exists:** The MetaHarness optimization system generates trace files for each run. Exposing them as MCP resources allows external tools (dashboards, analysis scripts) to access trace data through the standard MCP resource protocol, with authentication and path traversal protection.

**How it works:**
- URI scheme: `trace://{optimizationRunId}/{relativePath}`
- Directory layout: `{TraceDirectoryRoot}/optimizations/{runId}/`
- Security: requires JWT authentication, rejects path traversal (`..`), validates symlinks on non-Windows, checks containment within run directory
- Feature-gated: controlled by `MetaHarnessConfig.EnableMcpTraceResources`

## Data Flow

```
Agent orchestration requests MCP tools
       |
       v
[IMcpToolProvider.GetAllToolsAsync()]
       |
       v
[CachingMcpToolProvider] -- already fetched in this request? --> return cached result
       |
       v
[BehaviorRecordingMcpToolProvider] -- records each surviving tool's declared behaviour
       |
       v
[ScanningMcpToolProvider] -- scans each tool definition; withholds any with a finding
       |                     at or above McpToolBlockThreshold (default High)
       v
[McpToolProvider: for each configured server (parallel):]
  |
  v
[McpConnectionManager.GetClientAsync(serverName)]
  |
  v
[Cache hit?] --yes--> Return cached McpClient
  |no
  v
[Create transport (Stdio/HTTP/SSE)]
  |
  v
[McpClient.CreateAsync(transport, options)]
  |
  v
[client.ListToolsAsync()] --> AITool list
       |
       v
[Aggregate all tools from all servers]
       |
       v
[Return Dictionary<serverName, IList<AITool>>]
       |
       v
Agent sees all MCP tools alongside built-in tools
```

## Project Structure

```
Infrastructure.AI.MCP/
├── Services/
│   ├── McpConnectionManager.cs      Connection lifecycle (create, cache, reconnect, dispose)
│   ├── McpToolProvider.cs           Tool discovery and resolution
│   ├── CachingMcpToolProvider.cs    Per-request cache (outermost decorator)
│   ├── BehaviorRecordingMcpToolProvider.cs  Records declared tool behaviour
│   ├── ScanningMcpToolProvider.cs   Screens tool definitions, withholds poisoned ones
│   ├── BundleMcpServerRegistrar.cs  Registers Execution API bundle MCP servers
│   ├── SandboxedStdioClientTransport.cs  Runs bundle stdio servers in the sandbox
│   ├── ScopedSandboxSession.cs
│   └── SlotReleasingSandboxSession.cs
├── Egress/
│   └── BundleMcpEgressAttributionHandler.cs  Attributes bundle MCP egress
├── Resources/
│   └── TraceResourceProvider.cs     trace:// URI resource exposure
├── DependencyInjection.cs           Registers manager, provider, resources
└── Infrastructure.AI.MCP.csproj
```

## Key Types Reference

| Type | Purpose | Implements | Lifetime |
|------|---------|-----------|----------|
| `McpConnectionManager` | Connection lifecycle management | `IAsyncDisposable` | Singleton |
| `CachingMcpToolProvider` | Outermost decorator: caches discovery results within one request | `IMcpToolProvider` (what consumers resolve) | Singleton |
| `BehaviorRecordingMcpToolProvider` | Records each discovered tool's declared behaviour into `IToolBehaviorRegistry` | `IMcpToolProvider` (inner layer) | Singleton |
| `ScanningMcpToolProvider` | Screens discovered tool definitions, withholding poisoned ones | `IMcpToolProvider` (inner layer) | Singleton |
| `McpToolProvider` | Tool discovery across MCP servers | `IMcpToolProvider` (concrete type only, innermost) | Singleton |
| `TraceResourceProvider` | trace:// resource exposure | `IMcpResourceProvider` | Singleton |

## Configuration

MCP servers are defined in `AppConfig.AI.McpServers.Servers`:

```jsonc
{
  "AppConfig": {
    "AI": {
      "McpServers": {
        "Servers": {
          "filesystem": {
            "Enabled": true,
            "Type": "Stdio",                     // Stdio | Http | Sse
            "Command": "npx",                    // Executable to spawn
            "Args": ["@modelcontextprotocol/server-filesystem", "/allowed/path"],
            "WorkingDirectory": null,            // Optional CWD for the process
            "Env": {},                           // Environment variables for the process
            "StartupTimeoutSeconds": 30          // How long to wait for handshake
          },
          "remote-tools": {
            "Enabled": true,
            "Type": "Http",
            "Url": "https://mcp.example.com/mcp",
            "Auth": {
              "Type": "Bearer",                  // None | ApiKey | Bearer | Entra
              "BearerToken": "eyJ...",           // For Bearer auth
              "ApiKey": null,                    // For ApiKey auth
              "ApiKeyHeader": "X-API-Key"        // Header name for ApiKey
            },
            "StartupTimeoutSeconds": 15
          }
        }
      }
    }
  }
}
```

### Auth Options

| Type | Header Used | Config Field |
|------|------------|-------------|
| `None` | (no auth) | -- |
| `Bearer` | `Authorization: Bearer {token}` | `Auth.BearerToken` |
| `ApiKey` | `{ApiKeyHeader}: {value}` | `Auth.ApiKey` + `Auth.ApiKeyHeader` |
| `Entra` | `Authorization: Bearer {token minted by the harness}` | `Auth.Scopes` (required) plus either managed identity (optionally `Auth.ClientId` for a user-assigned identity) or `Auth.TenantId` + `Auth.ClientId` + `Auth.ClientSecret` or `Auth.CertificatePath` |

If the auth type is set but its required fields are missing, the connection fails with `McpConnectionException` rather than connecting without a credential.

## Common Tasks

### How to Add a New MCP Server Connection

Add an entry to `AppConfig.AI.McpServers.Servers` in appsettings.json:

```jsonc
"my-new-server": {
  "Enabled": true,
  "Type": "Stdio",
  "Command": "npx",
  "Args": ["@my-org/mcp-server", "--config", "./server-config.json"],
  "StartupTimeoutSeconds": 30
}
```

No code changes required. The connection manager will discover and connect on first tool request.

### How to Debug MCP Connection Failures

1. Check structured logs for `"Connecting to MCP server '{ServerName}' via {Transport}..."` -- confirms the attempt.
2. If the error is `McpConnectionException`, it includes the server name and transport type.
3. For Stdio servers: verify the command exists in PATH, check the Args, and ensure the process starts within `StartupTimeoutSeconds`.
4. For HTTP servers: verify the URL is reachable, check auth configuration, and look for SSL/TLS errors.
5. Check `McpServerMetrics.Requests` with `status: "error"` tag for connection failure patterns.

### How to Test Without Real MCP Servers

The `McpToolProvider` gracefully returns empty tool lists when servers are unavailable. `McpConnectionManager` is a sealed class, so it cannot be mocked; for unit tests of code that consumes MCP tools, use a fake `IMcpToolProvider`. For integration tests without real servers, set all servers to `"Enabled": false`.

## Dependencies

**Project References:**
- `Application.AI.Common` -- `IMcpToolProvider`, `IMcpResourceProvider`, `McpConnectionException`, `McpServerMetrics`
- `Infrastructure.AI` -- the SSRF guard (`AntiSsrfHandlerFactory`) every HTTP MCP connection is built on, plus egress, identity (Entra credentials), bundle and skill services
- `McpConventions` (telemetry attribute names) lives in `Domain.AI` (`Domain.AI/Telemetry/Conventions/`)

**NuGet Packages:**
- `ModelContextProtocol` -- The official .NET MCP client SDK (transport, protocol, client API)
- `Microsoft.Extensions.Hosting` -- Host lifetime integration for connection disposal
- `Microsoft.Extensions.Options` -- `IOptionsMonitor<AIConfig>` for server configuration
- `Microsoft.Extensions.Logging` -- Structured logging

## Testing

- **Test project:** `Infrastructure.AI.MCP.Tests`
- **Run:** `dotnet test --filter "FullyQualifiedName~Infrastructure.AI.MCP.Tests"`
- **Mock guidance:** `McpConnectionManager` is sealed and cannot be mocked; test consumers against a fake `IMcpToolProvider`. For integration tests, use a simple Stdio MCP server (the `@modelcontextprotocol/server-everything` package provides a test server). The `TraceResourceProvider` can be tested with a temp directory and crafted `McpRequestContext` objects.
