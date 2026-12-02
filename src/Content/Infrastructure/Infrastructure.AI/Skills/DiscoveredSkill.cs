using Domain.AI.Skills;

namespace Infrastructure.AI.Skills;

/// <summary>A skill, and the folder that decided which plugin owns it.</summary>
/// <param name="Definition">What was read from <c>SKILL.md</c>.</param>
/// <param name="RealFolder">
/// The folder it was read from, normalized while the sandbox allowed it. Normalizing can look up short
/// names on disk, so it must not be done again for a skill that cannot be checked right now.
/// </param>
internal sealed record DiscoveredSkill(SkillDefinition Definition, string RealFolder);
