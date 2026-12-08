namespace Domain.AI.SkillEvidence;

/// <summary>
/// One skill declared on the agent for a turn, with the version of its <c>SKILL.md</c> the turn ran
/// against and how strongly the turn can be attributed to it.
/// </summary>
/// <param name="SkillId">The skill's identifier (<c>SkillDefinition.Id</c>).</param>
/// <param name="ContentHash">
/// SHA-256 of the <c>SKILL.md</c> text the skill was parsed from (<c>SkillDefinition.ContentHash</c>), or
/// <see langword="null"/> when the skill was not built from document text or is no longer registered.
/// Evidence whose hash differs from the skill's current hash was recorded against an older version.
/// </param>
/// <param name="Exposure">How strongly the turn can be attributed to this skill.</param>
public sealed record SkillEvidenceSkill(string SkillId, string? ContentHash, SkillExposure Exposure);
