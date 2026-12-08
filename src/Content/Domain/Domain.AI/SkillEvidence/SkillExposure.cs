namespace Domain.AI.SkillEvidence;

/// <summary>
/// How strongly a turn's evidence can be attributed to one skill. Recorded per skill on every
/// <see cref="SkillTurnEvidence"/> so a later proposal can tell a skill the model actually reached for
/// from one that was merely available.
/// </summary>
/// <remarks>
/// Only what the turn boundary can observe is distinguished. A skill whose body is always in the prompt
/// and a skill held back for <c>load_skill</c> but never loaded both record <see cref="Declared"/>: the
/// turn result does not carry which skills were held back, so telling them apart would be a guess.
/// </remarks>
public enum SkillExposure
{
    /// <summary>The skill was declared on the agent for this turn. Attribution is weak: on an agent with
    /// several skills, every declared skill shares every outcome.</summary>
    Declared,

    /// <summary>The model called <c>load_skill</c> for this skill during the turn. Attribution is stronger:
    /// the model chose to read this skill's instructions.</summary>
    LoadedOnDemand
}
