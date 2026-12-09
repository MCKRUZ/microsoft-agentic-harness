# Domain.Common.Tests

## What This Tests

Unit and integration tests for the **Domain.Common** project — the shared domain layer containing the Result pattern, strongly-typed configuration hierarchy, workflow state machines, decision frameworks, input validation helpers, JSON utilities, logging models, telemetry source names, and MetaHarness domain models. Tests validate correctness of the foundational patterns that every other layer depends upon.

## Test Organization

Files are organized by domain concern: `Config/`, `Constants/`, `Enums/`, `Extensions/`, `Helpers/`, `Logging/`, `MetaHarness/`, `Middleware/`, `Models/`, `Workflow/`, `Telemetry/`, and `Integration/`. Root-level files cover core types like `Result`, `ResultExtensions`, and `StringExtensions`. Naming convention: `MethodName_Scenario_ExpectedResult`.

## Key Test Classes

| Test Class | What It Tests | Unit/Integration |
|------------|---------------|------------------|
| `ResultTests` | Result factory methods (Success, Fail, ValidationFailure, etc.) | Unit |
| `ResultGenericTests` | Result<T> typed success/failure | Unit |
| `ResultExtensionsTests` | Extension methods on Result | Unit |
| `ResultExtensionsLogicTests` | Complex Result chaining logic | Unit |
| `AIConfigTests` | AI configuration binding | Unit |
| `AppConfigTests` | Root AppConfig model | Unit |
| `McpServerDefinitionTests`, `McpServerAuthConfigTests`, `McpEnumTests`, `McpServerConfigTests`, `McpServersConfigTests` (`Config/McpConfigTests.cs`) | MCP configuration section | Unit |
| `SandboxConfigToolOverridesTests`, `SandboxOptionsToolOverridesTests` (`Config/SandboxConfigTests.cs`) | `ToolOverrides` keys on `SandboxConfig` and `SandboxOptions` are case-insensitive | Unit |
| `GovernanceConfigArmsAgtKernelTests` | `GovernanceConfig.ArmsAgtKernel`, the single decision between the real and no-op governance registrations | Unit |
| `ClaimConstantsTests` | Auth claim name constants | Unit |
| `PolicyNameConstantsTests` | Policy name string constants | Unit |
| `EnumExtensionsTests` | Enum extension utilities | Unit |
| `AuthPermissionsTests` | Auth permission enum values | Unit |
| `ResultFailureTypeTests` | Failure type enum completeness | Unit |
| `JsonAlphabetizerHelperTests` | JSON property alphabetical ordering | Unit |
| `JsonAlphabetizerHelperLogicTests` | Nested JSON alphabetization | Unit |
| `ResultHelperTests` | Result construction helpers | Unit |
| `ResultHelperLogicTests` | Complex result helper scenarios | Unit |
| `SecureInputValidatorHelperTests` | Input sanitization and injection prevention | Unit |
| `SecureInputValidatorHelperLogicTests` | Edge-case validation scenarios | Unit |
| `StringExtensionsTests` | String manipulation extensions | Unit |
| `ExecutionScopeTests` | Execution scope model | Unit |
| `ExecutionScopeLogicTests` | Scope nesting and hierarchy | Unit |
| `FileLoggerOptionsTests` | File logger options model | Unit |
| `EvalTaskTests` | MetaHarness evaluation task model | Unit |
| `ExecutionTraceRecordTests` | Execution trace recording | Unit |
| `HarnessCandidateTests` | Harness candidate model | Unit |
| `HarnessScoresTests` | Score aggregation model | Unit |
| `HarnessSnapshotTests` | Configuration snapshot model | Unit |
| `RegressionCheckResultTests` | Regression check model | Unit |
| `RegressionSuiteTests` | Regression suite model | Unit |
| `TraceScopeTests` | Trace scope model | Unit |
| `TraceScopeLogicTests` | Trace scope nesting logic | Unit |
| `GlobalErrorHandlerOptionsTests` | Error handler config model | Unit |
| `AuditEntryTests` | Audit entry model | Unit |
| `EndpointHealthResultTests` | Health check result model | Unit |
| `LogEntryTests` | Log entry model | Unit |
| `RunManifestTests` | Run manifest model | Unit |
| `AppSourceNamesTests` | Telemetry source name constants | Unit |
| `DecisionFrameworkTests` | Rule-based decision engine | Unit |
| `DecisionFrameworkLogicTests` | Multi-rule evaluation logic | Unit |
| `DecisionResultTests` | Decision result model | Unit |
| `DecisionResultLogicTests` | Result interpretation logic | Unit |
| `DecisionRuleTests` | Individual rule definition | Unit |
| `NodeStateTests` | Workflow node state model | Unit |
| `NodeStateLogicTests` | Node state transitions | Unit |
| `StateConfigurationTests` | State machine configuration | Unit |
| `DecisionEvaluationExceptionTests`, `InvalidStateTransitionExceptionTests`, `NoMatchingRuleExceptionTests` (`Workflow/WorkflowExceptionTests.cs`) | Workflow exception types | Unit |
| `WorkflowStateTests` | Workflow state model | Unit |
| `WorkflowStateLogicTests` | State transition guard logic | Unit |
| `IdentifierSanitizerTests` | Shared character-allowlist primitive for identifiers | Unit |
| `ToolCallIdentifierSanitizerTests` | Deterministic tool-call identifier transform shared by transcript extraction and AG-UI streaming | Unit |
| `PathSyntaxTests` | Path rules answered from the text alone, without touching the file system | Unit |
| `EnumNameHelperTests` | Parsing enum values from configuration or wire data by name only | Unit |
| `DecisionFrameworkIntegrationTests` | Full decision pipeline | Integration |
| `HelperIntegrationTests` | Helper cross-interaction | Integration |
| `ResultChainIntegrationTests` | Result chaining across operations | Integration |
| `WorkflowStateMachineIntegrationTests` | Complete state machine flow | Integration |
| `SmokeTests` (`_SmokeTests.cs`) | Assembly load verification | Unit |

## Testing Patterns and Example

Domain tests are pure unit tests. The Result pattern tests validate factory methods and failure type semantics.

```csharp
[Fact]
public void Fail_CreatesFailureResult()
{
    // Act — create a failed result
    var result = Result.Fail("something went wrong");

    // Assert — verify failure state, type, and error messages
    result.IsSuccess.Should().BeFalse();
    result.FailureType.Should().Be(ResultFailureType.General);
    result.Errors.Should().ContainSingle().Which.Should().Be("something went wrong");
}
```

**Pattern**: No mocking — domain models are pure. Tests validate factory methods (e.g., `Result.Success()`, `Result.Forbidden()`), computed properties, and collection/enum completeness. Integration tests validate multi-step workflows and Result chaining.

## How to Run

```bash
# All tests in this project
dotnet test src/Content/Tests/Domain.Common.Tests/Domain.Common.Tests.csproj

# With coverage
dotnet test src/Content/Tests/Domain.Common.Tests/Domain.Common.Tests.csproj --collect:"XPlat Code Coverage"

# Single class
dotnet test src/Content/Tests/Domain.Common.Tests/Domain.Common.Tests.csproj --filter "FullyQualifiedName~ResultTests"

# Single test
dotnet test src/Content/Tests/Domain.Common.Tests/Domain.Common.Tests.csproj --filter "FullyQualifiedName~ResultTests.Fail_CreatesFailureResult"
```

## How to Add a New Test

1. Identify the domain type under `Domain.Common` to test.
2. Create a file in the matching subfolder (e.g., `Workflow/NewStateTests.cs`).
3. Name: `{DomainTypeName}Tests.cs`.
4. Skeleton:

```csharp
using FluentAssertions;
using Xunit;

namespace Domain.Common.Tests.Workflow;

public class NewStateTests
{
    [Fact]
    public void FactoryMethod_ValidInput_ReturnsExpectedState()
    {
        var state = NewState.Create("input");

        state.IsValid.Should().BeTrue();
        state.Value.Should().Be("input");
    }

    [Fact]
    public void Default_Property_HasExpectedValue()
    {
        var state = new NewState();

        state.Status.Should().Be(Status.Pending);
    }
}
```

5. Run: `dotnet test src/Content/Tests/Domain.Common.Tests/Domain.Common.Tests.csproj --filter "FullyQualifiedName~NewStateTests"`

## Shared Helpers and Fixtures

None — domain tests create all instances inline. Integration tests use multi-step setup within the same test method.

## Dependencies

| Package | Purpose |
|---------|---------|
| xunit | Test framework |
| Moq | Mocking (available but unused in domain tests) |
| FluentAssertions | Fluent assertion syntax |
| coverlet.collector | Code coverage |
| Microsoft.NET.Test.Sdk | VS Test platform |
| xunit.runner.visualstudio | IDE test discovery |
