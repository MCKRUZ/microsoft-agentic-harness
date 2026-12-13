namespace Application.AI.Common.Services.Agent;

/// <summary>One delegation a restricted <see cref="DelegationRoster"/> recorded.</summary>
/// <param name="AgentName">The agent id the work went to, as listed in the roster.</param>
/// <param name="Task">The task text the delegating agent wrote.</param>
/// <param name="Output">The helper's reply, or the failure reason when <paramref name="Success"/> is false.</param>
/// <param name="Success">Whether the delegation completed.</param>
public sealed record DelegationOutcome(string AgentName, string Task, string Output, bool Success);
