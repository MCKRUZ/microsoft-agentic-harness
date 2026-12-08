# Application.Common.Tests

## What This Tests

Unit tests for the **Application.Common** project — the shared application layer containing MediatR pipeline behaviors (caching, validation, authorization, idempotency, timeout, tracing), logging infrastructure (file loggers, ring buffers, structured JSON, named pipes, redacting loggers), the Azure credential factory, the unauthenticated-mode startup guard, trace-context propagation, and utility helpers (YAML frontmatter parsing, embedded resources, cache options). These tests ensure cross-cutting concerns work correctly independent of any AI-specific logic.

## Test Organization

Files are organized by concern area: `MediatRBehaviors/`, `Logging/`, `Helpers/`, `Exceptions/`, `Extensions/`, `Factories/`, `Hosting/`, and `Services/Telemetry/`. Most test classes map 1:1 to a production class. Naming convention: `MethodName_Scenario_ExpectedResult`.

## Key Test Classes

| Test Class | What It Tests | Unit/Integration |
|------------|---------------|------------------|
| `CachingBehaviorTests` | HybridCache integration: miss/hit, invalidation | Unit |
| `AuthorizationBehaviorTests` | Claims-based authorization enforcement | Unit |
| `IdempotencyBehaviorTests` | Per-user idempotency key: replayed requests get the cached response | Unit |
| `IdempotencySecurityTests` | Keys scoped per user, concurrent duplicates run once, idempotency runs after authorization | Unit |
| `IdempotencyWiringTests` | Behavior is registered, failures are not cached, ordered after authorization | Unit |
| `RequestTracingBehaviorTests` | Distributed tracing propagation through pipeline | Unit |
| `RequestValidationBehaviorTests` | FluentValidation pipeline integration | Unit |
| `TimeoutBehaviorTests` | Request timeout enforcement | Unit |
| `CallbackLoggerProviderTests` | Callback-based logger creation and dispatch | Unit |
| `ExecutionScopeProviderTests` | Execution scope lifecycle management | Unit |
| `FileLoggerProviderTests` | File-based structured log writing | Unit |
| `InMemoryRingBufferLoggerProviderTests` | Bounded ring buffer log retention | Unit |
| `LogEntryFactoryTests` | LogEntry construction from log events | Unit |
| `LoggingHelperTests` | Logging utility methods | Unit |
| `NamedPipeLoggerProviderTests` | Named pipe transport for real-time log streaming | Unit |
| `StructuredJsonLoggerProviderTests` | JSON-formatted structured logging output | Unit |
| `RedactingLoggerTests` | Message and exception text redacted before reaching local log sinks | Unit |
| `CacheOptionsHelperTests` | Cache entry options factory | Unit |
| `EmbeddedResourceHelperTests` | Assembly embedded resource extraction | Unit |
| `YamlFrontmatterHelperTests` | YAML frontmatter parsing from markdown | Unit |
| `ExceptionTypesTests` | Custom exception hierarchy validation | Unit |
| `SmokeTests` (`_SmokeTests.cs`) | Assembly load and basic wiring | Unit |

## Testing Patterns and Example

Tests use real HybridCache instances (from `ServiceCollection`) for caching tests and Moq for simpler behaviors. MediatR delegate pattern (`RequestHandlerDelegate<T>`) simulates the next handler in the pipeline.

```csharp
[Fact]
public async Task Handle_CacheableQuery_CacheMiss_CallsHandlerAndStoresResult()
{
    // Arrange — create behavior with real HybridCache
    var behavior = new CachingBehavior<TestQuery, string>(
        _cache,
        NullLogger<CachingBehavior<TestQuery, string>>.Instance);

    var callCount = 0;
    RequestHandlerDelegate<string> next = () =>
    {
        callCount++;
        return Task.FromResult("computed-value");
    };

    // Act — call twice with same cache key
    var result1 = await behavior.Handle(
        new TestQuery("key-1"), next, CancellationToken.None);
    var result2 = await behavior.Handle(
        new TestQuery("key-1"), next, CancellationToken.None);

    // Assert — handler called once, both results correct
    result1.Should().Be("computed-value");
    result2.Should().Be("computed-value");
    callCount.Should().Be(1, "second call should use cached value");
}
```

**Mocking pattern**: Real in-memory services (`MemoryCache`, `HybridCache`) for caching tests. `NullLogger<T>.Instance` for logging. Inner request types (`TestQuery`, `TestCommand`, `PlainRequest`) defined as private records inside each test class.

## How to Run

```bash
# All tests in this project
dotnet test src/Content/Tests/Application.Common.Tests/Application.Common.Tests.csproj

# With coverage
dotnet test src/Content/Tests/Application.Common.Tests/Application.Common.Tests.csproj --collect:"XPlat Code Coverage"

# Single class
dotnet test src/Content/Tests/Application.Common.Tests/Application.Common.Tests.csproj --filter "FullyQualifiedName~CachingBehaviorTests"

# Single test
dotnet test src/Content/Tests/Application.Common.Tests/Application.Common.Tests.csproj --filter "FullyQualifiedName~CachingBehaviorTests.Handle_CacheableQuery_CacheMiss_CallsHandlerAndStoresResult"
```

## How to Add a New Test

1. Identify the production class under `Application.Common`.
2. Create a file in the matching subfolder (e.g., `MediatRBehaviors/NewBehaviorTests.cs`).
3. Name convention: `{ProductionClassName}Tests.cs`.
4. Skeleton:

```csharp
using FluentAssertions;
using MediatR;
using Moq;
using Xunit;

namespace Application.Common.Tests.MediatRBehaviors;

public class NewBehaviorTests
{
    private record TestRequest : IRequest<string>;

    private static RequestHandlerDelegate<T> NextReturning<T>(T value) =>
        () => Task.FromResult(value);

    [Fact]
    public async Task Handle_Scenario_ExpectedResult()
    {
        // Arrange
        var behavior = new NewBehavior<TestRequest, string>(...);

        // Act
        var result = await behavior.Handle(new TestRequest(), NextReturning("value"), CancellationToken.None);

        // Assert
        result.Should().Be("value");
    }
}
```

5. Run tests to verify: `dotnet test src/Content/Tests/Application.Common.Tests/Application.Common.Tests.csproj --filter "FullyQualifiedName~NewBehaviorTests"`

## Shared Helpers and Fixtures

No shared fixtures — each test class is self-contained. Caching tests use `IDisposable` to clean up `ServiceProvider` and `MemoryCache` instances.

## Dependencies

| Package | Purpose |
|---------|---------|
| xunit | Test framework |
| Moq | Mocking |
| FluentAssertions | Fluent assertion syntax |
| coverlet.collector | Code coverage |
| Microsoft.NET.Test.Sdk | VS Test platform |
| xunit.runner.visualstudio | IDE test discovery |
| Microsoft.Extensions.Caching.Hybrid | Real HybridCache for integration-like tests |
| Microsoft.Extensions.Caching.Memory | In-memory cache backend |
| Microsoft.Extensions.Logging.Abstractions | NullLogger usage |
| Microsoft.Extensions.Options | IOptions pattern support |
