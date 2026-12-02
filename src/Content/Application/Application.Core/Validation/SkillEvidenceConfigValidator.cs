using Domain.Common.Config.AI.SkillEvidence;
using FluentValidation;

namespace Application.Core.Validation;

/// <summary>
/// Validates <see cref="SkillEvidenceConfig"/>: the store provider must name a registered keyed
/// implementation, the task-gist cap and retention period must be in range, and no contributing tenant id
/// may be blank.
/// Auto-discovered via <c>AddValidatorsFromAssembly</c> and bound with <c>ValidateOnStart</c>, like the
/// sibling config validators.
/// </summary>
/// <remarks>
/// The bounds live on <see cref="SkillEvidenceConfig"/> so the capture behavior can apply the same ones to
/// a configuration reloaded after startup, which this validator never sees.
/// </remarks>
public sealed class SkillEvidenceConfigValidator : AbstractValidator<SkillEvidenceConfig>
{
    private static readonly string[] KnownStoreProviders =
        [SkillEvidenceConfig.GraphStoreProvider, SkillEvidenceConfig.InMemoryStoreProvider];

    /// <summary>Initializes a new instance of the <see cref="SkillEvidenceConfigValidator"/> class.</summary>
    public SkillEvidenceConfigValidator()
    {
        RuleFor(x => x.StoreProvider)
            .NotEmpty().WithMessage("StoreProvider must be configured ('graph' or 'in_memory').")
            .Must(p => KnownStoreProviders.Contains(p))
            .WithMessage("StoreProvider must be one of: 'graph', 'in_memory'.");

        RuleFor(x => x.TaskGistMaxChars)
            .InclusiveBetween(1, SkillEvidenceConfig.MaxTaskGistChars)
            .WithMessage($"TaskGistMaxChars must be between 1 and {SkillEvidenceConfig.MaxTaskGistChars}.");

        RuleFor(x => x.RetentionDays)
            .InclusiveBetween(1, SkillEvidenceConfig.MaxRetentionDays)
            .WithMessage($"RetentionDays must be between 1 and {SkillEvidenceConfig.MaxRetentionDays}.");

        RuleFor(x => x.ContributingTenants)
            .NotNull().WithMessage("ContributingTenants must not be null.");

        RuleForEach(x => x.ContributingTenants)
            .NotEmpty().WithMessage("ContributingTenants must not contain a blank tenant id.");
    }
}
