using Domain.Common.Helpers;
using FluentValidation;

namespace Application.Core.CQRS.Agents.RunOrchestratedTask;

/// <summary>
/// Validates <see cref="RunOrchestratedTaskCommand"/> before execution.
/// </summary>
public class RunOrchestratedTaskCommandValidator : AbstractValidator<RunOrchestratedTaskCommand>
{
	public RunOrchestratedTaskCommandValidator()
	{
		RuleFor(x => x.OrchestratorName)
			.NotEmpty().WithMessage("Orchestrator name is required.");

		RuleFor(x => x.TaskDescription)
			.NotEmpty().WithMessage("Task description is required.")
			.MaximumLength(50_000).WithMessage("Task description exceeds maximum length.");

		// Empty is allowed: the orchestrator then does all the work itself, and every delegation is refused.
		RuleFor(x => x.AvailableAgents)
			.NotNull().WithMessage("Available agents must be a list, empty when none may be delegated to.");

		RuleForEach(x => x.AvailableAgents)
			.NotEmpty().WithMessage("An available agent id must not be blank.");

		// #560: this command handler passes ConversationId straight through as both the durable
		// conversation id AND the tool-result retrieval scope (RunOrchestratedTaskCommandHandler ->
		// AgentExecutionContext.Initialize(..., callOnceScopeId: request.ConversationId)) with no
		// validation at all until now. The command's own default (a bare GUID) always satisfies this.
		// StorageSegmentSafety (Domain.Common.Helpers) is the single shared home for this charset and
		// its independent rooted-path / "." / ".." / trailing-dot checks — mirrors
		// RunConversationCommandValidator's identical rule; see that type's remarks for why a value
		// clearing only the charset still reaches the store as a raw, silently-downgraded
		// ArgumentException.
		// /code-review finding: Cascade(Stop) — see RunConversationCommandValidator's identical
		// addition for why a null ConversationId (a lenient JSON deserializer can set a non-nullable
		// string property to null at runtime, past what CLR nullable-reference annotations catch)
		// must stop this chain at NotEmpty rather than continuing into Matches/Must against null.
		RuleFor(x => x.ConversationId)
			.Cascade(CascadeMode.Stop)
			.NotEmpty().WithMessage("Conversation id is required.")
			.Matches(StorageSegmentSafety.AllowedCharset)
				.WithMessage("Conversation id must be 1-200 characters from [A-Za-z0-9_.:-].")
			.Must(id => !StorageSegmentSafety.IsRelativeDirectoryReference(id))
				.WithMessage("Conversation id must not be a relative directory reference.")
			.Must(id => !Path.IsPathRooted(id))
				.WithMessage("Conversation id must not be an absolute or drive-rooted path.")
			.Must(id => !StorageSegmentSafety.HasTrailingDot(id))
				.WithMessage("Conversation id must not have a trailing dot.");
	}
}
