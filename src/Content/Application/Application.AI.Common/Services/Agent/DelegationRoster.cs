namespace Application.AI.Common.Services.Agent;

/// <summary>
/// Publishes the open orchestrated run's delegation restriction to everything that run calls: the
/// <c>delegate_task</c> tool, which refuses unlisted targets with a message the model can act on, and the
/// supervisor, which refuses them again before any agent is built.
/// </summary>
/// <remarks>
/// <para>
/// An orchestrated task names the agents its orchestrator may hand work to. Without a restriction,
/// <c>delegate_task</c> can reach any registered peer or let the supervisor pick a built-in profile by
/// capability. The orchestrated-task handler calls <see cref="Begin"/> around its run; while that run is
/// open, only its listed agents can receive delegated work, at every depth.
/// </para>
/// <para>
/// The run travels with the async flow, as <c>ToolAdmissionAccessor</c>'s pipeline does, not with a DI
/// scope. A restriction therefore lasts for exactly one run: a caller that runs several orchestrated tasks
/// in one request gets a fresh list and a fresh record for each, and nothing after the run is held to its
/// list. A helper that opens a fresh DI scope (a tool that dispatches through its own mediator scope, for
/// example) still inherits the restriction instead of starting unrestricted.
/// </para>
/// <para>
/// With no run open, nothing is restricted and nothing is recorded: an ordinary conversation's
/// delegations are unchanged.
/// </para>
/// </remarks>
public static class DelegationRoster
{
    private static readonly AsyncLocal<DelegationRun?> s_current = new();

    /// <summary>The run open on this async flow, or <see langword="null"/> when none is.</summary>
    public static DelegationRun? Current => s_current.Value;

    /// <summary>
    /// Opens a run limited to <paramref name="allowedAgents"/>. An empty list allows no delegation.
    /// Dispose the returned run when the orchestrator has finished.
    /// </summary>
    /// <param name="allowedAgents">Agent ids exactly as registered; matched without regard to case.</param>
    /// <returns>The open run, which collects that run's delegation outcomes.</returns>
    /// <exception cref="InvalidOperationException">
    /// A run is already open on this flow. Opening a second one would replace its list, so an inner run
    /// could widen what the outer run allowed; refusing keeps the restriction fail-closed.
    /// </exception>
    public static DelegationRun Begin(IReadOnlyList<string> allowedAgents)
    {
        ArgumentNullException.ThrowIfNull(allowedAgents);
        if (s_current.Value is not null)
            throw new InvalidOperationException("A delegation run is already open on this flow.");

        var run = new DelegationRun([.. allowedAgents]);
        run.SetRestore(AmbientScope.Begin(s_current, run));
        return run;
    }
}
