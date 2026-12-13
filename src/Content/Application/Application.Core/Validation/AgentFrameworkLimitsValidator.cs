using Domain.Common.Config.AI;
using FluentValidation;

namespace Application.Core.Validation;

/// <summary>
/// Validates the agent limits in <see cref="AgentFrameworkConfig"/> at startup: the tool-round limit and the
/// Claude output limit must both be positive.
/// </summary>
/// <remarks>
/// A zero tool-round limit would stop every agent from using a tool, and a zero output limit would make every
/// Claude call fail. Both are refused when the host starts, not discovered on the first call. Validates
/// <see cref="AIConfig"/> rather than <see cref="AgentFrameworkConfig"/> so it can use the existing
/// <c>AppConfig:AI</c> binding, as <see cref="AuditArchivePathValidator"/> does.
/// </remarks>
public sealed class AgentFrameworkLimitsValidator : AbstractValidator<AIConfig>
{
    /// <summary>Initializes a new instance of the <see cref="AgentFrameworkLimitsValidator"/> class.</summary>
    public AgentFrameworkLimitsValidator()
    {
        RuleFor(x => x.AgentFramework.MaxToolRoundsPerRequest)
            .GreaterThan(0)
            .WithMessage("AgentFramework:MaxToolRoundsPerRequest must be positive; 0 would stop every agent from using a tool.");

        RuleFor(x => x.AgentFramework.ClaudeMaxOutputTokens)
            .GreaterThan(0)
            .WithMessage("AgentFramework:ClaudeMaxOutputTokens must be positive; Claude refuses a call without an output limit.");
    }
}
