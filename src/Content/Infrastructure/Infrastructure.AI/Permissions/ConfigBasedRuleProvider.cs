using Application.AI.Common.Interfaces.Permissions;
using Domain.AI.Permissions;
using Domain.Common.Config;
using Domain.Common.Config.AI.Permissions;
using Domain.Common.Helpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Infrastructure.AI.Permissions;

/// <summary>
/// Turns each entry of <c>AppConfig:AI:Permissions:Rules</c> (<see cref="PermissionRuleConfig"/>) into the
/// resolver rules it describes: one per named operation, or one for the whole tool when it names none.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Emitted as authoritative baselines.</strong> The autonomy tier contributes a catch-all
/// <c>*</c> rule for every agent. Were configured rules ordinary rules, that catch-all's <c>Ask</c> would be
/// found in the resolver's Ask phase before any configured <c>Allow</c> was looked at, and a consumer could
/// never grant anything. As baselines they are weighed against each other and against the other providers'
/// baselines by specificity, so a rule naming <c>file_system</c> and <c>read</c> decides that call. Plain
/// <c>Deny</c> rules from anywhere (a plugin's <c>DeniedTools</c>) and safety gates are resolved before
/// baselines and still win; a capability envelope still caps the result.
/// </para>
/// <para>
/// <strong>Priority is the entry's position</strong>, so between two entries that are equally specific
/// and equally restrictive, the one written first wins.
/// </para>
/// <para>
/// <strong>An unreadable behavior is a Deny.</strong> <c>PermissionRulesConfigValidator</c> refuses one at
/// startup, but configuration can be reloaded while the host runs. A misspelt <c>Deny</c> must not quietly
/// become no rule at all, so it fails closed and is logged.
/// </para>
/// <para>
/// Read from the live configuration on every call, so a reload applies to the next tool call.
/// </para>
/// </remarks>
public sealed class ConfigBasedRuleProvider : IPermissionRuleProvider
{
    private readonly IOptionsMonitor<AppConfig> _appConfig;
    private readonly ILogger<ConfigBasedRuleProvider> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ConfigBasedRuleProvider"/> class.
    /// </summary>
    /// <param name="appConfig">Application configuration containing permission rules.</param>
    /// <param name="logger">Logger for rules that cannot be read.</param>
    public ConfigBasedRuleProvider(IOptionsMonitor<AppConfig> appConfig, ILogger<ConfigBasedRuleProvider> logger)
    {
        _appConfig = appConfig;
        _logger = logger;
    }

    /// <inheritdoc />
    public PermissionRuleSource Source => PermissionRuleSource.ProjectSettings;

    /// <inheritdoc />
    public Task<IReadOnlyList<ToolPermissionRule>> GetRulesAsync(
        string agentId,
        CancellationToken cancellationToken = default)
    {
        var configured = _appConfig.CurrentValue.AI.Permissions.Rules;
        var rules = new List<ToolPermissionRule>();

        for (var index = 0; index < configured.Count; index++)
        {
            var entry = configured[index];
            if (!AppliesTo(entry, agentId))
                continue;

            var behavior = ReadBehavior(entry, index);
            string?[] operations = entry.Operations.Count == 0 ? [null] : [.. entry.Operations];
            foreach (var operation in operations)
                rules.Add(Rule(entry.Tool, operation, behavior, index));
        }

        return Task.FromResult<IReadOnlyList<ToolPermissionRule>>(rules);
    }

    private static bool AppliesTo(PermissionRuleConfig entry, string agentId) =>
        entry.Agents.Count == 0
        || entry.Agents.Any(agent => string.Equals(agent, agentId, StringComparison.OrdinalIgnoreCase));

    private PermissionBehaviorType ReadBehavior(PermissionRuleConfig entry, int index)
    {
        // By name only: a bare Enum.TryParse would also turn "0" into whichever behavior has that value.
        if (EnumNameHelper.TryParseName<PermissionBehaviorType>(entry.Behavior, out var behavior))
            return behavior;

        _logger.LogError(
            "Permission rule {Index} for tool '{Tool}' has unreadable Behavior '{Behavior}'; treating it as Deny",
            index, entry.Tool, entry.Behavior);
        return PermissionBehaviorType.Deny;
    }

    private static ToolPermissionRule Rule(string tool, string? operation, PermissionBehaviorType behavior, int index) =>
        new(tool, operation, behavior, PermissionRuleSource.ProjectSettings, Priority: index,
            IsAuthoritativeBaseline: true);
}
