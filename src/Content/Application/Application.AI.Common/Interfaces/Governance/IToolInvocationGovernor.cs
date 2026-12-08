using Application.AI.Common.Interfaces.Escalation;
using Domain.AI.Governance;
using Domain.AI.Permissions;

namespace Application.AI.Common.Interfaces.Governance;

/// <summary>
/// Authorizes individual tool invocations on the agent's live tool-call path and records each
/// decision for the turn's <see cref="GovernanceTrace"/>.
/// </summary>
/// <remarks>
/// <para>
/// This closes the gap where the harness's tool governance (permission ACLs, graded-autonomy risk
/// gating, declarative policy, approval/escalation, capability enforcement) only ran on MediatR
/// <c>IToolRequest</c> commands — which the agent's autonomous tool calls never produce. The governor
/// runs that same logic at the one chokepoint every agent tool flows through (the converted
/// <see cref="Microsoft.Extensions.AI.AITool"/> invocation), so a risk check actually precedes
/// execution.
/// </para>
/// <para>
/// Scoped to one agent turn. The implementation reads the ambient <c>IAgentExecutionContext</c> for
/// the agent identity and writes every decision to the turn's <see cref="IGovernanceTraceRecorder"/>,
/// which is where the trail is read from and reset. This type decides; it does not remember.
/// </para>
/// </remarks>
public interface IToolInvocationGovernor
{
    /// <summary>
    /// Decides whether the named tool may execute. Records the decision on the turn trace.
    /// </summary>
    /// <param name="toolName">The tool the agent is attempting to invoke.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="arguments">
    /// The call arguments, when the caller has them. Used only to describe the specific invocation
    /// to a human when a verdict is routed for approval via <see cref="IToolApprovalRouter"/> —
    /// approving a tool <em>name</em> tells an approver nothing, approving a tool and its target
    /// tells them everything. No authorization decision is derived from this: the permission,
    /// risk, capability, envelope, and policy checks all key off the tool name alone, so passing
    /// arguments cannot change whether a call is allowed.
    /// </param>
    /// <param name="composition">
    /// The tool-composition findings that implicate this tool as a sink, when the caller has them —
    /// see <see cref="ToolCallAdmissionRequest.CompositionTaint"/>. Null when the caller did not stamp
    /// one (a plan step, the Execution API, or a turn where composition analysis found nothing), which
    /// the governor reads identically to an empty finding list.
    /// </param>
    /// <returns>
    /// An allow decision, or a deny decision carrying a model-facing message to return in place of
    /// the tool result. When enforcement is disabled the governor records the would-be decision but
    /// always returns <see cref="ToolInvocationDecision.Allow()"/>.
    /// </returns>
    /// <param name="resourceRequest">
    /// The paths/hosts this call actually requested (#418), when the caller extracted one — see
    /// <c>Domain.AI.Sandbox.ToolCallResourceRequest</c>'s remarks for why <see langword="null"/> and
    /// an empty request are not interchangeable. Forwarded to
    /// <c>ICapabilityEnforcer.EnforceAsync</c>, the only stage that reads it.
    /// </param>
    /// <param name="operation">
    /// The operation the call asks for and the parameters it passes to it, read by the dispatching code
    /// from the values it dispatches — see <see cref="ToolCallAdmissionRequest.Operation"/>. Forwarded to
    /// the permission resolver, where operation-scoped rules match against it and path safety gates
    /// inspect its parameters, and used to key repeated-denial tracking. Null for a capability gate
    /// such as <c>llm_call</c>, which has no operation and no data surface.
    /// </param>
    /// <remarks>
    /// <paramref name="arguments"/> is optional so the callers that authorize by capability name
    /// rather than by a model-supplied argument set — the plan-step executors — are unaffected.
    /// </remarks>
    ValueTask<ToolInvocationDecision> AuthorizeAsync(
        string toolName,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, object?>? arguments = null,
        ToolCompositionTaint? composition = null,
        Domain.AI.Sandbox.ToolCallResourceRequest? resourceRequest = null,
        ToolCallOperation? operation = null);
}

/// <summary>
/// The result of authorizing a single tool invocation.
/// </summary>
/// <param name="IsAllowed">Whether the tool may execute.</param>
/// <param name="DeniedMessage">
/// When denied, the message returned to the model in place of the tool result (the same string-result
/// shape the tool converter already uses for errors). Null when allowed.
/// </param>
public sealed record ToolInvocationDecision(bool IsAllowed, string? DeniedMessage = null)
{
    // An allow carries no per-call state, so one instance serves every call. This sits on the agent's
    // hot path and is now reached two to three times per permitted call (governor, then the observer
    // chain, then the composed helper), which is three identical allocations for a value that is
    // immutable and indistinguishable between calls.
    private static readonly ToolInvocationDecision AllowedDecision = new(true);

    /// <summary>
    /// The approval that permitted this call, when it was routed for human approval. Null for an
    /// allow that needed no approval — the common case, and why <see cref="Allow()"/> keeps
    /// returning the cached singleton rather than allocating here too.
    /// </summary>
    public ApprovedCall? ApprovedCall { get; init; }

    /// <summary>An allow decision.</summary>
    public static ToolInvocationDecision Allow() => AllowedDecision;

    /// <summary>An allow decision, stamped with the human approval that permitted it.</summary>
    public static ToolInvocationDecision Allow(ApprovedCall call) => new(true) { ApprovedCall = call };

    /// <summary>A deny decision carrying the model-facing explanation.</summary>
    public static ToolInvocationDecision Deny(string deniedMessage) => new(false, deniedMessage);
}
