using System.Collections.Immutable;

namespace Application.AI.Common.Services.Agent;

/// <summary>
/// The agents one request's run may delegate to, and what each delegation returned. Registered scoped,
/// so each request has its own.
/// </summary>
/// <remarks>
/// <para>
/// An orchestrated task names the agents its orchestrator may hand work to. The orchestrator delegates by
/// calling <c>delegate_task</c>, and that tool can otherwise reach any registered peer or let the
/// supervisor pick a built-in profile by capability. The orchestrated-task handler calls
/// <see cref="Restrict"/> before the run; the tool reads this roster from the calling request's scope and,
/// while it is restricted, refuses any target outside the list, including a capability-based pick.
/// </para>
/// <para>
/// The tool also records each top-level delegation here, so the handler can report what every helper
/// was asked and what it returned without parsing the conversation. A roster that was never restricted
/// records nothing: an ordinary conversation's delegations are unchanged.
/// </para>
/// </remarks>
public sealed class DelegationRoster
{
    private readonly object _gate = new();
    private ImmutableArray<string>? _allowedAgents;
    private ImmutableList<DelegationOutcome> _outcomes = [];

    /// <summary>Whether <see cref="Restrict"/> has been called for this request.</summary>
    public bool IsRestricted
    {
        get { lock (_gate) return _allowedAgents.HasValue; }
    }

    /// <summary>The agents delegation may target; empty when none may, or when the roster is not restricted.</summary>
    public IReadOnlyList<string> AllowedAgents
    {
        get { lock (_gate) return _allowedAgents ?? []; }
    }

    /// <summary>Every top-level delegation recorded so far, in the order they finished.</summary>
    public IReadOnlyList<DelegationOutcome> Outcomes
    {
        get { lock (_gate) return _outcomes; }
    }

    /// <summary>
    /// Limits this request's delegations to <paramref name="allowedAgents"/>. An empty list allows none.
    /// </summary>
    /// <param name="allowedAgents">Agent ids exactly as registered; matched without regard to case.</param>
    /// <exception cref="InvalidOperationException">The roster was already restricted for this request.</exception>
    public void Restrict(IReadOnlyList<string> allowedAgents)
    {
        ArgumentNullException.ThrowIfNull(allowedAgents);
        lock (_gate)
        {
            if (_allowedAgents.HasValue)
                throw new InvalidOperationException("The delegation roster is already restricted for this request.");
            _allowedAgents = [.. allowedAgents];
        }
    }

    /// <summary>
    /// Returns the listed agent id that <paramref name="targetAgent"/> names, or <see langword="null"/> when
    /// it names none of them (including when it is blank, which would otherwise mean a capability pick).
    /// </summary>
    /// <param name="targetAgent">The <c>target_agent</c> the model supplied.</param>
    public string? Match(string? targetAgent)
    {
        if (string.IsNullOrWhiteSpace(targetAgent))
            return null;

        var trimmed = targetAgent.Trim();
        return AllowedAgents.FirstOrDefault(a => a.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Records a finished delegation. Ignored while the roster is not restricted.</summary>
    /// <param name="outcome">What was delegated and what came back.</param>
    public void Record(DelegationOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        lock (_gate)
        {
            if (_allowedAgents.HasValue)
                _outcomes = _outcomes.Add(outcome);
        }
    }
}
