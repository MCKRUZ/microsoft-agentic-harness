# Presentation.Common

The composition root of the Agentic Harness. This project does not contain business logic or implement domain interfaces (it also ships opt-in API controllers, listed under Project Structure, that a web host can turn on). What it does is wire everything together: loading configuration from files, secrets, and Azure; registering services from every layer in the correct order; bootstrapping the OpenTelemetry pipeline; configuring health checks; and orchestrating the middleware stack.

Every agent host (`AgentHub`, `ConsoleUI`, `ExecutionApi`, `EvalRunner`, `FoundryHost`) calls `services.GetServices()` as its single DI entry point; `AuditArchiver` is standalone and does not. That one call registers Domain models, Application handlers, Infrastructure implementations, and all cross-cutting concerns. The host then adds only its own specific services (SignalR, AG-UI, Spectre.Console menu, etc.).

## Architecture Context

```
┌─────────────────────────────────────────────────────────────────────┐
│  Presentation Host (AgentHub Program.cs or ConsoleUI Program.cs)    │
│                                                                     │
│  builder.Services.GetServices();     ← ONE CALL DOES EVERYTHING    │
│  builder.Services.AddAgentHubServices(...);  ← Host-specific only  │
└─────────────────────────────────────────────────────────────────────┘
                                │
                                ▼
┌─────────────────────────────────────────────────────────────────────┐
│  Presentation.Common.Extensions.IServiceCollectionExtensions        │
│                                                                     │
│  GetServices()                                                      │
│    ├── AppConfigHelper.LoadAppConfig()      Load multi-source config│
│    ├── RegisterConfigSections()             Bind IOptionsMonitor<T> │
│    │     └── RegisterValidatedConfigSections()  FluentValidation    │
│    │           + ValidateOnStart                                    │
│    └── BuildGlobalSolutionServices()                                │
│          ├── AddOptions / ProblemDetails / HttpContextAccessor      │
│          ├── AddCacheConfiguration()                                │
│          ├── AddCustomHealthChecks()                                │
│          ├── AddGlobalProjectDependencies()  ← ALL LAYERS           │
│          │     ├── Application.Common (MediatR, validators)         │
│          │     ├── Application.AI.Common (agent factories)          │
│          │     ├── Application.Core (CQRS handlers)                 │
│          │     ├── Infrastructure.Common (identity, middleware)     │
│          │     ├── Infrastructure.AI.KnowledgeGraph (graph memory)  │
│          │     ├── Infrastructure.AI.RAG (retrieval pipeline)       │
│          │     ├── Infrastructure.AI (tools, state, agents)         │
│          │     ├── Infrastructure.AI.Governance (safety policies)   │
│          │     ├── Infrastructure.AI.Connectors (external APIs)     │
│          │     ├── Infrastructure.AI.MCP (MCP client)               │
│          │     ├── Infrastructure.APIAccess (HTTP pipeline, auth)   │
│          │     ├── Infrastructure.Observability (OTel processors)   │
│          │     └── Prompt registry, eval-dashboard persistence,     │
│          │         null eval/context-snapshot notifiers             │
│          ├── ValidateNoReservedPlanCapabilityToolKeys()             │
│          ├── AddOpenTelemetry()  ← AFTER ALL LAYERS                 │
│          │     (discovers ITelemetryConfigurator from DI)           │
│          └── StartupRegistrationSmokeCheck  (hosted service, last)  │
└─────────────────────────────────────────────────────────────────────┘
```

## Key Concepts

### Configuration Loading (Multi-Source)

`AppConfigHelper.LoadAppConfig()` assembles configuration from multiple sources in priority order (later sources override earlier):

1. `appsettings.json` -- base configuration
2. `appsettings.{ASPNETCORE_ENVIRONMENT}.json` -- environment overrides (`ASPNETCORE_ENVIRONMENT` defaults to `Development` when unset)
3. **User Secrets** -- developer credentials (never committed); `LoadAppConfig` adds them in every environment, not only Development
4. **Environment Variables** -- container/CI overrides
5. **Azure Key Vault** -- production secrets (non-DEBUG builds only, and only when `AzureKeyVaultUri` is set)
6. **Azure App Configuration** -- centralized config management (non-DEBUG only, when `AzureAppConfigConnectionString` is set; loads unlabeled keys and the `API` label)

`DisableAzureConfigSources=true` turns both Azure sources off.

```csharp
// In your Program.cs -- this is all you need:
builder.Services.GetServices();
// All config sources are loaded, all sections bound, all services registered.
```

### Service Registration Order

Registration order matters because OpenTelemetry discovers `ITelemetryConfigurator` implementations from DI. If OTel is registered before Infrastructure.Observability, its telemetry configurators (and the processors they add) won't be found. There is no tail sampler in the app: traces are sampled AlwaysOn, and tail sampling happens in the OTel Collector (`scripts/otel-collector/config.yaml`).

The order is:
1. **Application layers first** -- MediatR, validators, pipeline behaviors, agent factories
2. **Infrastructure layers** -- implementations of Application interfaces
3. **OpenTelemetry after every layer** -- discovers all registered `ITelemetryConfigurator` implementations; only the `StartupRegistrationSmokeCheck` hosted service is registered after it

### OpenTelemetry Bootstrap

`OpenTelemetryServiceCollectionExtensions` supports both web and console hosts:

**Web hosts** (AgentHub and the MCP server): uses `AddOpenTelemetry().WithTracing().WithMetrics()` with ASP.NET Core instrumentation, HTTP client instrumentation, and `IDeferredTracerProviderBuilder` to avoid the `BuildServiceProvider()` anti-pattern.

**Console hosts** (every host not in `WebTelemetryProjects`: ConsoleUI, EvalRunner, ExecutionApi, FoundryHost): creates standalone `TracerProvider` and `MeterProvider` singletons with the harness source and meter, HTTP client instrumentation and the OTLP exporters, but without ASP.NET Core instrumentation or the Prometheus scrape endpoint. Pending spans and metrics (and log records, when log export is on) are flushed when the host disposes its service provider on exit, within one second (`DesktopTelemetryShutdown`), so a missing or slow collector cannot hold the exit.

```csharp
// Auto-detection via entry assembly name (case-insensitive):
var isWebProject = appConfig.Observability.IsWebTelemetryHost(entryAssemblyName);
// WebTelemetryProjects class default: ["Infrastructure.AI.MCPServer"];
// AgentHub's appsettings.json adds "Presentation.AgentHub".
```

Both modes:
- Enable Semantic Kernel and Azure SDK telemetry via AppContext switches
- Register shared `ResourceBuilder` (service name, version, instance)
- Register the harness's `AppInstrument` source and meter
- Discover and apply all `ITelemetryConfigurator` implementations ordered by priority
- Configure OTLP export of traces and metrics when `Observability:Exporters:Otlp:Enabled` (default on), through one shared helper so both modes read the endpoint the same way. Prometheus export is web-only.

### Caching Strategy

`AddCacheConfiguration()` selects the caching backend based on `CacheConfig.CacheType`:

| CacheType | Behavior |
|-----------|----------|
| `None` / `Memory` | In-process memory cache + distributed memory cache |
| `DistributedMemory` | Distributed memory cache only |
| `RedisCache` | Redis via StackExchange.Redis (endpoint, password, service name) |

### Health Checks

Conditional probes registered only when the corresponding service is configured:

- SQL Server (connection string present)
- Azure Blob Storage (connection string present)
- Azure Key Vault (URI configured)
- Redis (connection configured)
- Application Status (always registered)

A failing probe reports `Degraded`. When an Application Insights connection string is present, an Application Insights health-check **publisher** is added; it publishes the results and is not a probe itself.

Optional HealthChecks UI dashboard with in-memory storage.

### Middleware Pipeline

`IApplicationBuilderExtensions.UseAllMiddleware()` wires the shared middleware in this order:

```csharp
app.UseMiddleware<DynamicCorsMiddleware>();     // Runtime CORS evaluation
app.UseMiddleware<SecurityAuditMiddleware>();   // Log every request
app.UseMiddleware<SecurityHeadersMiddleware>(); // Defense-in-depth headers
app.UseMiddleware<GlobalExceptionMiddleware>(); // Exception → HTTP mapping
```

`UseAllMiddleware` is opt-in; no shipped host calls it. AgentHub and ExecutionApi apply `UseSecurityHeadersMiddleware()` then `UseGlobalExceptionMiddleware()`, followed by their own routing, CORS, authentication and authorization middleware.

### Authentication

`AddAuthDependencies()` is optional and no shipped host calls it; each web host wires its own authentication (AgentHub has three modes: Azure AD JWT, a development bypass, and a self-hosted mode; see its README). When called, it does one of two things:
- **Azure AD B2C configured** (`AppConfig:Azure:ADB2C:Instance` set): JWT Bearer with strict validation (zero clock skew, issuer/audience/signing key)
- **No B2C config**: registers the authentication and authorization services but no authentication scheme

## Project Structure

```
Presentation.Common/
├── AgentRegistry/                                Opt-in agent registry API controller
├── ChangeProposals/                              Opt-in change-proposal API controller
├── Compliance/                                   Opt-in compliance + export API controllers
├── Configuration/                                HarnessConfigSourceReport (which sources loaded)
├── Drift/                                        Opt-in drift API controller
├── Escalations/                                  Opt-in escalation API controller
├── Extensions/
│   ├── Agent365TelemetryExtensions.cs            Agent 365 telemetry wiring
│   ├── ClaimsPrincipalExtensions.cs              Caller identity helpers
│   ├── ControllerBaseExtensions.cs               Controller helpers
│   ├── IServiceCollectionExtensions.cs           Master DI orchestrator
│   ├── HealthCheckServiceCollectionExtensions.cs Conditional health probes
│   ├── IApplicationBuilderExtensions.cs          Opt-in middleware pipeline (UseAllMiddleware)
│   ├── IEndpointRouteBuilderExtensions.cs        HealthChecks UI endpoint
│   ├── OpenTelemetryServiceCollectionExtensions.csTracing + metrics bootstrap
│   └── RedactedSpanException.cs                  Redacted exception for spans
├── Filters/
│   └── ExceptionContextExtensions.cs             Standardized error response shape
├── Governance/                                   Opt-in autonomy API controller
├── Helpers/
│   ├── AppConfigHelper.cs                        Multi-source configuration loading
│   └── ConfigurationHelper.cs                    Kestrel URL resolution
├── Hosting/                                      HarnessHostEnvironment
├── Scoping/                                      Knowledge-scope middleware + initializer
├── Security/
│   └── SystemUser.cs                             IUser implementation for console/workers
├── SkillRegistry/                                Opt-in skill registry API controller
├── Startup/                                      StartupRegistrationSmokeCheck, reserved-key guard
├── Telemetry/                                    Console-host telemetry flush on exit
└── DependencyInjection.cs                        Opt-in facade: AddPresentationCommonDependencies()
```

## Key Types Reference

| Type | Purpose | Called By |
|------|---------|-----------|
| `IServiceCollectionExtensions.GetServices()` | Single-call DI registration for all layers | `Program.cs` in every agent host (not AuditArchiver) |
| `AppConfigHelper.LoadAppConfig()` | Multi-source config assembly | `GetServices()` |
| `OpenTelemetryServiceCollectionExtensions` | OTel pipeline for web and desktop | `BuildGlobalSolutionServices()` |
| `IApplicationBuilderExtensions` | Middleware wiring; `UseAllMiddleware()` is opt-in | Web hosts call the individual `Use*Middleware()` methods |
| `SystemUser` | `IUser` for non-HTTP contexts | Registered as `IUser` by `AddGlobalProjectDependencies` for every host, web hosts included; no HTTP-context implementation ships |
| `DependencyInjection` | Opt-in web plumbing: `AddPresentationCommonDependencies()` (Kestrel limits, API versioning, Swagger, rate limiter, CORS policies) | No shipped host (not called by `GetServices()`) |

## Configuration

This project loads ALL configuration. The key sections it binds:

```json
{
  "AppConfig": {
    "Common": { "ApplicationName": "AgenticHarness", "ApplicationVersion": "1.0.0" },
    "Logging": { "PipeName": "AgenticHarnessLogs.AgentHub", "LogsBasePath": "logs" },
    "AI": { "AgentFramework": { "DefaultDeployment": "gpt-4o" } },
    "Http": { "CorsAllowedOrigins": "..." },
    "Infrastructure": { "FileSystem": { "AllowedBasePaths": ["..."] } },
    "Connectors": {},
    "Observability": { "Exporters": { "Otlp": { "Enabled": true } } },
    "Azure": { "ADB2C": { "Instance": "", "Domain": "" } },
    "Cache": { "CacheType": "Memory" }
  }
}
```

## How to Run

This is a class library -- it runs through Presentation hosts:

```bash
# Via AgentHub (web)
dotnet run --project src/Content/Presentation/Presentation.AgentHub

# Via ConsoleUI (terminal)
dotnet run --project src/Content/Presentation/Presentation.ConsoleUI

# Build only
dotnet build src/Content/Presentation/Presentation.Common
```

## Common Tasks

### Adding a New Infrastructure Layer

1. Create the project with its own `DependencyInjection.cs`
2. Add a project reference in `Presentation.Common.csproj`
3. Add the `using` in `IServiceCollectionExtensions.cs`
4. Call `services.AddMyNewDependencies()` in `AddGlobalProjectDependencies()` at the correct position

### Adding a New Configuration Section

1. Create the config POCO in `Domain.Common.Config/`
2. Add the property to `AppConfig`
3. Bind it in `RegisterConfigSections()`:
   ```csharp
   services.Configure<MyConfig>(configuration.GetSection("AppConfig:MySection"));
   ```
   If the section has a FluentValidation validator, bind it in `RegisterValidatedConfigSections()` instead, so an invalid value fails at startup:
   ```csharp
   services.AddOptions<MyConfig>()
       .Bind(configuration.GetSection("AppConfig:MySection"))
       .ValidateFluentValidation<MyConfig, MyConfigValidator>()
       .ValidateOnStart();
   ```

### Adding a New Health Check

1. Add the NuGet package to this project
2. Add a conditional registration in `AddCustomHealthChecks()`:
   ```csharp
   if (!string.IsNullOrEmpty(config.MyService.ConnectionString))
       builder.AddMyServiceCheck("myservice", config.MyService.ConnectionString);
   ```

## Dependencies

**Project References (ALL layers -- this is the composition root):**
- `Application.Common`, `Application.AI.Common`, `Application.Core`
- `Infrastructure.Common`, `Infrastructure.AI`, `Infrastructure.AI.Governance`, `Infrastructure.AI.KnowledgeGraph`, `Infrastructure.AI.Evaluation`
- `Infrastructure.AI.RAG`, `Infrastructure.AI.Connectors`, `Infrastructure.AI.MCP`
- `Infrastructure.APIAccess`, `Infrastructure.Observability`

**NuGet Packages:**
- `OpenTelemetry.Extensions.Hosting` / `.Instrumentation.AspNetCore` / `.Http` / `.Runtime` -- OTel pipeline
- `OpenTelemetry.Exporter.OpenTelemetryProtocol` / `.Prometheus.AspNetCore` -- export
- `Microsoft.OpenTelemetry`
- `AspNetCore.HealthChecks.*` -- SQL, Blob, KeyVault, Redis, AppInsights, UI
- `Microsoft.Extensions.Caching.StackExchangeRedis` -- Redis caching
- `Microsoft.Identity.Web` -- Azure AD authentication
- `Azure.Identity` / `Azure.Extensions.AspNetCore.Configuration.Secrets` -- Key Vault config
- `Microsoft.Extensions.Configuration.AzureAppConfiguration` -- Azure App Config

## Testing

**Test project:** `Tests/Presentation.Common.Tests`

```bash
dotnet test src/AgenticHarness.slnx --filter "FullyQualifiedName~Presentation.Common"
```

**Coverage areas:**
- Configuration loading from multiple sources
- Service registration completeness (all layers registered)
- OpenTelemetry pipeline assembly (web vs desktop mode)
- Health check conditional registration
- Middleware pipeline ordering
- Cache strategy selection
