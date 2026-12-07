using Application.AI.Common.Services.Tools;
using Domain.AI.Permissions;
using Domain.Common.Config;
using Domain.Common.Config.AI.Permissions;
using Domain.Common.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Infrastructure.AI.Permissions;

/// <summary>
/// Startup check for <c>AppConfig:AI:Permissions:Rules</c>. Refuses to boot the host when a configured
/// permission rule cannot mean what its author intended, and warns about entries that are legal but
/// probably mistaken.
/// </summary>
/// <remarks>
/// <para>
/// A permission rule that silently fails to match is worse than no rule: the operator believes a control is
/// in place. The host therefore refuses to start when an entry has no tool, a behavior other than
/// <c>Allow</c>, <c>Ask</c> or <c>Deny</c>, a blank agent or operation, or names an operation that the named
/// first-party tool does not have (<c>"wirte"</c> would otherwise match nothing, and a Deny on it would
/// refuse nothing).
/// </para>
/// <para>
/// It warns, and still starts, when an exact tool name is not a first-party tool (it may be an MCP or
/// plugin tool, which this check cannot see at startup), and when an autonomy tier's
/// <see cref="AutonomyTierPolicyConfig.ToolOverrides"/> says <c>Allow</c>: a tier override is resolved after
/// the tier's own catch-all default, so an <c>Allow</c> there never changes an outcome. Granting belongs in
/// <see cref="PermissionsConfig.Rules"/>.
/// </para>
/// <para>
/// Runs once at startup. A reload that delivers a bad behavior is still handled safely at run time:
/// <see cref="ConfigBasedRuleProvider"/> treats it as <c>Deny</c>.
/// </para>
/// </remarks>
public sealed class PermissionRulesConfigValidator : IHostedService
{
    private readonly IServiceProvider _services;
    private readonly IOptionsMonitor<AppConfig> _config;
    private readonly ILogger<PermissionRulesConfigValidator> _logger;

    /// <summary>Initializes a new <see cref="PermissionRulesConfigValidator"/>.</summary>
    /// <param name="services">
    /// Used to resolve <see cref="FirstPartyToolLookup"/> when the check runs rather than at construction, so
    /// a container that enumerates hosted services without the tool registrations can still build this.
    /// </param>
    /// <param name="config">The application configuration holding the rules.</param>
    /// <param name="logger">Logger for warnings and the success line.</param>
    public PermissionRulesConfigValidator(
        IServiceProvider services,
        IOptionsMonitor<AppConfig> config,
        ILogger<PermissionRulesConfigValidator> logger)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(logger);

        _services = services;
        _config = config;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var permissions = _config.CurrentValue.AI.Permissions;
        WarnAboutAllowToolOverrides(permissions);

        if (permissions.Rules.Count == 0)
            return Task.CompletedTask;

        var tools = _services.GetService<FirstPartyToolLookup>();
        var errors = new List<string>();
        for (var index = 0; index < permissions.Rules.Count; index++)
            ValidateRule(permissions.Rules[index], index, tools, errors);

        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                "AppConfig:AI:Permissions:Rules has entries that cannot work as written and the host refuses to " +
                "start. Fix them and restart:\n - " + string.Join("\n - ", errors));
        }

        _logger.LogInformation("Validated {Count} configured permission rules.", permissions.Rules.Count);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void ValidateRule(PermissionRuleConfig rule, int index, FirstPartyToolLookup? tools, List<string> errors)
    {
        var where = $"Rules[{index}]";

        if (string.IsNullOrWhiteSpace(rule.Tool))
            errors.Add($"{where}: Tool is blank. Name a tool, a trailing wildcard such as 'git_*', or '*'.");

        if (!EnumNameHelper.TryParseName<PermissionBehaviorType>(rule.Behavior, out _))
            errors.Add($"{where}: Behavior '{rule.Behavior}' is not one of Allow, Ask or Deny.");

        if (rule.Agents.Any(string.IsNullOrWhiteSpace))
            errors.Add($"{where}: Agents contains a blank name. Leave Agents empty to mean every agent.");

        if (rule.Operations.Any(string.IsNullOrWhiteSpace))
            errors.Add($"{where}: Operations contains a blank name. Leave Operations empty to mean every operation.");

        if (rule.Operations.Any(op => !string.IsNullOrWhiteSpace(op) && op.Trim().All(c => c == '*')))
            errors.Add($"{where}: Operations contains '*'. Leave Operations empty to mean every operation.");

        if (!string.IsNullOrWhiteSpace(rule.Tool) && !rule.Tool.Contains('*'))
            CheckNamedTool(rule, where, tools, errors);
    }

    private void CheckNamedTool(PermissionRuleConfig rule, string where, FirstPartyToolLookup? tools, List<string> errors)
    {
        if (tools is null || !tools.RegisteredFirstPartyToolKeys.Contains(rule.Tool))
        {
            _logger.LogWarning(
                "Permission {Rule} names tool '{Tool}', which is not a first-party tool. It applies only if an MCP " +
                "server or plugin provides a tool of exactly that name.", where, rule.Tool);
            return;
        }

        var tool = tools.TryResolveLogged(rule.Tool, _logger, "to check the operations a permission rule names");
        if (tool is null)
            return;

        foreach (var operation in rule.Operations)
        {
            if (string.IsNullOrWhiteSpace(operation) || operation.Contains('*'))
                continue;

            if (!tool.SupportedOperations.Contains(operation, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add(
                    $"{where}: tool '{rule.Tool}' has no operation '{operation}'. Its operations are: " +
                    string.Join(", ", tool.SupportedOperations) + ".");
            }
        }
    }

    private void WarnAboutAllowToolOverrides(PermissionsConfig permissions)
    {
        foreach (var (tier, policy) in permissions.TierPolicies)
        {
            foreach (var (tool, behavior) in policy.ToolOverrides ?? [])
            {
                if (!EnumNameHelper.TryParseName<PermissionBehaviorType>(behavior, out var parsed)
                    || parsed != PermissionBehaviorType.Allow)
                {
                    continue;
                }

                _logger.LogWarning(
                    "TierPolicies:{Tier}:ToolOverrides:{Tool} is Allow, which has no effect: the tier's own default is " +
                    "resolved first. To grant the tool, add an entry to AppConfig:AI:Permissions:Rules.", tier, tool);
            }
        }
    }
}
