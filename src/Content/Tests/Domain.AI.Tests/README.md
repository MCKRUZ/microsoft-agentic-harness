# Domain.AI.Tests

## What This Tests

Unit tests for the **Domain.AI** project — pure domain models for the AI agent system including agent definitions, skill definitions, hook events, tool permissions, MCP entities, knowledge graph nodes, telemetry conventions, compaction models, context budgets, and governance decisions. These tests validate record construction, computed properties, default values, and enum completeness with zero external dependencies.

## Test Organization

Files mirror the domain model namespace structure: `A2A/`, `Agents/`, `Attestation/`, `Bundles/`, `Changes/`, `ClaimVerification/`, `Compaction/`, `Compliance/`, `Config/`, `Context/`, `DriftDetection/`, `Escalation/`, `Governance/`, `Hooks/`, `Iac/`, `Identity/`, `KnowledgeGraph/`, `Learnings/`, `MCP/`, `Models/`, `Permissions/`, `Planner/`, `Prompts/`, `RAG/`, `Resilience/`, `Retrieval/`, `Routing/`, `Sandbox/`, `SkillTraining/`, `Skills/`, `Telemetry/`, `Tools/`, `Verification/`, `WorkMemory/`. Naming convention: `PropertyName_Scenario_ExpectedResult` for property tests, `MethodName_Scenario_ExpectedResult` for computed members.

## Key Test Classes

| Test Class | What It Tests | Unit/Integration |
|------------|---------------|------------------|
| `AgentCardTests` | A2A agent card model | Unit |
| `AgentDefinitionTests` | Agent definition record | Unit |
| `AgentMessageTests` | Agent message record properties | Unit |
| `AgentMessageTypeTests` | Message type enum completeness | Unit |
| `SubagentDefinitionTests` | Subagent definition model | Unit |
| `SubagentTypeTests` | Subagent type enum values | Unit |
| `CompactionBoundaryMessageTests` | Compaction boundary markers | Unit |
| `CompactionEnumTests` | Compaction strategy enums | Unit |
| `CompactionResultTests` | Compaction result model | Unit |
| `ConfigScopeTests` | Config scope boundaries | Unit |
| `DiscoveredConfigFileTests` | Config file discovery model | Unit |
| `BudgetAssessmentTests` | Context budget assessment | Unit |
| `ToolResultReferenceTests` | Tool result reference model | Unit |
| `GovernanceDecisionTests` | Governance decision record | Unit |
| `HookDefinitionTests` | Hook definition model | Unit |
| `HookEventTests` | Hook event types | Unit |
| `HookExecutionContextTests` | Hook execution context | Unit |
| `HookResultTests` | Hook result model | Unit |
| `HookTypeTests` | Hook type enum | Unit |
| `GraphNodeTests` | Knowledge graph node model | Unit |
| `KnowledgeScopeDescriptorTests` | Knowledge scope boundaries | Unit |
| `ProvenanceStampTests` | Provenance stamping model | Unit |
| `McpPromptTests` | MCP prompt model | Unit |
| `McpRequestContextTests` | MCP request context | Unit |
| `McpResourceTests` | MCP resource model | Unit |
| `AgentRunManifestTests` | Run manifest record | Unit |
| `ContentSafetyResultTests` | Content safety evaluation result | Unit |
| `FileSearchResultTests` | File search result model | Unit |
| `ToolResultTests` | Tool execution result model | Unit |
| `DenialRecordTests` | Permission denial tracking | Unit |
| `PermissionDecisionTests` | Allow/Deny/Ask decisions | Unit |
| `PermissionEnumTests` | Permission behavior type enum | Unit |
| `SafetyGateTests` | Safety gate model | Unit |
| `ToolPermissionRuleTests` | Rule construction and matching | Unit |
| `PromptCacheBreakReportTests` | Cache break report model | Unit |
| `PromptHashSnapshotTests` | Prompt hash tracking | Unit |
| `SystemPromptSectionTests` | System prompt section model | Unit |
| `SkillDefinitionTests` | Skill defaults, computed properties | Unit |
| `SkillResourceTests` | Skill resource model | Unit |
| `SkillSourcesTests` | Skill source types | Unit |
| `TelemetryConventionsTests` | OTel attribute naming constants | Unit |
| `TokenAndToolConventionsTests` | Token/tool telemetry conventions | Unit |
| `ToolConcurrencyClassificationTests` | Tool concurrency classification | Unit |
| `ToolDeclarationTests` | Tool declaration model | Unit |
| `SmokeTests` (`_SmokeTests.cs`) | Assembly load verification | Unit |

## Testing Patterns and Example

Domain tests are pure unit tests with no mocking — they instantiate domain records/models directly and assert property values, computed members, and factory method results.

```csharp
[Fact]
public void HasObjectives_WithContent_ReturnsTrue()
{
    // Arrange + Act — construct domain model with property set
    var skill = new SkillDefinition { Objectives = "Objective 1" };

    // Assert — verify computed property
    skill.HasObjectives.Should().BeTrue();
}

[Fact]
public void Defaults_Collections_AreEmpty()
{
    // Arrange + Act — construct with defaults
    var skill = new SkillDefinition();

    // Assert — all collections initialized empty (not null)
    skill.Tags.Should().BeEmpty();
    skill.Templates.Should().BeEmpty();
    skill.References.Should().BeEmpty();
    skill.Scripts.Should().BeEmpty();
    skill.Assets.Should().BeEmpty();
}
```

**Pattern**: No mocks needed — domain models are pure value objects. Tests validate defaults, computed properties (e.g., `HasObjectives`, `IsChild`, `HasToolRestrictions`), and factory methods (e.g., `PermissionDecision.Allow()`).

## How to Run

```bash
# All tests in this project
dotnet test src/Content/Tests/Domain.AI.Tests/Domain.AI.Tests.csproj

# With coverage
dotnet test src/Content/Tests/Domain.AI.Tests/Domain.AI.Tests.csproj --collect:"XPlat Code Coverage"

# Single class
dotnet test src/Content/Tests/Domain.AI.Tests/Domain.AI.Tests.csproj --filter "FullyQualifiedName~SkillDefinitionTests"

# Single test
dotnet test src/Content/Tests/Domain.AI.Tests/Domain.AI.Tests.csproj --filter "FullyQualifiedName~SkillDefinitionTests.HasObjectives_WithContent_ReturnsTrue"
```

## How to Add a New Test

1. Identify the domain model in `Domain.AI` to test.
2. Create a file in the matching subfolder (e.g., `Skills/NewModelTests.cs`).
3. Name: `{DomainModelName}Tests.cs`.
4. Skeleton:

```csharp
using Domain.AI.Skills;
using FluentAssertions;
using Xunit;

namespace Domain.AI.Tests.Skills;

public sealed class NewModelTests
{
    [Fact]
    public void PropertyName_DefaultValue_IsExpected()
    {
        var model = new NewModel();

        model.PropertyName.Should().BeNull();
    }

    [Fact]
    public void ComputedProperty_WithData_ReturnsTrue()
    {
        var model = new NewModel { Data = "value" };

        model.HasData.Should().BeTrue();
    }
}
```

5. Run: `dotnet test src/Content/Tests/Domain.AI.Tests/Domain.AI.Tests.csproj --filter "FullyQualifiedName~NewModelTests"`

## Shared Helpers and Fixtures

None — domain tests are fully self-contained. Each test class creates its own model instances inline.

## Dependencies

| Package | Purpose |
|---------|---------|
| xunit | Test framework |
| Moq | Mocking (available but rarely used in domain tests) |
| FluentAssertions | Fluent assertion syntax |
| coverlet.collector | Code coverage |
| Microsoft.NET.Test.Sdk | VS Test platform |
| xunit.runner.visualstudio | IDE test discovery |
