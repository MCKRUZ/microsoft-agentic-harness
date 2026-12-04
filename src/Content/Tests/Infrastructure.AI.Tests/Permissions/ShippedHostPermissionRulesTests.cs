using Application.AI.Common.Interfaces.Permissions;
using Application.AI.Common.Interfaces.Tools;
using Application.AI.Common.Services.Tools;
using Domain.AI.Permissions;
using Domain.Common.Config;
using Domain.Common.Config.AI.Permissions;
using FluentAssertions;
using Application.AI.Common.Interfaces.Governance;
using Application.Core.Permissions;
using Infrastructure.AI.Permissions;
using Infrastructure.AI.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Tests.Common;
using Xunit;

namespace Infrastructure.AI.Tests.Permissions;

/// <summary>
/// Starts the permission settings of each host's COMMITTED <c>appsettings.json</c> and resolves file-system
/// calls against them. The shipped hosts grant nothing beyond their tier defaults: they once carried tier
/// <c>ToolOverrides</c> set to <c>Allow</c> (<c>query_knowledge_graph</c>, and <c>file_system_read</c>, which named
/// no tool at all), which never took effect because a tier override can only tighten. This keeps a setting that
/// silently does nothing out of the shipped files, and keeps the template from granting reads by default.
/// </summary>
public sealed class ShippedHostPermissionRulesTests
{
    public static TheoryData<string> Hosts => new()
    {
        "Presentation.AgentHub",
        "Presentation.ConsoleUI",
        "Presentation.EvalRunner",
        "Presentation.FoundryHost",
    };

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task CommittedAppSettings_StartWithoutAPermissionWarning(string host)
    {
        var monitor = Mock.Of<IOptionsMonitor<AppConfig>>(m => m.CurrentValue == Load(host));
        var logger = new Mock<ILogger<PermissionRulesConfigValidator>>();

        await new PermissionRulesConfigValidator(ToolServices(), monitor, logger.Object)
            .Invoking(v => v.StartAsync(CancellationToken.None)).Should().NotThrowAsync();

        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task CommittedAppSettings_GrantASupervisedAgentNoFileAccessWithoutAsking(string host)
    {
        var resolver = Resolver(Mock.Of<IOptionsMonitor<AppConfig>>(m => m.CurrentValue == Load(host)));

        var read = await resolver.ResolvePermissionAsync(
            "any-agent", "file_system", ToolCallOperation.Of("read", new Dictionary<string, object?> { ["path"] = "src" }));
        var write = await resolver.ResolvePermissionAsync(
            "any-agent", "file_system", ToolCallOperation.Of("write", new Dictionary<string, object?> { ["path"] = "src" }));

        read.Behavior.Should().Be(PermissionBehaviorType.Ask);
        write.Behavior.Should().Be(PermissionBehaviorType.Ask);
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task CommittedAppSettings_WithTheGuidesReadOnlyRules_AllowReadsAndRefuseEverythingElse(string host)
    {
        // The guide's sample applied to a real host's settings, not only to the governance fixture's own tiers:
        // the host's tier defaults must not turn the granted read into a prompt or let a write through.
        var config = Load(host);
        config.AI.Permissions.Rules = Rules(ReadOnlyFileRules.For(ReadOnlyFileRules.ReviewBot));
        var resolver = Resolver(Mock.Of<IOptionsMonitor<AppConfig>>(m => m.CurrentValue == config));

        var verdicts = new Dictionary<string, PermissionBehaviorType>();
        foreach (var operation in new[] { "read", "list", "search", "exists", "write", "delete" })
            verdicts[operation] = (await resolver.ResolvePermissionAsync(
                ReadOnlyFileRules.ReviewBot, "file_system",
                ToolCallOperation.Of(operation, new Dictionary<string, object?> { ["path"] = "src" }))).Behavior;

        verdicts.Should().Equal(new Dictionary<string, PermissionBehaviorType>
        {
            ["read"] = PermissionBehaviorType.Allow,
            ["list"] = PermissionBehaviorType.Allow,
            ["search"] = PermissionBehaviorType.Allow,
            ["exists"] = PermissionBehaviorType.Allow,
            ["write"] = PermissionBehaviorType.Deny,
            ["delete"] = PermissionBehaviorType.Deny,
        });
    }

    private static List<PermissionRuleConfig> Rules(string json) =>
        new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes($$"""{ "Rules": {{json}} }""")))
            .Build().GetSection("Rules").Get<List<PermissionRuleConfig>>()!;

    private static AppConfig Load(string host)
    {
        var path = RepoRoot.Combine("src", "Content", "Presentation", host, "appsettings.json");
        File.Exists(path).Should().BeTrue($"the committed settings for {host} must exist for this check to mean anything");

        var config = new ConfigurationBuilder().AddJsonFile(path).Build().GetSection("AppConfig").Get<AppConfig>()!;

        // Every agent runs Supervised here, the tier where an ungranted read would be asked about. Hosts that
        // default to Autonomous allow reads regardless, which would make the check vacuous.
        config.AI.Permissions.DefaultAutonomyLevel = "Supervised";
        return config;
    }

    private static IServiceProvider ToolServices()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<ITool>("file_system", new FileSystemTool(Mock.Of<IFileSystemService>()));
        var tools = services.BuildServiceProvider();
        services.AddSingleton(new FirstPartyToolLookup(tools, new HashSet<string> { "file_system" }));
        return services.BuildServiceProvider();
    }

    private static ThreePhasePermissionResolver Resolver(IOptionsMonitor<AppConfig> monitor)
    {
        IPermissionRuleProvider[] providers =
        [
            new AutonomyTierRuleProvider(
                Mock.Of<IAutonomyTierResolver>(), monitor, NullLogger<AutonomyTierRuleProvider>.Instance),
            new ConfigBasedRuleProvider(monitor, NullLogger<ConfigBasedRuleProvider>.Instance)
        ];

        return new ThreePhasePermissionResolver(
            providers, new SafetyGateRegistry(monitor), new GlobPatternMatcher(), Mock.Of<IDenialTracker>(),
            monitor, NullLogger<ThreePhasePermissionResolver>.Instance);
    }
}
