namespace Tests.Common;

/// <summary>
/// The read-only file access the onboarding guide (chapter 11, "Give the agent its tool permissions") tells a
/// consumer to write in <c>AppConfig:AI:Permissions:Rules</c>: refuse the whole <c>file_system</c> tool, then allow
/// its four reading operations. The operation-specific <c>Allow</c> outranks the whole-tool <c>Deny</c> for those
/// four, and every other operation, including any the tool gains later, stays refused.
/// </summary>
/// <remarks>
/// Kept in one place so the governance end-to-end tests and the shipped-host tests check the exact JSON the guide
/// shows. Change the guide's sample whenever this changes.
/// </remarks>
public static class ReadOnlyFileRules
{
    /// <summary>The agent the guide's sample names.</summary>
    public const string ReviewBot = "code-review-bot";

    private const string Template = """
        [
          { "Agents": [ "{agent}" ], "Tool": "file_system", "Behavior": "Deny" },
          { "Agents": [ "{agent}" ], "Tool": "file_system",
            "Operations": [ "read", "list", "search", "exists" ], "Behavior": "Allow" }
        ]
        """;

    /// <summary>The rules as a JSON array, naming <paramref name="agent"/>.</summary>
    /// <param name="agent">The agent the rules apply to.</param>
    /// <returns>The JSON array to place under <c>Rules</c>.</returns>
    public static string For(string agent) => Template.Replace("{agent}", agent, StringComparison.Ordinal);
}
