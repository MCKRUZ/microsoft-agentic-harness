# Application.AI.Common.Tests

## What This Tests

Unit and integration tests for the **Application.AI.Common** project — the AI agent application layer containing MediatR pipeline behaviors, middleware, factories, services, telemetry, and domain interface contracts. Tests validate that agent execution contexts, tool permissions, content safety, prompt composition, context budgets, and observability behave correctly under both normal and error conditions.

## Test Organization

Files mostly mirror the production project structure: `Behaviors/`, `Categorization/`, `Config/`, `Connectors/`, `CQRS/`, `Escalation/`, `Evaluation/`, `Exceptions/`, `Extensions/`, `Factories/`, `FunctionInvocation/`, `Governance/`, `Helpers/`, `Interfaces/`, `MediatRBehaviors/`, `MetaHarness/`, `Middleware/`, `Models/`, `OpenTelemetry/`, `Owasp/`, `Plugins/`, `Pricing/`, `Services/`, `Skills/`, and `StructuredOutput/`. `Fakes/` holds test doubles and `Integration/` holds multi-component tests. Each class targets a single production type. Naming convention: `MethodName_Scenario_ExpectedResult` for test methods.

## Key Test Classes

| Test Class | What It Tests | Unit/Integration |
|------------|---------------|------------------|
| `HookBehaviorTests` | Hook execution pipeline behavior | Unit |
| `HookBehaviorAgentTurnTests` | Hook behavior for agent turn commands | Unit |
| `MetaHarnessConfigTests` | MetaHarness configuration binding | Unit |
| `ConnectorOperationResultTests` | Connector result value object | Unit |
| `ConnectorToolAdapterTests` | Connector-to-AITool adapter bridge | Unit |
| `DependencyInjectionTests` | Service registration completeness | Unit |
| `AgentExecutionExceptionTests` | Exception construction/serialization | Unit |
| `AttackDetectionExceptionTests` | Attack detection exception | Unit |
| `ContentSafetyExceptionTests` | Content safety exception | Unit |
| `ContextBudgetExceededExceptionTests` | Budget exception messages | Unit |
| `HarnessProposalParsingExceptionTests` | Proposal parsing error | Unit |
| `McpConnectionExceptionTests` | MCP connection failure | Unit |
| `SkillNotFoundExceptionTests` | Skill lookup miss | Unit |
| `SkillParsingExceptionTests` | SKILL.md parsing error | Unit |
| `ToolExecutionExceptionTests` | Tool execution failure | Unit |
| `AgentContextExtensionsTests` | Extension methods on context | Unit |
| `ILoggerAgentExtensionsTests` | Agent-specific logging extensions | Unit |
| `AgentExecutionContextFactoryTests` | Factory creates valid contexts | Unit |
| `AgentFactoryTests` | Agent construction from skills | Unit |
| `PromptTemplateHelperTests` | Template placeholder substitution | Unit |
| `TokenEstimationHelperTests` | Token count estimation accuracy | Unit |
| `InterfaceRecordTests` | Interface record contract shapes | Unit |
| `AgentContextPropagationBehaviorTests` | Context flowing through pipeline | Unit |
| `AuditTrailBehaviorTests` | Audit log recording | Unit |
| `ContentSafetyBehaviorTests` | Content blocking in the pipeline, and the policy for content that cannot be screened (refused or let through, recorded as unscreened) | Unit |
| `PromptInjectionBehaviorTests` | Injection detection blocking | Unit |
| `UnhandledExceptionBehaviorTests` | Global exception wrapping | Unit |
| `HarnessCandidateTests` | MetaHarness candidate model | Unit |
| `ObservabilityMiddlewareTests` | OTel span enrichment | Unit |
| `ToolDiagnosticsMiddlewareTests` | Tool call diagnostics | Unit |
| `ContextModelsTests` | Context model value objects | Unit |
| `ToolExecutionModelsTests` | Tool execution DTOs | Unit |
| `ToolExecutionRequestTests` | Request record validation | Unit |
| `AiSourceNamesTests` | Telemetry source name constants | Unit |
| `AiTelemetryConfiguratorTests` | Telemetry pipeline wiring | Unit |
| `MetricsInstrumentTests` | Custom metrics instruments | Unit |
| `AgentFrameworkSpanProcessorTests` | Span processor enrichment | Unit |
| `ConversationSpanProcessorTests` | Conversation-level spans | Unit |
| `AgentExecutionContextTests` | Context property access | Unit |
| `ToolPermissionFilterTests` | Tool filtering by permissions | Unit |
| `ContextBudgetTrackerTests` | Budget allocation and tracking | Unit |
| `AIToolConverterTests` | Keyed DI tool to AITool conversion | Unit |
| `ToolDescriptionBuilderTests` | Schema-based tool descriptions | Unit |
| `ContextBudgetTrackerIntegrationTests` | Budget across multiple operations | Integration |
| `MiddlewarePipelineIntegrationTests` | Full middleware chain end-to-end | Integration |
| `PromptTemplateHelperIntegrationTests` | Template with real skill data | Integration |
| `TokenEstimationHelperIntegrationTests` | Estimation against real prompts | Integration |
| `SmokeTests` (`_SmokeTests.cs`) | Basic assembly load and DI wiring | Unit |

## Testing Patterns and Example

Tests follow Arrange-Act-Assert with Moq for dependency isolation and FluentAssertions for readable assertions.

```csharp
[Fact]
public async Task PreToolUse_BlockingHook_ShortCircuits()
{
    // Arrange — a PreToolUse hook that blocks the call
    _hookExecutor
        .Setup(e => e.ExecuteHooksAsync(
            HookEvent.PreToolUse,
            It.IsAny<HookExecutionContext>(),
            It.IsAny<CancellationToken>()))
        .ReturnsAsync(new List<HookResult>
        {
            HookResult.Block("Blocked by security hook")
        });

    var request = new TestToolRequest("dangerous_tool");
    var handlerCalled = false;

    // Act — invoke the pipeline behavior
    var result = await _toolBehavior.Handle(
        request,
        () =>
        {
            handlerCalled = true;
            return Task.FromResult(Result<string>.Success("should not reach"));
        },
        CancellationToken.None);

    // Assert — the handler never ran and the result is Forbidden
    handlerCalled.Should().BeFalse();
    result.IsSuccess.Should().BeFalse();
    result.FailureType.Should().Be(ResultFailureType.Forbidden);
    result.Errors.Should().Contain("Blocked by security hook");

    // PostToolUse should NOT fire when blocked
    _hookExecutor.Verify(
        e => e.ExecuteHooksAsync(
            HookEvent.PostToolUse,
            It.IsAny<HookExecutionContext>(),
            It.IsAny<CancellationToken>()),
        Times.Never);
}
```

**Mocking pattern**: Class-level `Mock<T>` fields for shared dependencies, with the system under test built in the constructor (xUnit runs it fresh for each test). The MediatR `next` delegate is an inline lambda, so a test can record whether the handler ran. `Moq.Verify()` asserts side effects, such as `PostToolUse` hooks not firing after a block.

## How to Run

```bash
# All tests in this project
dotnet test src/Content/Tests/Application.AI.Common.Tests/Application.AI.Common.Tests.csproj

# With coverage
dotnet test src/Content/Tests/Application.AI.Common.Tests/Application.AI.Common.Tests.csproj --collect:"XPlat Code Coverage"

# Single class
dotnet test src/Content/Tests/Application.AI.Common.Tests/Application.AI.Common.Tests.csproj --filter "FullyQualifiedName~HookBehaviorTests"

# Single test
dotnet test src/Content/Tests/Application.AI.Common.Tests/Application.AI.Common.Tests.csproj --filter "FullyQualifiedName~HookBehaviorTests.PreToolUse_BlockingHook_ShortCircuits"
```

## How to Add a New Test

1. Identify the production class under `Application.AI.Common` to test.
2. Create a file in the matching subfolder (e.g., `MediatRBehaviors/NewBehaviorTests.cs`).
3. Name: `{ProductionClassName}Tests.cs`. Class: `public sealed class {Name}Tests`.
4. Follow this skeleton:

```csharp
using FluentAssertions;
using Moq;
using Xunit;

namespace Application.AI.Common.Tests.MediatRBehaviors;

public sealed class NewBehaviorTests
{
    private readonly Mock<IDependency> _dep = new();

    [Fact]
    public async Task MethodName_Scenario_ExpectedResult()
    {
        // Arrange
        var sut = new NewBehavior(_dep.Object);

        // Act
        var result = await sut.Handle(...);

        // Assert
        result.IsSuccess.Should().BeTrue();
    }
}
```

5. Run `dotnet test src/Content/Tests/Application.AI.Common.Tests/Application.AI.Common.Tests.csproj --filter "FullyQualifiedName~NewBehaviorTests"` to verify.

## Shared Helpers and Fixtures

| Helper | Location | Purpose |
|--------|----------|---------|
| `FakeChatClient` | `Fakes/FakeChatClient.cs` | In-memory IChatClient with canned responses and request history |
| `FakeChatClientFactory` | `Fakes/FakeChatClientFactory.cs` | IChatClientFactory returning FakeChatClient per deployment |

## Dependencies

| Package | Purpose |
|---------|---------|
| xunit | Test framework |
| Moq | Mocking |
| FluentAssertions | Fluent assertion syntax |
| Microsoft.Extensions.TimeProvider.Testing | `FakeTimeProvider` for time-dependent tests |
| coverlet.collector | Code coverage collection |
| Microsoft.NET.Test.Sdk | VS Test platform integration |
| xunit.runner.visualstudio | IDE test discovery |
