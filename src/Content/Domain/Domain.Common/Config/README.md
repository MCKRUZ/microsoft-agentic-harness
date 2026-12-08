# Configuration System

This directory contains all configuration classes for the agentic harness. Configuration is organized by functional area and follows a hierarchical structure matching the appsettings.json schema.

## Root Configuration

The `AppConfig` class is the root configuration object that aggregates all section configurations:

```csharp
public class AppConfig
{
    public CommonConfig Common { get; set; } = new();
    public LoggingConfig Logging { get; set; } = new();
    public AgentConfig Agent { get; set; } = new();
    public HttpConfig Http { get; set; } = new();
    public InfrastructureConfig Infrastructure { get; set; } = new();
    public ConnectorsConfig Connectors { get; set; } = new();
    public ObservabilityConfig Observability { get; set; } = new();
    public AIConfig AI { get; set; } = new();
    public AzureConfig Azure { get; set; } = new();
    public CacheConfig Cache { get; set; } = new();
    public MetaHarnessConfig MetaHarness { get; set; } = new();
}
```

Mutable setters are required by `IOptionsMonitor<T>` binding. Treat instances as read-only after DI setup.

## Directory Structure

```
Config/
├── AI/                                # Agent framework, A2A, MCP, permissions, hooks, RAG, governance, sandbox, ...
├── Azure/                             # Entra ID, Key Vault, App Insights, databases, Graph API
├── Cache/                             # CacheConfig (cache backend selection)
├── Connectors/                        # GitHub, Jira, Azure DevOps, Slack
├── Http/                              # HTTP-related configuration
│   ├── OpenApi/                       # OpenAPI/Swagger specification settings
│   │   ├── HttpOpenApiSpecConfig.cs   # Spec name, version, info
│   │   ├── HttpOpenApiInfoConfig.cs   # Title, description, terms of service
│   │   ├── HttpOpenApiContactConfig.cs       # Contact name and email
│   │   ├── HttpOpenApiLicenseConfig.cs       # License name and URL
│   │   └── HttpOpenApiSecuritySchemeConfig.cs # Security scheme definition
│   ├── Policies/                      # Resilience policy settings
│   │   ├── HttpPolicyConfig.cs        # Aggregates retry, timeout, circuit breaker
│   │   ├── HttpRetryPolicyConfig.cs   # Retry count and delay
│   │   ├── HttpTimeoutPolicyConfig.cs # Request timeout duration
│   │   └── HttpCircuitBreakerPolicyConfig.cs # Failure ratio and break duration
│   ├── HttpAuthorizationConfig.cs     # Authorization toggle settings
│   ├── HttpClientConfig.cs            # Base config for typed HTTP clients
│   ├── HttpConfig.cs                  # Root HTTP config (CORS, maintenance, policies)
│   └── HttpSwaggerConfig.cs           # Swagger enable/service auth toggle
├── Infrastructure/                    # Infrastructure services configuration
│   ├── ContentProvider/
│   │   └── ContentProviderConfigTypes.cs  # Content provider type enum
│   ├── ContentProviderConfig.cs       # Content provider base path and type
│   ├── DataAtRestConfig.cs            # How the deployer protects local files that hold personal data
│   ├── DataAtRestEncryption.cs        # How the deployer says those files are protected (the harness does not encrypt them)
│   ├── InfrastructureConfig.cs        # Root infra config (state, content provider, FileSystem, DataAtRest)
│   └── StateManagementConfig.cs       # State persistence settings
├── MetaHarness/                       # Automated optimization loop config
├── Observability/                     # Exporters, PII filtering, rate limiting, LLM pricing, budget tracking, SLOs
├── RetentionPeriodConfig.cs           # How long a store keeps a record before a background sweep deletes it
└── AppConfig.cs                       # Root: Common, Logging, Agent, Http, Infrastructure, Connectors,
                                       # Observability, AI, Azure, Cache, MetaHarness
                                       # (includes inline AgentConfig, CommonConfig, LoggingConfig)
```

## Usage with IOptionsMonitor

Configuration is accessed through dependency injection using `IOptionsMonitor<AppConfig>`:

```csharp
public class MyService
{
    private readonly IOptionsMonitor<AppConfig> _config;

    public MyService(IOptionsMonitor<AppConfig> config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
    }

    public void DoWork()
    {
        // Access current configuration (supports hot reload)
        var timeout = _config.CurrentValue.Http.Policies.HttpTimeout.Timeout;

        // Access nested configuration
        var corsOrigins = _config.CurrentValue.Http.CorsAllowedOrigins;
    }
}
```

## Key Configuration Sections

### Common Configuration (`AppConfig.Common`)

- **ApplicationName** (default: `AgenticHarness`) and **ApplicationVersion** (default: `1.0`): stamped onto OTel resources and health-check output. Slow requests are found from span durations in the telemetry backend, not from a configured threshold.

### Logging Configuration (`AppConfig.Logging`)

- **LogsBasePath**: Base directory for file-based log output
- **PipeName**: Named pipe for real-time log streaming (default: "agentic-harness-logs")
- **EnableStructuredJson**: Toggle for JSONL structured logging (default: true)
- **RingBufferCapacity**: In-memory ring buffer size for diagnostics endpoints (default: 500)

### Agent Configuration (`AppConfig.Agent`)

- **DefaultRequestTimeoutSec**: Default MediatR request timeout (default: 30s)
- Token budgets are not here: the per-turn `DefaultTokenBudget` and the whole-conversation `ConversationTokenBudget` live in `AgentFrameworkConfig` (`AppConfig.AI.AgentFramework`)

### HTTP Configuration (`AppConfig.Http`)

- **CorsAllowedOrigins**: Semicolon-separated allowed CORS origins
- **Policies**: Resilience policies (retry, timeout, circuit breaker)
- **HttpSwagger**: OpenAPI/Swagger specification settings
- **Authorization**: Authorization toggle and configuration
- **MaintenanceCode503RetryInterval**: Retry interval in milliseconds for 503 maintenance responses (default: 5300)

### Infrastructure Configuration (`AppConfig.Infrastructure`)

- **StateManagement**: State persistence settings
- **ContentProvider**: Content provider base path and type
- **FileSystem**: `AllowedBasePaths` for the agent file-system tool (class default empty, which allows only `Logging.LogsBasePath`; the five agent hosts' appsettings.json (AgentHub, ConsoleUI, EvalRunner, ExecutionApi, FoundryHost) set `[ "workspace" ]`)
- **DataAtRest**: How the deployer protects the local files personal data is kept in

## Coding Conventions

1. **One class per file** - Each configuration class has its own file
2. **Namespace matches folder path** - `Config/Http/Policies/` maps to `Domain.Common.Config.Http.Policies`
3. **XML documentation** - All public properties have XML doc comments
4. **Default values** - Properties have sensible defaults
5. **Validation** - Use data annotations such as `[Required]` and `[Range]` where appropriate; for richer rules, write a FluentValidation validator and attach it with `ValidateFluentValidation<TOptions, TValidator>()` (`OptionsBuilderFluentValidationExtensions` in Application.Common)

## Configuration Binding

Configuration is typically bound in a DI extension method:

```csharp
services.Configure<AppConfig>(configuration.GetSection("AppConfig"));
```

Or with validation:

```csharp
services.AddOptions<AppConfig>()
    .Bind(configuration.GetSection("AppConfig"))
    .ValidateDataAnnotations()
    .ValidateOnStart();
```

Or with a FluentValidation validator for one section:

```csharp
services.AddOptions<LearningsConfig>()
    .Bind(configuration.GetSection("AppConfig:AI:Learnings"))
    .ValidateFluentValidation<LearningsConfig, LearningsConfigValidator>()
    .ValidateOnStart();
```

## Extending Configuration

The AI, Azure, Cache, Connectors, Observability and MetaHarness sections already exist alongside the original five; most new settings belong under one of them (usually `AIConfig`).

To add a new section:

1. Create a configuration class in the appropriate subfolder
2. Add a property to the parent config (or `AppConfig` for top-level sections)
3. Initialize with `= new()` for non-nullable reference types
4. Add XML documentation explaining each property's purpose
5. Update appsettings.json with matching structure
