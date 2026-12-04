using Application.AI.Common.Interfaces.Permissions;
using Application.AI.Common.Interfaces.Tools;
using Application.AI.Common.Services.Tools;
using Domain.AI.Permissions;
using Domain.Common.Config;
using FluentAssertions;
using Application.AI.Common.Interfaces.Governance;
using Application.Core.Permissions;
using Infrastructure.AI.Permissions;
using Infrastructure.AI.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Tests.Common;
using Xunit;

namespace Infrastructure.AI.Tests.Permissions;

/// <summary>
/// Resolves file-system calls against each host's COMMITTED <c>appsettings.json</c>, so the claim "the shipped
/// hosts let a Supervised agent read files without asking" is checked against the real files. Those hosts
/// once expressed it as a <c>file_system_read</c> tier override, which named no tool and could not grant in
/// any case; this keeps the replacement from drifting back into a setting that silently does nothing.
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
    public async Task CommittedAppSettings_StartAndLetASupervisedAgentReadButNotWriteFiles(string host)
    {
        var config = Load(host);
        config.AI.Permissions.Rules.Should().NotBeEmpty("this check is vacuous without a configured rule");
        var monitor = Mock.Of<IOptionsMonitor<AppConfig>>(m => m.CurrentValue == config);

        await new PermissionRulesConfigValidator(ToolServices(), monitor, NullLogger<PermissionRulesConfigValidator>.Instance)
            .Invoking(v => v.StartAsync(CancellationToken.None)).Should().NotThrowAsync();

        var resolver = Resolver(monitor);
        var read = await resolver.ResolvePermissionAsync(
            "any-agent", "file_system", ToolCallOperation.Of("read", new Dictionary<string, object?> { ["path"] = "src" }));
        var write = await resolver.ResolvePermissionAsync(
            "any-agent", "file_system", ToolCallOperation.Of("write", new Dictionary<string, object?> { ["path"] = "src" }));

        read.Behavior.Should().Be(PermissionBehaviorType.Allow);
        write.Behavior.Should().NotBe(PermissionBehaviorType.Allow, "the rule grants reads only; writes keep the tier default");
    }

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
