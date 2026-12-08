namespace Domain.Common.Config.AI.Permissions;

/// <summary>
/// One configured tool permission rule: which agents it applies to, which tool and operations it names,
/// and what happens when a call matches. Bound from each entry of <c>AppConfig:AI:Permissions:Rules</c>.
/// </summary>
/// <remarks>
/// <para>
/// This is the place to say "this agent may use these operations of this tool, and not that one". For
/// example, a review agent that may only read files. The first entry refuses the whole tool; the second
/// names the reading operations, so it outranks the first for those, and any operation the tool gains
/// later stays refused:
/// </para>
/// <code>
/// "Rules": [
///   { "Agents": [ "code-review-bot" ], "Tool": "file_system", "Behavior": "Deny" },
///   { "Agents": [ "code-review-bot" ], "Tool": "file_system",
///     "Operations": [ "read", "list", "search", "exists" ], "Behavior": "Allow" }
/// ]
/// </code>
/// <para>
/// A configured rule takes precedence over the autonomy tier's default for the calls it names, in both
/// directions: an <c>Allow</c> here grants an operation the tier would otherwise ask about, and a
/// <c>Deny</c> refuses one the tier would allow. When several configured rules match one call, the one
/// naming the tool most narrowly wins, then the one naming an operation, then the most restrictive.
/// Safety gates, a plugin's <c>DeniedTools</c> and a capability envelope still apply on top.
/// </para>
/// <para>
/// Unlike <see cref="AutonomyTierPolicyConfig.ToolOverrides"/>, these rules can name operations and can
/// grant. A tier override is checked after the tier's catch-all default, so an <c>Allow</c> override never
/// changes the outcome; use a rule here to grant.
/// </para>
/// </remarks>
public class PermissionRuleConfig
{
    /// <summary>
    /// Gets or sets the agent ids this rule applies to, matched case-insensitively against the id the call
    /// runs under: for an agent turn, the agent id its request names; for an Execution API direct
    /// invocation, <c>direct-invoke:</c> followed by the caller's user id. Empty means every agent,
    /// direct invocations included.
    /// </summary>
    public IReadOnlyList<string> Agents { get; set; } = [];

    /// <summary>
    /// Gets or sets the tool this rule names: an exact tool name such as <c>file_system</c>, a trailing
    /// wildcard such as <c>git_*</c>, or <c>*</c> for every tool. Matched case-insensitively.
    /// </summary>
    public string Tool { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the operations of <see cref="Tool"/> this rule names, such as <c>read</c> or
    /// <c>write</c>. Empty means every operation, including calls that carry none.
    /// </summary>
    public IReadOnlyList<string> Operations { get; set; } = [];

    /// <summary>
    /// Gets or sets what happens when a call matches: <c>Allow</c>, <c>Ask</c> or <c>Deny</c>.
    /// </summary>
    public string Behavior { get; set; } = string.Empty;
}
