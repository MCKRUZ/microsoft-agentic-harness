# Infrastructure.AI.Tests

## What This Tests

Unit and integration tests for the **Infrastructure.AI** project — the core AI infrastructure layer implementing agents, compaction strategies, hooks, permissions, prompt composition, skill parsing, state management, tools, MCP resource providers, conversation persistence, security, and meta-harness services. This is the largest test project, covering all concrete implementations of the application-layer interfaces.

## Test Organization

Files mirror the infrastructure namespace structure: `A2A/`, `Agents/`, `Attestation/`, `Audit/`, `BackgroundServices/`, `Bundles/`, `Caching/`, `Changes/`, `Clients/`, `Compaction/`, `Compliance/`, `Compression/`, `Config/`, `Configuration/`, `Connectivity/`, `ContentSafety/`, `Context/`, `Conversations/`, `DataAtRest/`, `Documents/`, `DriftDetection/`, `Egress/`, `Escalation/`, `Factories/`, `Generators/`, `GitOps/`, `Governance/`, `Helpers/`, `Hooks/`, `Iac/`, `Identity/`, `IncidentResponse/`, `KnowledgeGraph/`, `Learnings/`, `MCP/`, `Manifests/`, `MetaHarness/`, `Orchestration/`, `Permissions/`, `Persistence/`, `Pipeline/`, `Planner/`, `Plugins/`, `Prompts/`, `Resilience/`, `Routing/`, `Runs/`, `Sandbox/`, `Security/`, `SkillTraining/`, `Skills/`, `StateManagement/`, `Telemetry/`, `Tools/`, `Traces/`, `Verification/`, and `WorkMemory/`. `Support/` holds shared test doubles. Naming convention: `MethodName_Scenario_ExpectedResult`.

## Key Test Classes

| Test Class | What It Tests | Unit/Integration |
|------------|---------------|------------------|
| `A2AAgentHostTests` | A2A agent hosting | Unit |
| `AgentMetadataParserTests` | AGENT.md manifest parsing | Unit |
| `AgentMetadataRegistryTests` | Agent registry lookup/caching | Unit |
| `BuiltInSubagentProfilesTests` | Built-in subagent profile definitions | Unit |
| `InMemoryAgentMailboxTests` | Agent mailbox message passing | Unit |
| `InMemoryAgentMailboxIntegrationTests` | Mailbox concurrent delivery | Integration |
| `SubagentToolResolverTests` | Tool resolution for subagents | Unit |
| `StructuredLogAuditSinkTests` | Audit event structured logging | Unit |
| `AutoCompactStateMachineTests` | Auto-compaction state transitions | Unit |
| `ContextCompactionServiceTests` | Compaction orchestration | Unit |
| `FullCompactionStrategyTests` | Full context compaction | Unit |
| `MicroCompactionStrategyTests` | Micro compaction (recent turns) | Unit |
| `MicroCompactionStrategyClassificationTests` | Message classification for micro | Unit |
| `PartialCompactionStrategyTests` | Partial compaction (sliding window) | Unit |
| `DirectoryWalkConfigDiscoveryTests` | Directory-based config file discovery | Unit |
| `AzureAIConnectivityTests` | Azure AI endpoint connectivity | Unit |
| `AllowAllContentSafetyServiceTests` | The allow-all default lets everything through | Unit |
| `AzureContentSafetyServiceTests` | Azure AI Content Safety: thresholds, outages reported as unavailable (never as a block) through the production retry, overlapping chunks, category names, wire format | Unit (fake transport) |
| `ContentSafetyRegistrationTests` | Provider selection, a configuration the provider cannot run with stopping startup, and the allow-all warning | Unit |
| `FileSystemToolResultStoreTests` | Tool result persistence to disk | Unit |
| `ChatClientFactoryTests` | Chat client construction routing | Unit |
| `ChatClientFactoryAvailabilityTests` | Provider availability checks | Unit |
| `ChatClientFactoryEndpointTests` | Endpoint URL/key resolution | Unit |
| `StateMarkdownGeneratorTests` | State-to-markdown generation | Unit |
| `AgentFrameworkHelperTests` | Agent framework utility methods | Unit |
| `CompositeHookExecutorTests` | Hook composition and ordering | Unit |
| `CompositeHookExecutorIntegrationTests` | Multi-hook pipeline execution | Integration |
| `InMemoryHookRegistryTests` | Hook registration and lookup | Unit |
| `TraceResourceProviderTests` | MCP resource provider for traces | Unit |
| `ActiveConfigSnapshotBuilderTests` | MetaHarness config snapshot | Unit |
| `AgentEvaluationServiceTests` | Agent performance evaluation | Unit |
| `EvalTaskLoaderTests` | Evaluation task loading from disk | Unit |
| `FileSystemHarnessCandidateRepositoryTests` | Candidate CRUD via filesystem | Unit |
| `FileSystemHarnessCandidateRepositoryIntegrationTests` | Multi-candidate file operations | Integration |
| `FileSystemRegressionSuiteServiceTests` | Regression suite persistence | Unit |
| `OrchestratedHarnessProposerTests` | MetaHarness proposal generation | Unit |
| `OrchestratedHarnessProposer_LearningsTests` | Learning extraction from proposals | Unit |
| `ConfigBasedRuleProviderTests` | Config-driven permission rules | Unit |
| `GlobPatternMatcherTests` | Glob pattern matching (tools, paths) | Unit |
| `InMemoryDenialTrackerTests` | Denial rate-limit tracking | Unit |
| `SafetyGateRegistryTests` | Safety gate lookup and matching | Unit |
| `ThreePhasePermissionResolverTests` | 3-phase Deny>Ask>Allow resolution | Unit |
| `ThreePhasePermissionResolverWithDenialTests` | Resolver with denial rate limiting | Unit |
| `MeAiPipelineCompatibilityTests` | Microsoft.Extensions.AI pipeline compat | Unit |
| `InMemoryPromptSectionCacheTests` | Prompt section caching | Unit |
| `MemoizedPromptComposerTests` | Memoized prompt composition | Unit |
| `AgentIdentitySectionProviderTests` | Agent identity prompt section | Unit |
| `PermissionRulesSectionProviderTests` | Permission rules prompt section | Unit |
| `SessionStateSectionProviderTests` | Session state prompt section | Unit |
| `ToolSchemasSectionProviderTests` | Tool schema prompt section | Unit |
| `Sha256PromptCacheTrackerTests` | SHA-256 prompt change detection | Unit |
| `PatternSecretRedactorTests` | Secret pattern redaction | Unit |
| `SkillMetadataParserTests` | SKILL.md YAML+markdown parsing | Unit |
| `SkillMetadataRegistryTests` | Skill registry discovery and caching | Unit |
| `SkillParserExtensionTests` | Parser extension points | Unit |
| `CompositeStateManagerTests` | JSON+Markdown dual state | Unit |
| `CompositeStateManagerIntegrationTests` | End-to-end state lifecycle | Integration |
| `JsonCheckpointStateManagerTests` | JSON checkpoint persistence | Unit |
| `JsonCheckpointStateManagerIntegrationTests` | Checkpoint file round-trip | Integration |
| `MarkdownCheckpointDecoratorTests` | Markdown decorator on state | Unit |
| `StateMarkdownGeneratorInterfaceTests` | Generator interface contract | Unit |
| `BatchedToolExecutionStrategyTests` | Parallel/batched tool execution | Unit |
| `FileSystemServiceTests` | File system operations | Unit |
| `FileSystemServiceIntegrationTests` | Real filesystem read/write | Integration |
| `FileSystemToolTests` | File system AITool | Unit |
| `RestrictedSearchToolTests` | Bounded file search tool | Unit |
| `RestrictedSearchToolSecurityTests` | Path traversal prevention | Unit |
| `ToolConcurrencyClassifierTests` | Tool concurrency classification | Unit |
| `ToolErrorClassifierTests` | Tool error categorization | Unit |
| `FileSystemExecutionTraceStoreTests` | Trace persistence to disk | Unit |
| `FileSystemExecutionTraceStoreIntegrationTests` | Trace file round-trip | Integration |
| `DependencyInjectionTests` | Service registration completeness | Unit |
| `SmokeTests` (`_SmokeTests.cs`) | Assembly load verification | Unit |

## Testing Patterns and Example

Tests use Moq extensively for application-layer interfaces, `IOptionsMonitor<AppConfig>` for configuration, and real file-system temp directories for integration tests.

```csharp
[Fact]
public async Task DenyRule_TakesPrecedence_OverAllowAndAsk()
{
    // Arrange — rules with all three behaviors for the same tool
    var rules = new[]
    {
        new ToolPermissionRule("bash", null, PermissionBehaviorType.Allow, PermissionRuleSource.ProjectSettings, 10),
        new ToolPermissionRule("bash", null, PermissionBehaviorType.Ask, PermissionRuleSource.UserSettings, 5),
        new ToolPermissionRule("bash", null, PermissionBehaviorType.Deny, PermissionRuleSource.PolicySettings, 1)
    };

    var resolver = CreateResolver(rules);

    // Act — resolve permission for the tool
    var decision = await resolver.ResolvePermissionAsync("agent-1", "bash");

    // Assert — Deny always wins regardless of priority
    decision.Behavior.Should().Be(PermissionBehaviorType.Deny);
    decision.MatchedRule.Should().NotBeNull();
    decision.MatchedRule!.Source.Should().Be(PermissionRuleSource.PolicySettings);
}
```

**Mocking pattern**: `Mock<IOptionsMonitor<AppConfig>>` for configuration injection. `Mock<IPermissionRuleProvider>` for rule providers. Helper methods like `CreateResolver()` wire up the full SUT with mock dependencies. Integration tests use real temp directories cleaned up after each test.

## How to Run

```bash
# All tests in this project
dotnet test src/Content/Tests/Infrastructure.AI.Tests/Infrastructure.AI.Tests.csproj

# With coverage
dotnet test src/Content/Tests/Infrastructure.AI.Tests/Infrastructure.AI.Tests.csproj --collect:"XPlat Code Coverage"

# Single class
dotnet test src/Content/Tests/Infrastructure.AI.Tests/Infrastructure.AI.Tests.csproj --filter "FullyQualifiedName~ThreePhasePermissionResolverTests"

# Single test
dotnet test src/Content/Tests/Infrastructure.AI.Tests/Infrastructure.AI.Tests.csproj --filter "FullyQualifiedName~ThreePhasePermissionResolverTests.DenyRule_TakesPrecedence_OverAllowAndAsk"
```

**Platform notes**: many sandbox, skill and file-tool tests are Windows-specific; many use `[SkippableFact]` with `Skip.IfNot(OperatingSystem.IsWindows(), ...)` and are skipped on other platforms, so a non-Windows run reports them as skipped. The `Sandbox/Docker*Tests` classes cover the Docker sandbox executor and may need Docker running.

## How to Add a New Test

1. Identify the infrastructure class under `Infrastructure.AI` to test.
2. Create a file in the matching subfolder (e.g., `Permissions/NewResolverTests.cs`).
3. Name: `{ClassName}Tests.cs`. Use `sealed class` for leaf test classes.
4. Skeleton:

```csharp
using FluentAssertions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests.Permissions;

public sealed class NewResolverTests
{
    private readonly Mock<IOptionsMonitor<AppConfig>> _config = new();

    private NewResolver CreateResolver() => new(_config.Object);

    [Fact]
    public async Task Resolve_Scenario_ExpectedBehavior()
    {
        // Arrange
        _config.Setup(c => c.CurrentValue).Returns(new AppConfig { ... });
        var resolver = CreateResolver();

        // Act
        var result = await resolver.ResolveAsync("input");

        // Assert
        result.Should().Be(expected);
    }
}
```

5. Run: `dotnet test src/Content/Tests/Infrastructure.AI.Tests/Infrastructure.AI.Tests.csproj --filter "FullyQualifiedName~NewResolverTests"`

## Shared Helpers and Fixtures

| Helper | Location | Purpose |
|--------|----------|---------|
| `TestableAIAgent` | `Helpers/TestableAIAgent.cs` | Configurable AIAgent double for handler tests |
| `TestableAgentSession` | `Helpers/TestableAgentSession.cs` | Minimal AgentSession stub |

## Dependencies

| Package | Purpose |
|---------|---------|
| xunit | Test framework |
| Moq | Mocking |
| FluentAssertions | Fluent assertion syntax |
| Xunit.SkippableFact | `[SkippableFact]` for platform-specific (Windows-only) tests |
| Microsoft.Extensions.TimeProvider.Testing | `FakeTimeProvider` for time-dependent tests |
| Microsoft.EntityFrameworkCore.Sqlite | Real SQLite databases for persistence tests |
| Microsoft.EntityFrameworkCore.InMemory | EF Core in-memory provider |
| coverlet.collector | Code coverage |
| Microsoft.NET.Test.Sdk | VS Test platform |
| xunit.runner.visualstudio | IDE test discovery |
| Anthropic | Anthropic client types for factory tests |
| Microsoft.Extensions.Configuration.UserSecrets | User secrets for integration tests |
