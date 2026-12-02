using Domain.Common.Config.AI.SkillEvidence;
using FluentValidation;

namespace Application.Core.Validation;

/// <summary>
/// Validates <see cref="SkillEvidenceConfig"/>: the store provider must name a registered keyed
/// implementation, the task-gist cap must be in range, and no contributing tenant id may be blank.
/// Auto-discovered via <c>AddValidatorsFromAssembly</c> and bound with <c>ValidateOnStart</c>, like the
/// sibling config validators.
/// </summary>
/// <remarks>
/// The gist cap has an upper bound on purpose: the gist is the one piece of user text a record keeps, so
/// raising the cap far enough would turn a short, redacted summary back into a transcript.
/// </remarks>
public sealed class SkillEvidenceConfigValidator : AbstractValidator<SkillEvidenceConfig>
{
    /// <summary>The largest task gist a deployment may configure.</summary>
    public const int MaxTaskGistChars = 1000;

    private static readonly string[] KnownStoreProviders = ["graph", "in_memory"];

    /// <summary>Initializes a new instance of the <see cref="SkillEvidenceConfigValidator"/> class.</summary>
    public SkillEvidenceConfigValidator()
    {
        RuleFor(x => x.StoreProvider)
            .NotEmpty().WithMessage("StoreProvider must be configured ('graph' or 'in_memory').")
            .Must(p => KnownStoreProviders.Contains(p))
            .WithMessage("StoreProvider must be one of: 'graph', 'in_memory'.");

        RuleFor(x => x.TaskGistMaxChars)
            .InclusiveBetween(1, MaxTaskGistChars)
            .WithMessage($"TaskGistMaxChars must be between 1 and {MaxTaskGistChars}.");

        RuleFor(x => x.ContributingTenants)
            .NotNull().WithMessage("ContributingTenants must not be null.");

        RuleForEach(x => x.ContributingTenants)
            .NotEmpty().WithMessage("ContributingTenants must not contain a blank tenant id.");
    }
}
