namespace Domain.Common.Config.AI.Permissions;

/// <summary>
/// Configuration for a single autonomy tier's permission policy.
/// Bound from <c>AppConfig:AI:Permissions:TierPolicies:{TierName}</c>.
/// </summary>
public class AutonomyTierPolicyConfig
{
    /// <summary>
    /// Default permission behavior for this tier. Valid values: "Allow", "Ask", "Deny".
    /// Restricted and Supervised default to "Ask"; Autonomous defaults to "Allow".
    /// </summary>
    public string DefaultBehavior { get; set; } = "Ask";

    /// <summary>
    /// Per-tool behavior overrides within this tier. Key is tool name, value is behavior
    /// ("Allow", "Ask", "Deny"). An override can only tighten the tier: <c>Deny</c> refuses the tool, and
    /// <c>Ask</c> makes it need approval under a tier whose default is <c>Allow</c>.
    /// </summary>
    /// <remarks>
    /// An <c>Allow</c> override has no effect. The resolver checks Ask rules before Allow rules, so the
    /// tier's own catch-all <c>Ask</c> is found first, and under an <c>Allow</c> default the override is
    /// redundant. <c>PermissionRulesConfigValidator</c> warns about one at startup. To grant a tool or some
    /// of its operations, add an entry to <see cref="PermissionsConfig.Rules"/>.
    /// </remarks>
    public Dictionary<string, string>? ToolOverrides { get; set; }

    /// <summary>
    /// Controls agent behavior while an escalation is pending for this tier.
    /// Valid values: "Block" (agent waits for outcome) or "QueueAndContinue" (agent proceeds).
    /// Defaults to "Block" for safety.
    /// </summary>
    public string EscalationBehavior { get; set; } = "Block";
}
