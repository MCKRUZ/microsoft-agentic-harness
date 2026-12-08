namespace Application.AI.Common.Interfaces.MediatR;

/// <summary>
/// Marker interface for requests representing a single agent conversation turn.
/// Extends <see cref="IAgentScopedRequest"/> with the user's message,
/// enabling pipeline behaviors such as <c>KnowledgeExtractionBehavior</c>
/// to operate without a direct dependency on <c>Application.Core</c>.
/// </summary>
public interface IAgentTurnRequest : IAgentScopedRequest
{
    /// <summary>Gets the user's message for this turn.</summary>
    string UserMessage { get; }

    /// <summary>
    /// Whether a real user is behind this turn: the entry point that received a person's or an API caller's own
    /// message marks it. Evaluation, skill-training and test turns travel the same pipeline and leave it
    /// <see langword="false"/>, so anything that must count only real use (skill evidence) can tell them apart.
    /// </summary>
    bool IsUserTurn { get; }
}
