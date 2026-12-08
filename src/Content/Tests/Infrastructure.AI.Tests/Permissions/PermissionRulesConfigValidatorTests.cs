using Application.AI.Common.Interfaces.Tools;
using Application.AI.Common.Services.Tools;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using Domain.Common.Config.AI.Permissions;
using FluentAssertions;
using Infrastructure.AI.Permissions;
using Infrastructure.AI.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests.Permissions;

/// <summary>
/// Tests for <see cref="PermissionRulesConfigValidator"/>: the host refuses to start on a permission rule
/// that cannot match what its author wrote, and warns about entries that are legal but have no effect.
/// </summary>
public sealed class PermissionRulesConfigValidatorTests
{
    private readonly Mock<ILogger<PermissionRulesConfigValidator>> _logger = new();

    private PermissionRulesConfigValidator Build(PermissionsConfig permissions)
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<ITool>("file_system", new FileSystemTool(Mock.Of<IFileSystemService>()));
        var provider = services.BuildServiceProvider();
        services.AddSingleton(new FirstPartyToolLookup(provider, new HashSet<string> { "file_system" }));
        var root = services.BuildServiceProvider();

        var appConfig = new AppConfig { AI = new AIConfig { Permissions = permissions } };
        return new PermissionRulesConfigValidator(
            root, Mock.Of<IOptionsMonitor<AppConfig>>(o => o.CurrentValue == appConfig), _logger.Object);
    }

    private static PermissionsConfig WithRules(params PermissionRuleConfig[] rules) => new() { Rules = rules };

    private static PermissionRuleConfig ReadOnlyRule() => new()
    {
        Agents = ["code-review-bot"], Tool = "file_system", Operations = ["read", "list"], Behavior = "Allow"
    };

    [Fact]
    public async Task StartAsync_TheDocumentedReadOnlyRules_Start()
    {
        var validator = Build(WithRules(
            ReadOnlyRule(),
            new PermissionRuleConfig { Agents = ["code-review-bot"], Tool = "file_system", Operations = ["write"], Behavior = "Deny" }));

        var start = () => validator.StartAsync(CancellationToken.None);

        await start.Should().NotThrowAsync();
    }

    [Fact]
    public async Task StartAsync_NoRules_Starts()
    {
        var start = () => Build(new PermissionsConfig()).StartAsync(CancellationToken.None);

        await start.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData("Denny")]
    [InlineData("")]
    [InlineData("0")]
    public async Task StartAsync_BehaviorThatIsNotAllowAskOrDeny_RefusesToStart(string behavior)
    {
        var rule = ReadOnlyRule();
        rule.Behavior = behavior;

        var start = () => Build(WithRules(rule)).StartAsync(CancellationToken.None);

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Rules[0]*Behavior*");
    }

    [Fact]
    public async Task StartAsync_OperationTheToolDoesNotHave_RefusesToStart()
    {
        // A misspelt operation matches nothing: a Deny on "wirte" would refuse nothing at all.
        var rule = new PermissionRuleConfig { Tool = "file_system", Operations = ["wirte"], Behavior = "Deny" };

        var start = () => Build(WithRules(rule)).StartAsync(CancellationToken.None);

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*has no operation 'wirte'*");
    }

    [Theory]
    [InlineData("*")]
    [InlineData(" ** ")]
    public async Task StartAsync_CatchAllOperation_RefusesToStart(string operation)
    {
        var rule = new PermissionRuleConfig { Tool = "file_system", Operations = [operation], Behavior = "Allow" };

        var start = () => Build(WithRules(rule)).StartAsync(CancellationToken.None);

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Operations contains '*'*");
    }

    [Fact]
    public async Task StartAsync_OperationInADifferentCase_Starts()
    {
        var rule = new PermissionRuleConfig { Tool = "file_system", Operations = ["WRITE"], Behavior = "Deny" };

        var start = () => Build(WithRules(rule)).StartAsync(CancellationToken.None);

        await start.Should().NotThrowAsync();
    }

    [Fact]
    public async Task StartAsync_BlankTool_RefusesToStart()
    {
        var rule = new PermissionRuleConfig { Tool = " ", Behavior = "Deny" };

        var start = () => Build(WithRules(rule)).StartAsync(CancellationToken.None);

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Tool is blank*");
    }

    [Fact]
    public async Task StartAsync_BlankAgentOrOperation_RefusesToStart()
    {
        var rule = new PermissionRuleConfig { Agents = [""], Tool = "file_system", Operations = [" "], Behavior = "Allow" };

        var start = () => Build(WithRules(rule)).StartAsync(CancellationToken.None);

        (await start.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("Agents contains a blank").And.Contain("Operations contains a blank");
    }

    [Fact]
    public async Task StartAsync_ToolThatIsNotFirstParty_WarnsAndStarts()
    {
        // It may be an MCP or plugin tool, which this check cannot see at startup.
        var rule = new PermissionRuleConfig { Tool = "github_create_issue", Behavior = "Deny" };

        await Build(WithRules(rule)).StartAsync(CancellationToken.None);

        VerifyWarning("github_create_issue");
    }

    [Fact]
    public async Task StartAsync_TierToolOverrideThatAllows_Warns()
    {
        var permissions = new PermissionsConfig
        {
            TierPolicies = new()
            {
                ["Supervised"] = new AutonomyTierPolicyConfig
                {
                    DefaultBehavior = "Ask",
                    ToolOverrides = new() { ["query_knowledge_graph"] = "Allow" }
                }
            }
        };

        await Build(permissions).StartAsync(CancellationToken.None);

        VerifyWarning("query_knowledge_graph");
    }

    private void VerifyWarning(string mentioning) =>
        _logger.Verify(l => l.Log(
            LogLevel.Warning,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains(mentioning)),
            It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
}
