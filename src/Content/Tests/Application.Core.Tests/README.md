# Application.Core.Tests

## What This Tests

Unit and integration tests for the **Application.Core** project — the CQRS command/query layer that orchestrates agent turns, multi-turn conversations, orchestrated tasks, and meta-harness optimization. Tests validate handler logic, FluentValidation validators, command record construction, agent registry integration, and the full MediatR pipeline including validation behaviors.

## Test Organization

Files are organized by domain area: `CQRS/` (handlers, validators, commands, with subfolders such as `CQRS/Agents/`, `CQRS/MetaHarness/` for optimization handlers, `CQRS/Planner/` and `CQRS/RAG/`), `Audit/`, `Compliance/`, `Escalation/`, `Learnings/`, `Orchestration/`, `Permissions/`, `Validation/`, `Validators/`, `Workflows/`, `Helpers/` and `Fakes/` (test doubles), and `Integration/` (cross-component verification). Naming convention: `MethodName_Scenario_ExpectedResult`.

## Key Test Classes

| Test Class | What It Tests | Unit/Integration |
|------------|---------------|------------------|
| `ExecuteAgentTurnCommandHandlerTests` | Single agent turn execution (success, failure, history) | Unit |
| `ExecuteAgentTurnCommandHandler_ExtractContentTests` | Content extraction from agent responses | Unit |
| `ExecuteAgentTurnCommandHandler_RegistryTests` | Handler interaction with agent registry | Unit |
| `ExecuteAgentTurnCommandTests` | Command record construction and properties | Unit |
| `ExecuteAgentTurnCommandValidatorTests` | FluentValidation rules for turn command | Unit |
| `ExecuteAgentTurnCommandValidatorTests_Extended` | Edge-case validator scenarios | Unit |
| `RunConversationCommandHandlerTests` | Multi-turn conversation orchestration | Unit |
| `RunConversationCommandTests` | Conversation command record shape | Unit |
| `RunConversationCommandValidatorTests` | Validator for conversation commands | Unit |
| `RunConversationCommandValidatorTests_Extended` | Edge-case conversation validation | Unit |
| `RunOrchestratedTaskCommandHandlerTests` | Task orchestration handler logic | Unit |
| `RunOrchestratedTaskCommandHandler_EdgeCaseTests` (`RunOrchestratedTaskCommandHandler_ExtractContentTests.cs`) | Edge cases: plan validation, subtask limits, progress callback behavior | Unit |
| `RunOrchestratedTaskCommandTests` | Orchestrated task command shape | Unit |
| `RunOrchestratedTaskCommandValidatorTests` | Validation rules for task commands | Unit |
| `RunOrchestratedTaskCommandValidatorTests_Extended` | Edge-case task validation | Unit |
| `RunHarnessOptimizationCommandHandlerTests` | Meta-harness optimization main loop | Unit |
| `RunHarnessOptimizationCommandHandler_ConstructorTests` | Handler construction validation | Unit |
| `RunHarnessOptimizationCommandHandler_EarlyStopTests` | Early termination conditions | Unit |
| `RunHarnessOptimizationCommandHandler_LearningsTests` | Learning extraction from iterations | Unit |
| `RunHarnessOptimizationCommandHandler_RegressionTests` | Regression detection in optimization | Unit |
| `RunHarnessOptimizationCommandHandler_SnapshotTests` | Configuration snapshot management | Unit |
| `RunHarnessOptimizationCommandTests` | Optimization command record | Unit |
| `RunHarnessOptimizationCommandValidatorTests` | Validator for optimization command | Unit |
| `AgentPipelineIntegrationTests` | Full CQRS pipeline end-to-end | Integration |
| `CommandRecordIntegrationTests` | Command record serialization round-trip | Integration |
| `ValidatorIntegrationTests` | Validator discovery and execution | Integration |
| `DependencyInjectionTests` | Service registration completeness | Unit |
| `SmokeTests` (`_SmokeTests.cs`) | Assembly load verification | Unit |

## Testing Patterns and Example

Tests use `TestableAIAgent` (a concrete `AIAgent` subclass with configurable responses) and Moq for the agent cache and registry dependencies. Handlers are tested in isolation with mocked dependencies.

```csharp
[Fact]
public async Task Handle_ValidRequest_ReturnsSuccessResult()
{
    // Arrange — create agent that returns fixed text, wire the agent cache
    var agent = new TestableAIAgent("Agent response text");
    _agentCache
        .Setup(c => c.GetOrCreateAsync(
            It.IsAny<string>(),
            It.Is<IReadOnlyList<string>>(ids => ids.Count == 1 && ids[0] == "TestAgent"),
            It.IsAny<SkillAgentOptions>(),
            It.IsAny<CancellationToken>()))
        .ReturnsAsync(agent);

    var command = CreateCommand();

    // Act — execute the handler
    var result = await _handler.Handle(command, CancellationToken.None);

    // Assert — verify success and response content
    result.Success.Should().BeTrue();
    result.Response.Should().Be("Agent response text");
    result.Error.Should().BeNull();
}
```

**Mocking pattern**: `Mock<IAgentConversationCache>` for agent construction (`GetOrCreateAsync` returns the test agent), `Mock<IAgentMetadataRegistry>` for agent lookup, `TestableAIAgent` as the concrete double for `AIAgent`. `NullLogger<T>.Instance` for logging. Helper method `CreateCommand()` builds valid commands with configurable overrides.

## How to Run

```bash
# All tests in this project
dotnet test src/Content/Tests/Application.Core.Tests/Application.Core.Tests.csproj

# With coverage
dotnet test src/Content/Tests/Application.Core.Tests/Application.Core.Tests.csproj --collect:"XPlat Code Coverage"

# Single class
dotnet test src/Content/Tests/Application.Core.Tests/Application.Core.Tests.csproj --filter "FullyQualifiedName~ExecuteAgentTurnCommandHandlerTests"

# Single test
dotnet test src/Content/Tests/Application.Core.Tests/Application.Core.Tests.csproj --filter "FullyQualifiedName~ExecuteAgentTurnCommandHandlerTests.Handle_ValidRequest_ReturnsSuccessResult"
```

## How to Add a New Test

1. Identify the CQRS handler, validator, or command under `Application.Core`.
2. Create a file in `CQRS/` (or `CQRS/MetaHarness/` for optimization).
3. Name: `{HandlerName}Tests.cs` or `{CommandName}ValidatorTests.cs`.
4. Skeleton:

```csharp
using Application.Core.CQRS.Agents.ExecuteAgentTurn;
using Application.Core.Tests.Helpers;
using FluentAssertions;
using Moq;
using Xunit;

namespace Application.Core.Tests.CQRS;

public class NewHandlerTests
{
    private readonly Mock<IDependency> _dep = new();

    [Fact]
    public async Task Handle_Scenario_ExpectedResult()
    {
        // Arrange
        var handler = new NewHandler(_dep.Object);
        var command = new NewCommand { ... };

        // Act
        var result = await handler.Handle(command, CancellationToken.None);

        // Assert
        result.Success.Should().BeTrue();
    }
}
```

5. Run: `dotnet test src/Content/Tests/Application.Core.Tests/Application.Core.Tests.csproj --filter "FullyQualifiedName~NewHandlerTests"`

## Shared Helpers and Fixtures

| Helper | Location | Purpose |
|--------|----------|---------|
| `TestableAIAgent` | `Helpers/TestableAIAgent.cs` | Configurable AIAgent subclass — fixed response, callback, or throws |
| `TestableAgentSession` | `Helpers/TestableAgentSession.cs` | Minimal AgentSession for handler tests |
| `PermissiveGovernanceChain` | `Helpers/PermissiveGovernanceChain.cs` | Registers the real tool-call admission chain over permissive gates, so a hand-built test container can resolve `ExecuteAgentTurnCommandHandler` |

## Dependencies

| Package | Purpose |
|---------|---------|
| xunit | Test framework |
| Moq | Mocking |
| FluentAssertions | Fluent assertion syntax |
| FluentValidation | Validator types under test |
| Microsoft.Extensions.TimeProvider.Testing | `FakeTimeProvider` for time-dependent tests |
| coverlet.collector | Code coverage |
| Microsoft.NET.Test.Sdk | VS Test platform |
| xunit.runner.visualstudio | IDE test discovery |
