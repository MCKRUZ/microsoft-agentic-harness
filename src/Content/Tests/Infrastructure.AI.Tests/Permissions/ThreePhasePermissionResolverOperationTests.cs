using Application.AI.Common.Interfaces.Permissions;
using Domain.AI.Permissions;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using Domain.Common.Config.AI.Permissions;
using FluentAssertions;
using Infrastructure.AI.Permissions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests.Permissions;

/// <summary>
/// How the resolver matches operation-scoped rules and runs path safety gates against the
/// <see cref="ToolCallOperation"/> a call carries, including the states where governance could not read
/// the operation or the parameters.
/// </summary>
public sealed class ThreePhasePermissionResolverOperationTests
{
    private static readonly IReadOnlyDictionary<string, object?> NoParameters = new Dictionary<string, object?>();

    private readonly Mock<IDenialTracker> _denialTracker = new();
    private readonly IOptionsMonitor<AppConfig> _options =
        Mock.Of<IOptionsMonitor<AppConfig>>(o => o.CurrentValue == new AppConfig
        {
            AI = new AIConfig { Permissions = new PermissionsConfig { DenialRateLimitThreshold = 3 } }
        });

    private ThreePhasePermissionResolver Resolver(params ToolPermissionRule[] rules)
    {
        var provider = new Mock<IPermissionRuleProvider>();
        provider.Setup(p => p.GetRulesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(rules);

        return new ThreePhasePermissionResolver(
            [provider.Object],
            new SafetyGateRegistry(_options),
            new GlobPatternMatcher(),
            _denialTracker.Object,
            _options,
            NullLogger<ThreePhasePermissionResolver>.Instance);
    }

    private static ToolPermissionRule Rule(string tool, string? operation, PermissionBehaviorType behavior,
        bool baseline = false) =>
        new(tool, operation, behavior, PermissionRuleSource.ProjectSettings, Priority: 0,
            IsAuthoritativeBaseline: baseline);

    private static readonly ToolPermissionRule AllowEverything = Rule("*", null, PermissionBehaviorType.Allow);

    [Fact]
    public async Task OperationScopedDeny_MatchesTheNamedOperation()
    {
        var resolver = Resolver(AllowEverything, Rule("file_system", "write", PermissionBehaviorType.Deny));

        var decision = await resolver.ResolvePermissionAsync(
            "agent", "file_system", ToolCallOperation.Of("write", NoParameters));

        decision.Behavior.Should().Be(PermissionBehaviorType.Deny);
    }

    [Fact]
    public async Task OperationScopedDeny_UnreadableOperation_Matches()
    {
        // The tool's binding may still read "write" out of a shape governance could not.
        var resolver = Resolver(AllowEverything, Rule("file_system", "write", PermissionBehaviorType.Deny));

        var decision = await resolver.ResolvePermissionAsync(
            "agent", "file_system", ToolCallOperation.WithUnreadableName(NoParameters));

        decision.Behavior.Should().Be(PermissionBehaviorType.Deny);
    }

    [Fact]
    public async Task OperationScopedAllow_UnreadableOperation_DoesNotMatch()
    {
        var resolver = Resolver(Rule("file_system", "read", PermissionBehaviorType.Allow));

        var decision = await resolver.ResolvePermissionAsync(
            "agent", "file_system", ToolCallOperation.WithUnreadableName(NoParameters));

        decision.Behavior.Should().Be(PermissionBehaviorType.Ask);
    }

    [Fact]
    public async Task OperationScopedDeny_CallWithNoOperation_DoesNotMatch()
    {
        // "No operation" is a fact about the call (a capability gate, an MCP tool), not an unknown.
        var resolver = Resolver(AllowEverything, Rule("*", "delete", PermissionBehaviorType.Deny));

        var decision = await resolver.ResolvePermissionAsync("agent", "llm_call", ToolCallOperation.Of(null, NoParameters));

        decision.Behavior.Should().Be(PermissionBehaviorType.Allow);
    }

    [Fact]
    public async Task OperationScopedDeny_OperationThatLowerCasesToTheNamedOne_Matches()
    {
        // Several tools dispatch on operation.ToLowerInvariant(). The Kelvin sign (U+212A) lower-cases to a
        // plain "k" there, but an ordinal case-insensitive comparison does not equate the two.
        const string disguised = "KILL";
        disguised.ToLowerInvariant().Should().Be("kill", "premise: a tool that lower-cases would run it as kill");
        string.Equals(disguised, "kill", StringComparison.OrdinalIgnoreCase)
            .Should().BeFalse("premise: a plain case-insensitive match would miss it");
        var resolver = Resolver(AllowEverything, Rule("process_tool", "kill", PermissionBehaviorType.Deny));

        var decision = await resolver.ResolvePermissionAsync(
            "agent", "process_tool", ToolCallOperation.Of(disguised, NoParameters));

        decision.Behavior.Should().Be(PermissionBehaviorType.Deny);
    }

    [Theory]
    [InlineData("read", PermissionBehaviorType.Allow)]
    [InlineData("write", PermissionBehaviorType.Deny)]
    public async Task Baselines_AnOperationRuleOutranksAWholeToolRuleOnTheSameTool(
        string operation, PermissionBehaviorType expected)
    {
        // "Deny file_system, except reads" is a deliberate decision about one operation, so it wins.
        var resolver = Resolver(
            Rule("*", null, PermissionBehaviorType.Ask),
            Rule("file_system", null, PermissionBehaviorType.Deny, baseline: true),
            Rule("file_system", "read", PermissionBehaviorType.Allow, baseline: true));

        var decision = await resolver.ResolvePermissionAsync(
            "agent", "file_system", ToolCallOperation.Of(operation, NoParameters));

        decision.Behavior.Should().Be(expected);
    }

    [Fact]
    public async Task Baselines_ACatchAllOperationRanksLikeAWholeToolRule_SoTheDenyStillWins()
    {
        // A "*" operation names no particular operation. Ranking it above a whole-tool Deny would let
        // { file_system, ["*"], Allow } quietly cancel { file_system, Deny }.
        var resolver = Resolver(
            Rule("*", null, PermissionBehaviorType.Ask),
            Rule("file_system", null, PermissionBehaviorType.Deny, baseline: true),
            Rule("file_system", "*", PermissionBehaviorType.Allow, baseline: true));

        var decision = await resolver.ResolvePermissionAsync(
            "agent", "file_system", ToolCallOperation.Of("write", NoParameters));

        decision.Behavior.Should().Be(PermissionBehaviorType.Deny);
    }

    [Fact]
    public async Task OperationBaselineAllow_BeatsTheTierCatchAllAsk()
    {
        var resolver = Resolver(
            Rule("*", null, PermissionBehaviorType.Ask),
            Rule("file_system", "read", PermissionBehaviorType.Allow, baseline: true));

        var decision = await resolver.ResolvePermissionAsync(
            "agent", "file_system", ToolCallOperation.Of("read", NoParameters));

        decision.Behavior.Should().Be(PermissionBehaviorType.Allow);
    }

    [Fact]
    public async Task SafetyGate_SeesTheOperationParameters()
    {
        var resolver = Resolver(AllowEverything);
        var parameters = new Dictionary<string, object?> { ["path"] = "home/.ssh/id_rsa" };

        var decision = await resolver.ResolvePermissionAsync(
            "agent", "file_system", ToolCallOperation.Of("read", parameters));

        decision.Behavior.Should().Be(PermissionBehaviorType.Ask);
        decision.Reason.Should().Contain("Safety gate");
    }

    [Fact]
    public async Task SafetyGate_UnreadableParameters_Asks()
    {
        // Parameters governance could not read may still name a protected path once the tool binds them.
        var resolver = Resolver(AllowEverything);

        var decision = await resolver.ResolvePermissionAsync(
            "agent", "file_system", ToolCallOperation.Of("read", parameters: null));

        decision.Behavior.Should().Be(PermissionBehaviorType.Ask);
        decision.Reason.Should().Contain("Safety gate");
    }

    [Fact]
    public async Task CapabilityGateWithNoCallShape_IsNotTreatedAsUnreadable()
    {
        var resolver = Resolver(AllowEverything);

        var decision = await resolver.ResolvePermissionAsync("agent", "llm_call");

        decision.Behavior.Should().Be(PermissionBehaviorType.Allow);
    }

    [Fact]
    public async Task RateLimit_IsCheckedForTheCallsOperation()
    {
        var resolver = Resolver(AllowEverything);

        await resolver.ResolvePermissionAsync("agent", "file_system", ToolCallOperation.Of("write", NoParameters));

        _denialTracker.Verify(d => d.IsRateLimited("agent", "file_system", "write"), Times.Once);
    }
}
