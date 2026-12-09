# Infrastructure.Observability.Tests

Unit and integration tests for the **Infrastructure.Observability** layer — OpenTelemetry span processors, PostgreSQL-backed telemetry persistence, and Grafana dashboard query validation.

## Framework

- **xUnit** — test framework
- **Moq** — mocking
- **FluentAssertions** — assertion library
- **Npgsql** — PostgreSQL integration testing
- **OpenTelemetry** — span processor testing
- **coverlet** — code coverage

## Key Test Classes

| Test Class | What It Tests |
|------------|---------------|
| `ToolEffectivenessProcessorTests` | Tool success/failure effectiveness tracking |
| `PiiFilteringProcessorTests` | PII redaction from telemetry spans |
| `EndToEndPipelineTests` | Full write-through to PostgreSQL read-back |
| `OverviewDashboardTests` | Grafana dashboard SQL query correctness |

## Running Tests

```bash
dotnet test src/Content/Tests/Infrastructure.Observability.Tests
```

## Coverage

```bash
dotnet test src/Content/Tests/Infrastructure.Observability.Tests --collect:"XPlat Code Coverage"
```

## Note

Integration tests require a PostgreSQL instance. They use `ICollectionFixture<PostgresFixture>` to manage the connection lifecycle.

The connection string comes from the `OBSERVABILITY_TEST_CONN` environment variable; if it is unset, the default is `Host=localhost;Port=5432;Database=observability;Username=observability;Password=observability`. If nothing is listening on that default endpoint, the Postgres-backed tests are skipped, which is the normal state of a developer machine. Any other failure (for example, a reachable server that rejects the login) fails the run. When `OBSERVABILITY_TEST_CONN` is set, as CI does, every failure is loud, including a refused connection. The policy lives in `Tests.Common/PostgresAvailability.cs`.
