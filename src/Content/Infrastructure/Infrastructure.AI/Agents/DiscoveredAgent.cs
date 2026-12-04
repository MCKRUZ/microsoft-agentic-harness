using Domain.AI.Agents;
using Domain.AI.Skills;

namespace Infrastructure.AI.Agents;

/// <summary>
/// An agent and its own skills. They are kept or removed together, because an agent missing one of its
/// own skills could use a global skill with the same id instead.
/// </summary>
/// <param name="Definition">What was read from <c>AGENT.md</c>.</param>
/// <param name="OwnSkills">
/// The skills directly under the agent's <c>skills</c> folder. Two can have the same id.
/// </param>
internal sealed record DiscoveredAgent(AgentDefinition Definition, IReadOnlyList<SkillDefinition> OwnSkills);
