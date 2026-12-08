using Domain.AI.Permissions;

namespace Application.AI.Common.Interfaces.Agent;

/// <summary>
/// Resolves whether a specific agent is permitted to use a specific tool.
/// Uses a 3-phase resolution algorithm: Deny gates -> Ask rules -> Allow rules.
/// </summary>
/// <remarks>
/// Implementation lives in Infrastructure. This interface enables
/// <c>IToolInvocationGovernor</c> to enforce agent-level tool ACLs on the live tool path without
/// depending on manifest parsing details.
/// </remarks>
public interface IToolPermissionService
{
    /// <summary>
    /// Resolves the full permission decision for a tool invocation, including the matched rule and reason.
    /// </summary>
    /// <param name="agentId">The agent requesting access.</param>
    /// <param name="toolName">The tool name or key.</param>
    /// <param name="call">
    /// The operation the call asks for and the parameters it passes to it. Operation-scoped rules match
    /// against its name and path safety gates inspect its parameters; see <see cref="ToolCallOperation"/>
    /// for how an unreadable name or unreadable parameters are treated. Null for a call with no operation
    /// and no data surface (a capability gate), which no operation-scoped rule and no safety gate matches.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A <see cref="PermissionDecision"/> containing the behavior, reason, and matched rule.</returns>
    ValueTask<PermissionDecision> ResolvePermissionAsync(
        string agentId,
        string toolName,
        ToolCallOperation? call = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks whether the specified agent is allowed to invoke the specified tool.
    /// Backward-compatible convenience wrapper over <see cref="ResolvePermissionAsync"/>.
    /// </summary>
    /// <param name="agentId">The agent requesting access.</param>
    /// <param name="toolName">The tool name or key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>true</c> if the agent may use the tool; <c>false</c> otherwise.</returns>
    ValueTask<bool> IsToolAllowedAsync(
        string agentId,
        string toolName,
        CancellationToken cancellationToken);
}
