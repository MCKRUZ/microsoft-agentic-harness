namespace Domain.AI.SkillEvidence;

/// <summary>
/// How a turn ended, as recorded on <see cref="SkillTurnEvidence"/>. Kept finer than success/failure so a
/// later proposal can leave out endings that say nothing about a skill (a cancelled turn, a missing
/// configuration value).
/// </summary>
public enum SkillEvidenceOutcome
{
    /// <summary>The turn completed without error. This is not proof the answer was good.</summary>
    Succeeded,

    /// <summary>The caller cancelled the turn. Not evidence about any skill.</summary>
    Cancelled,

    /// <summary>The turn could not run because of a configuration error. Not evidence about any skill.</summary>
    ConfigurationError,

    /// <summary>The turn failed with an internal error (including running past its time limit) whose
    /// cause is not recorded.</summary>
    InternalError
}
