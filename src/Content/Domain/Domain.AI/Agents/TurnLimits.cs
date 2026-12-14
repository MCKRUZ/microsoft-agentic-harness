namespace Domain.AI.Agents;

/// <summary>
/// The two limits on how much an agent may do while answering one message. Reaching either removes the agent's tools
/// so it gives its final answer.
/// </summary>
/// <remarks>
/// One value rather than two separate numbers because an agent is told both limits in one sentence: a context that
/// recorded one without the other would hold the agent to a limit it was never told.
/// </remarks>
/// <param name="MaxToolRounds">The rounds of tool calls allowed (<c>AgentFramework:MaxToolRoundsPerRequest</c>).</param>
/// <param name="MaxTurnTokens">
/// The tokens the message may spend across all its model calls, helpers run through a tool included
/// (<c>AgentFramework:DefaultTokenBudget</c>).
/// </param>
public sealed record TurnLimits(int MaxToolRounds, int MaxTurnTokens);
