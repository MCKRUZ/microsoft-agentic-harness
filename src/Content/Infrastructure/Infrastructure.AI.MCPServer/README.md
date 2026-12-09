# Infrastructure.AI.MCPServer

## What This Project Is

Infrastructure.AI.MCPServer is a standalone ASP.NET Core web application that exposes the harness's capabilities to the outside world via the MCP (Model Context Protocol). While Infrastructure.AI.MCP is the client (consuming external tools), this project is the server (providing tools to external consumers). External agents, desktop assistants, IDEs, automation pipelines, and other MCP-compliant clients can connect and use the harness's skill catalog, tools, prompts, and resources through the standardized MCP protocol.

The problem it solves: the harness contains valuable capabilities (skills, tools, knowledge) that should be accessible to any MCP-compatible system. Without a server, these capabilities are locked inside the harness process. The MCP server makes the harness a first-class participant in the broader MCP ecosystem.

This is a web application project (Microsoft.NET.Sdk.Web) that runs as its own process; no Presentation host embeds it. It depends on Application.AI.Common and Application.Common (for interfaces), Domain.Common (for configuration), Infrastructure.AI (for skill registry and tool implementations), Infrastructure.AI.Governance (`AddGovernance`, which supplies the `IMcpSecurityScanner` the skill parser needs) and Infrastructure.Common (`SecurityHeadersMiddleware`).

**Analogy:** If Infrastructure.AI.MCP is a web browser (consuming content from servers), this project is the web server (serving content to browsers). Together they make the harness both a consumer and provider of MCP capabilities.

## Architecture Context

```
External MCP Clients
  (Claude Desktop, VS Code, other agents)
       |
       | HTTP + MCP Protocol (JSON-RPC over streamable HTTP)
       v
+-----------------------------------------------+
|       Infrastructure.AI.MCPServer              |
|                                                |
|  ASP.NET Core Pipeline:                        |
|    Security headers, HSTS, HTTPS redirect      |
|    Authentication (ApiKey / Bearer / Entra)    |
|    Authorization                               |
|    Rate Limiting (fixed window)                |
|    MCP Endpoint (root "/")                     |
|                                                |
|  Tools:                                        |
|    SkillTools (list_skills, get_skill,          |
|               find_skills_by_tag)              |
|    + tools loaded from configured assemblies   |
|                                                |
|  Extensions:                                   |
|    McpServerExtensions (server setup)          |
|    McpServerBuilderExtensions (assembly scan)  |
+-----------------------------------------------+
         |
         v
  Infrastructure.AI (SkillMetadataRegistry)
  Application.AI.Common (interfaces)
```

## Key Concepts

### The MCP Server Application

**What it is:** A minimal ASP.NET Core WebAPI that hosts the MCP protocol endpoint.

**Why it exists:** MCP requires an HTTP server that speaks the MCP JSON-RPC protocol. This project provides that server with enterprise features: fail-closed authentication (API key, static Bearer token, or Entra ID JWT), rate limiting, and extensible tool/prompt/resource loading.

**How the startup works (Program.cs):**
1. Turn on DI scope validation (`ValidateScopes` and `ValidateOnBuild`, in every environment) and bind `AppConfig` from configuration.
2. Register MCP server services with HTTP transport (stateless).
3. Configure authentication **fail-closed**: ApiKey, static Bearer token, or Entra ID (JWT). If no scheme is properly configured and `Auth.AllowAnonymous` is not explicitly `true`, the host throws at startup — in every environment, including Development.
4. Register the skill catalog (`AddSkillDiscovery`, which provides `SkillMetadataRegistry`) for tool queries, the Azure SDK log bridge (`AddAzureIdentityDiagnostics`), and governance (`AddGovernance`, which registers the `IMcpSecurityScanner` that `SkillMetadataParser` uses to screen skill manifests).
5. Add rate limiting (policy `mcp`: 100 requests/minute, shared **globally** across all clients — a single fixed-window partition, not per-client).
6. Build the pipeline: Security headers (`SecurityHeadersMiddleware`) -> HSTS (outside Development only) -> HTTPS redirection -> Authentication -> Authorization -> Rate Limiter -> MCP endpoint.
7. Map the MCP endpoint at the root with auth + rate limiting required (or a deliberate `.AllowAnonymous()` when the opt-in is set).

```csharp
var mcpEndpoints = app.MapMcp().RequireRateLimiting("mcp");
if (appConfig.AI.MCP.Auth.AllowAnonymous)
    mcpEndpoints.AllowAnonymous();
else
    mcpEndpoints.RequireAuthorization();
```

### SkillTools (Built-in MCP Tools)

**What it is:** A set of MCP tools that expose the harness's skill catalog to external clients.

**Why it exists:** External agents connecting via MCP need to discover what skills this harness offers. These tools provide a searchable, filterable interface to the skill metadata.

**Three tools exposed:**

| Tool | Purpose | Parameters |
|------|---------|-----------|
| `list_skills` | List all skills, optionally filtered by category | `category?` (string) |
| `get_skill` | Get full details + instructions for one skill | `skillId` (string) |
| `find_skills_by_tag` | Search skills by tags | `tags` (comma-separated string) |

**Example interaction from an external MCP client:**
```json
// Request: list_skills
{"category": "research"}

// Response:
[
  {"id": "research-agent", "name": "research-agent", "description": "...", "category": "research", "tags": ["research", "file-analysis", "standalone"], "version": "1.2.0"}
]

// Request: get_skill
{"skillId": "research-agent"}

// Response:
{"id": "research-agent", ..., "version": "1.2.0", "allowedTools": ["file_system", "tool_result_fetch"], "instructions": "You are a research agent specialized in..."}
```

### Assembly-Based Tool Loading

**What it is:** A mechanism to discover and load MCP tools, prompts, and resources from external assemblies at startup.

**Why it exists:** The MCP server should be extensible without modifying its source code. By configuring assembly names in `McpConfig.ScanAssemblies`, new tools can be added by dropping a DLL and updating config.

**How it works:**
- `McpServerBuilderExtensions` provides three extension methods: `LoadToolsFromAssemblies()`, `LoadPromptsFromAssemblies()`, `LoadResourcesFromAssemblies()`.
- Each loads assemblies by name via `Assembly.Load()` and registers any types decorated with `[McpServerToolType]`, `[McpServerPromptType]`, or `[McpServerResourceType]`.
- The built-in assembly (containing `SkillTools`) is always loaded first.

### Authentication (fail-closed)

**What it is:** Mandatory authentication on every MCP endpoint, supporting three schemes — API key header, static Bearer token, and Entra ID JWT — with a fail-closed startup contract.

**Why it exists:** MCP servers must never silently end up open. If authentication is absent or misconfigured, the host refuses to start with a clear error instead of booting anonymous. The environment name is never an implicit bypass.

**How it works:**
- `Auth.Type == ApiKey`: inbound requests must present the shared key in the configured header (default `X-API-Key`). Compared in constant time.
- `Auth.Type == Bearer`: inbound requests must present the shared token as `Authorization: Bearer {token}`. Compared in constant time.
- `Auth.Type == Entra`: JWT Bearer validation —
  - Authority: `https://login.microsoftonline.com/{TenantId}/v2.0`
  - Audience: `api://{ClientId}`
  - Token validation: issuer, audience, lifetime, signing key, zero clock skew
- `Auth.Type == None` and `Auth.AllowAnonymous == false` (the default): the host **throws at startup** in every environment.
- `Auth.Type == None` and `Auth.AllowAnonymous == true`: the explicit local-development opt-in. The server serves anonymously and logs a prominent warning at startup. Outside the Development environment it **refuses to start** unless `Auth.AllowAnonymousOutsideDevelopment == true` is also set, and then logs the choice at Critical on every start (`UnauthenticatedModeStartupGuard`, #904). Combining `AllowAnonymous=true` with a configured type is rejected as contradictory.
- A configured type missing its credential material (e.g. `ApiKey` with no key, `Entra` with no `TenantId`) also fails at startup.
- When authentication is configured, a fallback authorization policy (`RequireAuthenticatedUser`) covers any endpoint mapped without explicit authorization metadata, and a per-tool-call gate (`McpToolAuthorizationFilter`) re-checks the principal at the dispatch layer as defense-in-depth.

### Rate Limiting

**What it is:** A fixed-window rate limiter that caps MCP requests at 100 per minute.

**Why it exists:** MCP tools can trigger expensive operations (LLM calls, database queries). Rate limiting prevents abuse and protects downstream resources.

**Scope — global, not per-client:** the limiter is registered with a **constant partition key** (`RateLimitPartition.GetFixedWindowLimiter("mcp", ...)` in `Program.cs`), so every inbound request maps to the *same* partition. The 100 req/min budget is therefore shared across all callers, not allocated per authenticated client or per IP. One busy client can exhaust the window for everyone. If you need per-client fairness, replace the constant key with a per-caller partition key (e.g. derived from the authenticated principal or an `X-Forwarded-For` value). Note this differs from the AgentHub SignalR limiter, which *is* partitioned per user id.

### Protocol versions and session mode

**Session mode:** `McpServerExtensions` sets the HTTP transport to `HttpServerSessionMode.Stateless` on purpose rather than inheriting the library default, so an SDK upgrade cannot change it silently. Stateless serves 2026-07-28 clients, which send no `initialize` and no `Mcp-Session-Id`, and still answers a 2025-11-25 client's `initialize` on each request. It keeps no per-client session in memory and needs no session affinity, so the server scales out behind a plain load balancer. `Stateful` refuses 2026-07-28 requests. `StatefulForInitializeClients` also serves both revisions, but keeps per-client sessions in memory.

**Tested protocol versions:** 2026-07-28 (a tool call with no handshake) and 2025-11-25 (`initialize`, then `tools/list`). `McpServerProtocolVersionTests` pins both.

**Intentionally not supported:**
- **Resource subscriptions.** Nothing sends `notifications/resources/updated`, and a stateless server has no session to send one on. `resources.subscribe` is not advertised, and `resources/subscribe` and `resources/unsubscribe` fail with JSON-RPC `-32601` (method not found). `resources/list` and `resources/read` are still served; with no resource assembly configured, the list is empty.
- **Client-set log level.** The harness registers no `logging/setLevel` handler of its own. Log verbosity is server configuration (ILogger and OpenTelemetry). 2026-07-28 requests for `logging/setLevel` are refused with `-32601`. The `logging` capability stays advertised: ModelContextProtocol 2.2.0 always sets it and installs its own `logging/setLevel` handler for older revisions. The 2026-07-28 spec deprecates the capability rather than removing it, so advertising it is still valid.

## Data Flow

```
External MCP Client (e.g., Claude Desktop)
       |
       | POST / (JSON-RPC request)
       v
[ASP.NET Core Pipeline]
  1. Authentication (ApiKey / Bearer / Entra, per Auth.Type)
  2. Authorization (authenticated user required; re-checked
     per tool call by McpToolAuthorizationFilter)
  3. Rate Limiter (100 req/min check)
       |
       v
[MCP Protocol Handler]
  - tools/list --> enumerate all registered tool types
  - tools/call --> dispatch to tool method (e.g., SkillTools.ListSkills)
  - resources/list --> enumerate resource providers
  - resources/read --> read specific resource content
  - prompts/list --> enumerate prompt types
       |
       v
[Tool Implementation (e.g., SkillTools)]
  - Resolves ISkillMetadataRegistry from DI
  - Queries skill catalog
  - Returns JSON response
       |
       v
[JSON-RPC response back to client]
```

## Project Structure

```
Infrastructure.AI.MCPServer/
├── Authentication/
│   ├── McpSharedKeyAuthenticationDefaults.cs   Scheme name constants (ApiKey / shared Bearer)
│   ├── McpSharedKeyAuthenticationOptions.cs    Header, prefix, expected credential + validation
│   ├── McpSharedKeyAuthenticationHandler.cs    Constant-time shared-secret authentication
├── Authorization/
│   └── McpToolAuthorizationFilter.cs   Per-tool-call gate (defense-in-depth)
├── Extensions/
│   ├── McpServerExtensions.cs          Server setup, session mode, fail-closed auth, tool-call gate
│   └── McpServerBuilderExtensions.cs   Assembly scanning for tools/prompts/resources
├── Tools/
│   └── SkillTools.cs                   list_skills, get_skill, find_skills_by_tag
├── Program.cs                          Entry point (WebApplication builder + pipeline)
├── appsettings.json                    Server configuration
├── appsettings.Development.json        Dev overrides
└── Infrastructure.AI.MCPServer.csproj  SDK.Web project file
```

## Key Types Reference

| Type | Purpose | Lifetime |
|------|---------|----------|
| `Program` | Application entry point and pipeline setup | -- |
| `SkillTools` | MCP tools for skill catalog queries | Transient (per-request) |
| `McpServerExtensions` | Server registration, session mode, auth, tool-call gate | -- (static) |
| `McpServerBuilderExtensions` | Assembly scanning helpers | -- (static) |

## Configuration

```jsonc
{
  "AppConfig": {
    "AI": {
      "MCP": {
        "ServerName": "agentic-harness",           // Reported in MCP handshake
        "ServerVersion": "1.0.0",                  // Server version
        "ServerInstructions": "Agentic harness MCP server — provides tools, prompts, and resources for AI agents.",
        "InitializationTimeout": "00:01:00",       // Handshake timeout
        "ScanAssemblies": [                        // Additional assemblies to load tools from
          "MyCustomTools.Assembly"
        ],
        "Auth": {
          "Type": "Entra",                         // None | ApiKey | Bearer | Entra
          "AllowAnonymous": false,                 // Explicit dev-only opt-in; default false (fail-closed)
          "TenantId": "xxxxxxxx-xxxx-...",         // Entra: Azure AD tenant
          "ClientId": "yyyyyyyy-yyyy-...",         // Entra: app registration client ID
          "ApiKeyHeader": "X-API-Key"              // ApiKey: header name (key itself via User Secrets/Key Vault)
          // "ApiKey" / "BearerToken": supply via User Secrets or Key Vault — never appsettings.json
        }
      }
    }
  }
}
```

### Security Configuration

| Setting | Purpose | Recommendation |
|---------|---------|---------------|
| `Auth.Type` | Selects the enforcement scheme (`ApiKey`, `Bearer`, `Entra`) | `Entra` in production; `None` refuses to start unless `AllowAnonymous=true` |
| `Auth.AllowAnonymous` | Explicit opt-in to serve without authentication | Never in production; logs a prominent startup warning while on |
| `Auth.AllowAnonymousOutsideDevelopment` | Allows `AllowAnonymous` outside the Development environment | Leave off; without it a non-Development host refuses to start in anonymous mode |
| `Auth.ApiKey` / `Auth.BearerToken` | Shared credential inbound requests must present | User Secrets or Key Vault only |
| `Auth.ApiKeyHeader` | Header carrying the API key | Default `X-API-Key` |
| `Auth.TenantId` | Entra tenant for token validation | Your organization's tenant |
| `Auth.ClientId` | App registration for audience validation | Dedicated app registration |
| Rate limit | 100 requests per minute, global (single shared partition — not per-client) | Tune based on expected load; re-key the partition for per-client fairness |

## Common Tasks

### How to Add a New MCP Tool

1. Create a class decorated with `[McpServerToolType]`:
```csharp
[McpServerToolType]
public sealed class MyTools(IMyService service)
{
    [McpServerTool(Name = "my_tool_name")]
    [Description("What this tool does and when to use it.")]
    public string DoSomething(
        [Description("Parameter description for LLM.")]
        string input)
    {
        var result = service.Process(input);
        return JsonSerializer.Serialize(result);
    }
}
```

2. If in the same assembly: it's auto-discovered via `WithToolsFromAssembly()`.
3. If in a different assembly: add the assembly name to `McpConfig.ScanAssemblies`.
4. Register any DI dependencies the tool class needs.

### How to Run the MCP Server Standalone

```bash
dotnet run --project src/Content/Infrastructure/Infrastructure.AI.MCPServer
```

Once `Auth` is configured (the host refuses to start otherwise; see Authentication above), `dotnet run` uses the launch profile in `Properties/launchSettings.json`: `https://localhost:63671` and `http://localhost:63672` (HTTP requests are redirected to HTTPS). The MCP endpoint is at the root, so connect any MCP client to `https://localhost:63671/`.

> **Health probes (fail-closed auth):** because a fallback `RequireAuthenticatedUser` policy protects every endpoint without explicit authorization metadata, an unauthenticated liveness/readiness probe gets a **401** — which an orchestrator (Kubernetes, Container Apps) treats as unhealthy and restarts in a crash loop. Use a **TCP probe** against the listening port, or map a dedicated **anonymous** `/health` endpoint with `.AllowAnonymous()` and probe that. Do not weaken the fallback policy to make an authed route probe-friendly.

### How to Test MCP Tools Locally

Use any MCP client that supports the Streamable HTTP transport. Point it at `https://localhost:63671/` (the endpoint is at the root path) and give it the credential your `Auth.Type` requires: the API key in the configured header, `Authorization: Bearer {token}` for the shared Bearer token, or an Entra access token.

### How to Debug Authentication Issues

1. Verify `Auth.TenantId` and `Auth.ClientId` match your Entra app registration.
2. Check that the token's `aud` claim matches `api://{ClientId}`.
3. Check that the token's `iss` claim matches one of the two valid issuer patterns.
4. If the host refuses to start with a fail-closed error, that is intentional: configure `Auth.Type` with its credential material, or — for local development only — consciously set `Auth.AllowAnonymous = true` (a warning is logged at startup while it is on). Running under `ASPNETCORE_ENVIRONMENT=Development` does not bypass authentication.

## Dependencies

**Project References:**
- `Application.AI.Common` -- `ISkillMetadataRegistry` and related interfaces
- `Application.Common` -- Pipeline behaviors, logging
- `Domain.Common` -- `AppConfig`, `McpConfig` configuration models
- `Infrastructure.AI` -- `SkillMetadataParser`, `SkillMetadataRegistry` implementations
- `Infrastructure.AI.Governance` -- `AddGovernance`, which registers the `IMcpSecurityScanner` the skill parser depends on
- `Infrastructure.Common` -- `SecurityHeadersMiddleware`

**NuGet Packages:**
- `ModelContextProtocol.AspNetCore` -- ASP.NET Core hosting for MCP servers (HTTP transport, endpoint mapping)
- `Microsoft.AspNetCore.Authentication.JwtBearer` -- JWT token validation for Entra ID

## Testing

- **Test project:** `Infrastructure.AI.MCPServer.Tests`
- **Run:** `dotnet test --filter "FullyQualifiedName~Infrastructure.AI.MCPServer.Tests"`
- **Mock guidance:** Use `WebApplicationFactory<Program>` for integration tests. Mock `ISkillMetadataRegistry` to provide test skill data. For auth testing, generate test JWTs with matching issuer/audience claims. The rate limiter can be tested by sending rapid bursts and verifying 429 responses.
