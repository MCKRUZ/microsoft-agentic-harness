namespace Domain.Common.Config.AI.Permissions;

/// <summary>
/// Configuration for the permission system controlling tool and file access approvals.
/// Bound from <c>AppConfig:AI:Permissions</c> in appsettings.json.
/// </summary>
/// <remarks>
/// <para>
/// The permission system evaluates each tool invocation against configured rules.
/// When no rule matches, <see cref="DefaultBehavior"/> determines the action.
/// Repeated denials for the same pattern trigger automatic denial via
/// <see cref="DenialRateLimitThreshold"/>.
/// </para>
/// </remarks>
public class PermissionsConfig
{
    /// <summary>
    /// Gets or sets the default behavior when no permission rule matches a tool invocation.
    /// Valid values: "Allow", "Ask", "Deny".
    /// </summary>
    public string DefaultBehavior { get; set; } = "Ask";

    /// <summary>
    /// Gets or sets the number of consecutive denials for the same pattern before
    /// the system automatically denies future matching requests without prompting.
    /// </summary>
    public int DenialRateLimitThreshold { get; set; } = 3;

    /// <summary>
    /// Gets or sets the list of file system paths that always require explicit user approval,
    /// regardless of other permission rules. Matches are prefix-based.
    /// </summary>
    public IReadOnlyList<string> SafetyGatePaths { get; set; } = [".git/", ".claude/", ".ssh/", ".env"];

    /// <summary>
    /// Gets or sets the maximum number of subcommands evaluated during pattern matching.
    /// Acts as a safeguard against ReDoS (Regular Expression Denial of Service) when
    /// evaluating complex permission patterns.
    /// </summary>
    public int MaxSubcommandLimit { get; set; } = 50;

    /// <summary>
    /// Default autonomy level assigned to agents that don't specify one in their
    /// SubagentDefinition. Valid values: "Restricted", "Supervised", "Autonomous".
    /// </summary>
    public string DefaultAutonomyLevel { get; set; } = "Supervised";

    /// <summary>
    /// Per-tier policy overrides keyed by autonomy level name.
    /// Each entry defines the default behavior and tool overrides for that tier.
    /// </summary>
    public Dictionary<string, AutonomyTierPolicyConfig> TierPolicies { get; set; } = new();

    /// <summary>
    /// Configured tool permission rules, each naming agents, a tool, its operations and a behavior.
    /// The way to grant or refuse individual operations of a tool for an agent. See
    /// <see cref="PermissionRuleConfig"/> for the shape and how these rules rank against the tier default.
    /// </summary>
    public IReadOnlyList<PermissionRuleConfig> Rules { get; set; } = [];

    /// <summary>
    /// Graded autonomy configuration (PR-4) layered on top of <see cref="TierPolicies"/>.
    /// Off by default — when enabled, the gate resolver consults
    /// <c>IAutonomyDecisionEvaluator</c> for per-environment and per-skill rules
    /// instead of using the static PR-2 mapping.
    /// </summary>
    public GradedAutonomyConfig GradedAutonomy { get; set; } = new();
}
