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
/// Tests for <see cref="ConfigBasedRuleProvider"/>: how each <c>AppConfig:AI:Permissions:Rules</c> entry
/// becomes resolver rules, and which agents it applies to.
/// </summary>
public sealed class ConfigBasedRuleProviderTests
{
    private static ConfigBasedRuleProvider Provider(params PermissionRuleConfig[] rules)
    {
        var appConfig = new AppConfig { AI = new AIConfig { Permissions = new PermissionsConfig { Rules = rules } } };
        var options = Mock.Of<IOptionsMonitor<AppConfig>>(o => o.CurrentValue == appConfig);
        return new ConfigBasedRuleProvider(options, NullLogger<ConfigBasedRuleProvider>.Instance);
    }

    private static PermissionRuleConfig ReadRule(params string[] agents) => new()
    {
        Agents = agents,
        Tool = "file_system",
        Operations = ["read", "list"],
        Behavior = "Allow"
    };

    [Fact]
    public void Source_IsProjectSettings()
    {
        Provider().Source.Should().Be(PermissionRuleSource.ProjectSettings);
    }

    [Fact]
    public async Task GetRulesAsync_NoRulesConfigured_ReturnsEmpty()
    {
        var rules = await Provider().GetRulesAsync("agent-1");

        rules.Should().BeEmpty();
    }

    [Fact]
    public async Task GetRulesAsync_RuleWithOperations_EmitsOneAuthoritativeBaselinePerOperation()
    {
        // Authoritative, so the resolver weighs it against the tier's catch-all by specificity instead of
        // letting the catch-all Ask pre-empt it, which would make every configured Allow dead.
        var rules = await Provider(ReadRule()).GetRulesAsync("agent-1");

        rules.Should().BeEquivalentTo(new[]
        {
            new ToolPermissionRule("file_system", "read", PermissionBehaviorType.Allow,
                PermissionRuleSource.ProjectSettings, Priority: 0, IsAuthoritativeBaseline: true),
            new ToolPermissionRule("file_system", "list", PermissionBehaviorType.Allow,
                PermissionRuleSource.ProjectSettings, Priority: 0, IsAuthoritativeBaseline: true)
        });
    }

    [Fact]
    public async Task GetRulesAsync_RuleWithoutOperations_NamesEveryOperation()
    {
        var rule = new PermissionRuleConfig { Tool = "git_push", Behavior = "Deny" };

        var rules = await Provider(rule).GetRulesAsync("agent-1");

        rules.Should().ContainSingle().Which.OperationPattern.Should().BeNull();
    }

    [Fact]
    public async Task GetRulesAsync_SeveralEntries_KeepTheirConfiguredOrderAsPriority()
    {
        var rules = await Provider(ReadRule(), new PermissionRuleConfig { Tool = "*", Behavior = "Deny" })
            .GetRulesAsync("agent-1");

        rules.Select(r => r.Priority).Should().Equal(0, 0, 1);
    }

    [Theory]
    [InlineData("code-review-bot", 2)]
    [InlineData("CODE-REVIEW-BOT", 2)]
    [InlineData("some-other-agent", 0)]
    public async Task GetRulesAsync_RuleScopedToAgents_AppliesOnlyToThoseAgents(string agentId, int expected)
    {
        var rules = await Provider(ReadRule("code-review-bot")).GetRulesAsync(agentId);

        rules.Should().HaveCount(expected);
    }

    [Fact]
    public async Task GetRulesAsync_RuleNamingNoAgents_AppliesToEveryAgent()
    {
        var rules = await Provider(ReadRule()).GetRulesAsync("any-agent-at-all");

        rules.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetRulesAsync_UnreadableBehavior_IsTreatedAsDeny()
    {
        // The boot validator refuses this, but a hot reload can still deliver it. A misspelled "Deny"
        // must not become a silent no-op, so the unknown value fails closed.
        var rule = new PermissionRuleConfig { Tool = "file_system", Operations = ["write"], Behavior = "Denny" };

        var rules = await Provider(rule).GetRulesAsync("agent-1");

        rules.Should().ContainSingle().Which.Behavior.Should().Be(PermissionBehaviorType.Deny);
    }

    [Fact]
    public async Task GetRulesAsync_ConfigReloaded_ReflectsTheCurrentRules()
    {
        var permissions = new PermissionsConfig();
        var appConfig = new AppConfig { AI = new AIConfig { Permissions = permissions } };
        var options = Mock.Of<IOptionsMonitor<AppConfig>>(o => o.CurrentValue == appConfig);
        var provider = new ConfigBasedRuleProvider(options, NullLogger<ConfigBasedRuleProvider>.Instance);

        permissions.Rules = [ReadRule()];
        var rules = await provider.GetRulesAsync("agent-1");

        rules.Should().HaveCount(2);
    }
}
