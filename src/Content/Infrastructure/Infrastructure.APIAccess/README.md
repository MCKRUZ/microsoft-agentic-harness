# Infrastructure.APIAccess

The HTTP pipeline and authorization layer for the Agentic Harness. Every `HttpClient` created through `IHttpClientFactory` runs this project's delegating handler chain (correlation, logging, user-agent), its Polly resilience pipeline and a decompressing primary handler. It also provides a permission-based authorization system that an API endpoint can opt into: the policy provider and handler are registered, but no shipped controller or endpoint carries `[PermissionAuthorize]` yet (search basis). Finally it provides server configuration extensions (Kestrel limits, API versioning, Swagger/OpenAPI generation, a fixed-window rate limiter, CORS policies), which are opt-in: no shipped host calls them.

This project sits in the Infrastructure layer. It references `Application.Common` (which brings in the `Domain.Common` configuration types) and `Infrastructure.Common` for endpoint filters. It is consumed only by `Presentation.Common`. Every engine host (ConsoleUI, AgentHub, ExecutionApi, FoundryHost, EvalRunner) calls `GetServices`, which runs `AddGlobalProjectDependencies`, which calls `AddInfrastructureApiAccessDependencies()`. `Presentation.Common`'s `AddPresentationCommonDependencies` wraps the server configuration extensions, but no shipped host calls it.

## Architecture Context

```
Engine host (ConsoleUI, AgentHub, ExecutionApi, FoundryHost, EvalRunner)
        |
        v
Presentation.Common: GetServices -> AddGlobalProjectDependencies
        |
        v
Infrastructure.APIAccess.DependencyInjection.AddInfrastructureApiAccessDependencies()
  - AddDefaultCorrelationId, AddMemoryCache, ApiEndpointResolverService
  - AddDefaultHttpClient()  [handler pipeline + resilience]
  - PermissionPolicyProvider + PermissionAuthHandler

Opt-in, no shipped host caller:
Presentation.Common.DependencyInjection.AddPresentationCommonDependencies(httpConfig)
        |
        v
Infrastructure.APIAccess.Common.Extensions.IServiceCollectionExtensions
  - AddCustomKestrelServerOptions()
  - AddCustomApiVersioning()
  - AddCustomSwaggerGen(httpConfig)
  - AddCustomRateLimiter()
  - AddCustomCorsPolicy(httpConfig)

Domain.Common.Config.Http  (configuration POCOs, via Application.Common)
Application.Common         (exception types)
Infrastructure.Common      (HttpAuthEndpointFilter, ClaimExtensions)
```

## Key Concepts

### Permission-Based Authorization

The harness avoids pre-registering one authorization policy per permission combination. Instead, it uses a dynamic system with three collaborating types:

**1. PermissionAuthorizeAttribute** encodes enum values into a policy name string:

```csharp
// Endpoint requires both Access and Admin permissions
[PermissionAuthorize(AuthPermissions.Access, AuthPermissions.Admin)]
public async Task<IResult> AdminEndpoint() { ... }
// Generates policy name: "Permission0-2"
```

**2. PermissionPolicyProvider** intercepts unknown policy names at runtime, parses the encoded integers back into `AuthPermissions` values, and builds a policy dynamically:

```csharp
// "Permission0-2" → requirements for AuthPermissions.Access + AuthPermissions.Admin
var builder = new AuthorizationPolicyBuilder();
builder.AddRequirements(new PermissionRequirement(AuthPermissions.Access));
builder.AddRequirements(new PermissionRequirement(AuthPermissions.Admin));
builder.RequireAuthenticatedUser();
```

**3. PermissionAuthHandler** evaluates each requirement against the user's claims:
- `Access` -- always granted for authenticated users
- `TermsAgreement` -- checks `ClaimConstants.AgreedToTerms` claim
- `Admin` -- checks `ClaimConstants.IsAdmin` claim

### HTTP Client Handler Pipeline

Every `HttpClient` created via `IHttpClientFactory` inherits this chain from `AddDefaultHttpClient()` (outermost first):

1. **Correlation ID forwarding** (`AddCorrelationIdForwarding()` from the `CorrelationId` package).
2. **CorrelationIdDelegatingHandler** -- reads the current request's correlation ID and attaches it to the outgoing request header if it is not already there, enabling distributed tracing across Azure OpenAI, MCP servers, and Content Safety calls.
3. **LoggingDelegatingHandler** -- logs the whole `HttpRequestMessage` (method, URI, version and headers) at Debug level for troubleshooting without Fiddler.
4. **UserAgentDelegatingHandler** -- stamps outgoing requests with `{ProductName}/{Version} ({OS})` derived from assembly metadata.
5. **Resilience pipeline** (`harness-http`, see below) -- the innermost handler, so retries happen inside it and the handlers above run once per logical request, not once per attempt.
6. **DefaultHttpClientHandler** (primary handler) -- configures Brotli/Deflate/GZip decompression. Default clients never bypass certificate validation. Typed clients registered with the harness's `AddHttpClient<TClient, TImplementation, TClientOptions>()` get a handler built from their `HttpClientConfig`, which accepts every certificate when `HttpClientConfig.Environment` is `"Development"`. That setting defaults to `"Development"` and is unrelated to `ASPNETCORE_ENVIRONMENT`, so set it explicitly for such clients.

### Polly Resilience Pipeline

`AddCustomResilienceHandler()` attaches five strategies to every client created via
`IHttpClientFactory` (wired once in `AddDefaultHttpClient()` through
`ConfigureHttpClientDefaults`, so each request actually executes through the pipeline — do
not attach it a second time per client, or retries compound multiplicatively):

| Strategy | Behavior | Config Source |
|----------|----------|---------------|
| Total Timeout | Bounds the whole operation across all attempts + backoff. For default clients `HttpClient.Timeout` is set to infinite so it cannot race the pipeline and truncate the retry budget; typed clients registered with the harness's 3-type-parameter `AddHttpClient` set `HttpClient.Timeout` to their `HttpClientConfig.Timeout` (default 30s) instead | `HttpTimeout.TotalTimeout` (computed from the retry budget when unset) |
| Retry | Exponential backoff + jitter for `SocketException`, `HttpRequestException`, `TimeoutRejectedException` — **idempotent methods only (GET/HEAD/OPTIONS)**. POST/PATCH/PUT/DELETE are never retried: a transient failure can surface after the server already processed the request, so a retry would duplicate side effects. Circuit-breaker and rate-limiter rejections are not retried — they come from strategies inside this same pipeline | `HttpRetry.Count`, `HttpRetry.Delay` |
| Per-Attempt Timeout | Cancels a single slow attempt so the retry strategy can start the next one | `HttpTimeout.Timeout` |
| Circuit Breaker | Opens after failure ratio exceeds threshold; 30s sampling window | `HttpCircuitBreaker.FailureRatio`, `.DurationOfBreak` |
| Rate Limiter | Sliding window: 100 requests/min, 4 segments | Hardcoded |

Note: the `Microsoft.Extensions.Http.Resilience` handler snapshots requests, which makes them
**re-sendable** — it does not make resending **safe**. Safety comes from the idempotent-method
restriction above.

### API Endpoint Resolution

`ApiEndpointResolverService` provides health-check-based service discovery. `ResolveEndpoint<T>()` has no production caller (search basis); the typed-client helper calls only `GetClientConfig<T>()`, which throws `ArgumentException` for every section name until you add a case for your client. When a client config has `EnableServiceDiscovery` set to true **and** at least one entry in `AlternativeEndpoints`, `ResolveEndpoint<T>()` sends `HEAD {endpoint}{HealthCheckPath}` (default `/health`, `HealthCheckTimeout` default 10s) to the primary and every alternative endpoint and picks the fastest healthy one, falling back to `BaseAddress`. Results are cached per `CacheDuration`.

### Server Configuration Extensions

These are opt-in: they run only through `AddPresentationCommonDependencies`, which no shipped host calls. AgentHub uses its own CORS policy (`AgentHubCors`, from `AppConfig:AgentHub:Cors:AllowedOrigins`) and its own rate limiter.

| Method | What It Configures |
|--------|-------------------|
| `AddCustomKestrelServerOptions()` | 100 max connections, 10 MB body limit, 1 min header timeout |
| `AddCustomApiVersioning()` | Header-based `X-Api-Version`, defaults to 1.0 |
| `AddCustomSwaggerGen(httpConfig)` | OpenAPI doc with security scheme (when enabled) |
| `AddCustomRateLimiter()` | Fixed-window: 100 req/min for AI and MCP policies |
| `AddCustomCorsPolicy(httpConfig)` | 4 named policies: default, config, AI copilot, MCP server |

## Project Structure

```
Infrastructure.APIAccess/
├── Auth/
│   ├── Attributes/
│   │   └── PermissionAuthorizeAttribute.cs    Encodes permissions → policy name
│   ├── Handlers/
│   │   └── PermissionAuthHandler.cs           Evaluates claims against requirements
│   ├── Providers/
│   │   └── PermissionPolicyProvider.cs        Parses policy names → builds policies
│   └── Requirements/
│       └── PermissionRequirement.cs           Single-permission IAuthorizationRequirement
├── Common/
│   ├── ApiAccessConstants.cs                  Typed client config section names
│   ├── Extensions/
│   │   ├── IEndpointConventionBuilderExtensions.cs  .AddFilters() for minimal APIs
│   │   └── IServiceCollectionExtensions.cs    Kestrel, versioning, Swagger, CORS, resilience
│   └── Helpers/
│       └── EndpointFilterHelper.cs            Factory: error + auth filter arrays
├── Handlers/
│   ├── CorrelationIdDelegatingHandler.cs      Propagates X-Correlation-Id
│   ├── DefaultHttpClientHandler.cs            Decompression + cert bypass for typed clients when Environment = Development
│   ├── LoggingDelegatingHandler.cs            Debug-level request logging
│   └── UserAgentDelegatingHandler.cs          Assembly-derived User-Agent
├── Services/
│   └── ApiEndpointResolverService.cs          Health-check endpoint discovery + caching
└── DependencyInjection.cs                     AddInfrastructureApiAccessDependencies()
```

## Key Types Reference

| Type | Purpose | Consumed By |
|------|---------|-------------|
| `PermissionAuthorizeAttribute` | Declarative permission enforcement | Any API controller/endpoint (no shipped one uses it yet) |
| `PermissionPolicyProvider` | Runtime policy creation | ASP.NET Core auth middleware |
| `PermissionAuthHandler` | Claims-based permission evaluation | ASP.NET Core auth middleware |
| `ApiEndpointResolverService` | Health-check endpoint resolution; typed-client config lookup | Typed HTTP client registration (`GetClientConfig<T>()` only) |
| `IServiceCollectionExtensions` | Server config (Kestrel, CORS, Swagger, etc.) and the HTTP client defaults | `Presentation.Common.DependencyInjection` (opt-in server config); `AddInfrastructureApiAccessDependencies` (HTTP client defaults) |
| `EndpointFilterHelper` | Pre-built auth + error filter arrays | Minimal API endpoint registration (no shipped endpoint uses it, search basis) |
| `DefaultHttpClientHandler` | Primary message handler for all clients | `IHttpClientFactory` pipeline |

## Configuration

All configuration lives under `AppConfig:Http` in appsettings.json. `Policies` is read by the live resilience pipeline. `CorsAllowedOrigins`, `Authorization` and `HttpSwagger` are read only by opt-in pieces (`AddCustomCorsPolicy`, `DynamicCorsMiddleware`, the endpoint filters, `AddCustomSwaggerGen`) that no shipped host wires; AgentHub's CORS origins come from `AppConfig:AgentHub:Cors:AllowedOrigins`.

```json
{
  "AppConfig": {
    "Http": {
      "CorsAllowedOrigins": "http://localhost:5173;http://localhost:5174",
      "Authorization": {
        "Enabled": true,
        "HttpHeaderName": "X-API-Key",
        "AccessKey1": "-- from user-secrets --",
        "AccessKey2": "-- for zero-downtime rotation --"
      },
      "Policies": {
        "HttpRetry": { "Count": 3, "Delay": "00:00:02" },
        "HttpTimeout": { "Timeout": "00:00:30" },
        "HttpCircuitBreaker": { "FailureRatio": 0.5, "DurationOfBreak": "00:00:30" }
      },
      "HttpSwagger": {
        "OpenApiEnabled": true,
        "ServiceAuthorizationEnabled": false,
        "OpenApiSpec": {
          "SpecName": "v1",
          "HttpOpenApiInfo": {
            "Title": "Agentic Harness API",
            "Version": "1.0",
            "Description": "AI Agent orchestration API"
          }
        }
      }
    }
  }
}
```

## How to Run

This project is a class library -- it doesn't run independently. It's consumed by Presentation hosts:

```bash
# Build to verify compilation
dotnet build src/Content/Infrastructure/Infrastructure.APIAccess

# Run via the AgentHub host
dotnet run --project src/Content/Presentation/Presentation.AgentHub
```

## Common Tasks

### Adding a New Typed HTTP Client

1. Define a config class in `Domain.Common.Config.Http` extending `HttpClientConfig`. Set its `Environment` explicitly: it defaults to `"Development"`, which turns off certificate validation for the client.
2. Add a section name constant in `ApiAccessConstants.cs`
3. Add a case for it in `ApiEndpointResolverService.GetClientConfig<T>()` (required: the method has no cases and throws for every section name)
4. Register in the consuming project:

```csharp
services.AddHttpClient<IMyService, MyService, MyServiceConfig>(
    ApiAccessConstants.MyServiceSection);
```

### Adding a New CORS Policy

Add a new `options.AddPolicy(...)` block in `AddCustomCorsPolicy()` and reference the policy name from `PolicyNameConstants` in Domain.Common. `AddCustomCorsPolicy()` is opt-in (no shipped host calls `AddPresentationCommonDependencies`), and a policy applies only where the host calls `UseCors(name)` or `RequireCors(name)`. To change AgentHub's CORS, set `AppConfig:AgentHub:Cors:AllowedOrigins` instead.

### Adding a New Permission Level

1. Add a value to `AuthPermissions` enum in Domain.Common
2. Add a case in `PermissionAuthHandler.PermissionRequirementsMet()`
3. Use it: `[PermissionAuthorize(AuthPermissions.NewLevel)]`

## Dependencies

**Project References:**
- `Application.Common` -- exception types; brings in `Domain.Common`, home of `HttpConfig`, `HttpClientConfig`, `HttpAuthorizationConfig` and the `AuthPermissions` enum
- `Infrastructure.Common` -- `HttpAuthEndpointFilter`, `HttpErrorEndpointFilter`, `ClaimExtensions`

**NuGet Packages:**
- `Asp.Versioning.Http` / `Asp.Versioning.Mvc.ApiExplorer` -- header-based API versioning
- `CorrelationId` -- correlation ID middleware and forwarding
- `Microsoft.Extensions.Http.Resilience` -- Polly integration for `IHttpClientFactory`
- `Swashbuckle.AspNetCore.SwaggerGen` -- OpenAPI document generation

## Testing

**Test project:** `Tests/Infrastructure.APIAccess.Tests`

```bash
dotnet test src/AgenticHarness.slnx --filter "FullyQualifiedName~Infrastructure.APIAccess"
```

**Coverage areas:**
- Permission policy encoding/decoding round-trip
- Handler pipeline (correlation propagation, user-agent header format)
- Endpoint resolver caching and health-check fallback
- Rate limiter policy activation
- CORS origin matching
