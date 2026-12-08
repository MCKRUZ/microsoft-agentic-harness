# Presentation.AgentHub.Tests

Unit and integration tests for the **Presentation.AgentHub** layer — ASP.NET Core API controllers, SignalR hubs, AG-UI streaming, conversation persistence, and telemetry export.

## Framework

- **xUnit** — test framework
- **Moq** — mocking
- **FluentAssertions** — assertion library
- **Microsoft.AspNetCore.Mvc.Testing** — WebApplicationFactory integration tests
- **Microsoft.AspNetCore.SignalR.Client** — SignalR hub testing
- **Testcontainers** — real OTel Collector and Prometheus containers for `MetricsE2ETests` (needs Docker)
- **coverlet** — code coverage

## Key Test Classes

| Test Class | What It Tests |
|------------|---------------|
| `AgUiRunHandlerTests` | AG-UI SSE streaming orchestration |
| `AgentTelemetryHubTests` | SignalR telemetry hub message dispatch |
| `AgentsControllerTests` | Agent listing and metadata API endpoints |
| _(conversation persistence)_ | Moved to `Infrastructure.AI.Tests/Conversations/` with the stores themselves — a shared `ConversationStoreContractTests` base runs against both providers |
| `CoreSetupTests` | Host startup and DI container validation |

## Running Tests

```bash
dotnet test src/Content/Tests/Presentation.AgentHub.Tests

# Without Docker: skip the Testcontainers-backed MetricsE2ETests (Category=E2E)
dotnet test src/Content/Tests/Presentation.AgentHub.Tests --filter "Category!=E2E"
```

`MetricsE2ETests` (`Telemetry/MetricsE2ETests.cs`) starts real OTel Collector and Prometheus containers through Testcontainers, so it needs Docker running. It carries `[Trait("Category", "E2E")]`; exclude it with the filter above where Docker is not available.

## Coverage

```bash
dotnet test src/Content/Tests/Presentation.AgentHub.Tests --collect:"XPlat Code Coverage"
```
