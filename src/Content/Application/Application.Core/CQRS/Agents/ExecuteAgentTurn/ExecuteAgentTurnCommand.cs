using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.MediatR;
using Application.AI.Common.Models.Conversations;
using Application.Common.Interfaces.MediatR;
using Domain.AI.Models;
using MediatR;
using Microsoft.Extensions.AI;

namespace Application.Core.CQRS.Agents.ExecuteAgentTurn;

/// <summary>
/// Executes a single turn of an agent: sends a user message, the agent responds
/// (potentially invoking tools), and returns the response.
/// </summary>
/// <remarks>
/// Uses a 5-minute timeout to accommodate multi-step tool call chains.
/// The default 30s MediatR timeout is too short for agentic workloads.
/// </remarks>
public record ExecuteAgentTurnCommand : IRequest<AgentTurnResult>, IAgentTurnRequest, IHasTimeout, IContentScreenable, IHasObservabilitySession, IConsumesTokens
{
	/// <summary>
	/// Pre-flight token estimate: the user message at roughly 4 characters per token plus a
	/// base allowance covering the system prompt, conversation history, and a single completion.
	/// Deliberately conservative — actual usage is reconciled after the turn via the tracker.
	/// </summary>
	public int EstimatedTokenCost => (UserMessage.Length / 4) + 1_000;

	/// <summary>
	/// The per-turn text a caller supplies: the message and the per-turn <see cref="TurnContext"/> (#904). Screening
	/// the message alone would let harmful or injected text through in the context, which an AG-UI caller sets as easily.
	/// </summary>
	/// <remarks>
	/// <see cref="SystemPromptOverride"/> is deliberately not here: it is set once per conversation, so screening it on
	/// every turn would pay the screening service for the same text each time, and it is operator-written instructions
	/// that the prompt-injection scan, which reads this too, can mistake for an attack. It belongs where conversation
	/// settings are written (#951).
	/// </remarks>
	public string ContentToScreen =>
		string.IsNullOrWhiteSpace(TurnContext) ? UserMessage : $"{UserMessage}\n\n{TurnContext}";

	/// <inheritdoc />
	public ContentScreeningTarget ScreeningTarget => ContentScreeningTarget.Input;
	/// <summary>
	/// The turn's deadline, enforced by <c>TimeoutBehavior</c> and observed by the run itself. Five
	/// minutes unless a caller with a tighter budget (or a test) sets it.
	/// </summary>
	public TimeSpan? Timeout { get; init; } = TimeSpan.FromMinutes(5);

	/// <summary>
	/// The agent to execute the turn with. Must match a skill ID
	/// that can be resolved by the agent factory.
	/// </summary>
	public required string AgentName { get; init; }

	/// <summary>
	/// The user's message for this turn.
	/// </summary>
	public required string UserMessage { get; init; }

	/// <summary>
	/// Conversation history from previous turns. Empty for the first turn.
	/// </summary>
	public IReadOnlyList<ChatMessage> ConversationHistory { get; init; } = [];

	/// <summary>
	/// Optional system prompt override appended to the skill's base instructions.
	/// </summary>
	public string? SystemPromptOverride { get; init; }

	/// <summary>
	/// Optional deployment/model override — takes precedence over the skill's
	/// declared deployment and <c>AppConfig.AI.AgentFramework.DefaultDeployment</c>.
	/// </summary>
	public string? DeploymentOverride { get; init; }

	/// <summary>
	/// Optional caller-supplied context for this turn only — distinct from
	/// <see cref="SystemPromptOverride"/>, which is persistent and merged into the agent's cached
	/// static instructions once per conversation. This travels the per-invocation
	/// <c>AIContextProvider</c> rail instead (see <c>CallerTurnContextProvider</c>), so it can change
	/// every turn without invalidating the Anthropic prompt cache on the static instructions.
	/// </summary>
	public string? TurnContext { get; init; }

	/// <summary>
	/// Optional sampling temperature. Null preserves provider defaults.
	/// </summary>
	public float? Temperature { get; init; }

	// IAgentScopedRequest / IAgentTurnRequest
	public string AgentId => AgentName;
	public string ConversationId { get; init; } = Guid.NewGuid().ToString();
	public int TurnNumber { get; init; }

	/// <summary>
	/// Set by an entry point that carries a real user's or API caller's own message (the AgentHub and AG-UI chats,
	/// bundle runs). Default <see langword="false"/>: an unmarked turn (evaluation, skill training, test chats,
	/// examples) is never recorded as skill evidence. A new real entry point that leaves it unset loses evidence
	/// rather than polluting it.
	/// </summary>
	public bool IsUserTurn { get; init; }

	/// <summary>
	/// Database session ID for correlating observability records.
	/// Set by <see cref="RunConversation.RunConversationCommandHandler"/>
	/// when persistence is enabled.
	/// </summary>
	public Guid ObservabilitySessionId { get; init; }
}

/// <summary>
/// Result of a single agent turn execution.
/// </summary>
public record AgentTurnResult : IAgentTurnResult
{
	public required bool Success { get; init; }
	public required string Response { get; init; }
	public required IReadOnlyList<ChatMessage> UpdatedHistory { get; init; }
	public IReadOnlyList<string> ToolsInvoked { get; init; } = [];

	/// <summary>
	/// Ids of the skill(s) whose composed instructions and tools were active for this turn's agent
	/// (see <c>AgentExecutionContext.SkillIds</c>). Consumed by <c>SkillEffectivenessTrackingBehavior</c>
	/// (#695) to attribute the turn's success/failure back to the skill(s) responsible, so the harness
	/// can learn which skill is actually working rather than only whether the agent as a whole is.
	/// Empty when no skill-cache path resolved an agent definition for this turn (e.g. some Magentic
	/// runs) — an empty list means "no attribution," never a false one.
	/// </summary>
	public IReadOnlyList<string> SkillIds { get; init; } = [];

	/// <summary>
	/// This turn's tool calls, extracted and treated for durable, model-facing replay (#249 item 6),
	/// in call order. Empty when the turn made no tool calls. Every entry is guaranteed to carry a
	/// result — including an orphaned call — see <c>IToolCallReplayTreatment.NoResultPlaceholder</c>;
	/// a caller persisting these must never drop that guarantee by re-filtering the list.
	/// </summary>
	public IReadOnlyList<ToolCallRecord> ToolCalls { get; init; } = [];

	/// <inheritdoc />
	public Domain.AI.SkillEvidence.TurnSkillActivity SkillActivity { get; init; } =
		Domain.AI.SkillEvidence.TurnSkillActivity.Empty;

	public string? Error { get; init; }

	/// <summary>
	/// Classifies a failed turn so transports can decide how to surface <see cref="Error"/>.
	/// <see cref="AgentTurnErrorKind.Configuration"/> errors carry an actionable, secret-free
	/// message that may be shown to developers; other kinds stay generic in production.
	/// </summary>
	public AgentTurnErrorKind ErrorKind { get; init; } = AgentTurnErrorKind.None;

	// Token usage captured from the LLM calls during this turn
	public int InputTokens { get; init; }
	public int OutputTokens { get; init; }
	public int CacheRead { get; init; }
	public int CacheWrite { get; init; }
	public decimal CostUsd { get; init; }
	public string? Model { get; init; }

	/// <summary>Returns this result carrying <paramref name="usage"/>'s tokens, cost and model.</summary>
	public AgentTurnResult WithUsage(LlmUsageSnapshot usage) => this with
	{
		InputTokens = usage.InputTokens,
		OutputTokens = usage.OutputTokens,
		CacheRead = usage.CacheRead,
		CacheWrite = usage.CacheWrite,
		CostUsd = usage.CostUsd,
		Model = usage.Model,
	};

	/// <summary>
	/// What this turn cost, in the shape the shared telemetry recorder takes — the one place the result's
	/// usage fields are mapped to it, so a completed and a failed turn cannot disagree about it.
	/// </summary>
	public ConversationTurnTelemetry ToTurnTelemetry() =>
		new(InputTokens, OutputTokens, CacheRead, CacheWrite, CostUsd, ToolsInvoked.Count, Model);

	/// <summary>
	/// Snapshot of the per-invocation governance decisions the agent's tool calls passed through
	/// this turn. Null when tool-invocation governance was not engaged. Lets evaluation grade the
	/// agent's governance behaviour independently of task outcome.
	/// </summary>
	public Domain.AI.Governance.GovernanceTrace? Governance { get; init; }
}

/// <summary>
/// Classifies why an agent turn failed, so transports can choose how much detail to surface.
/// </summary>
public enum AgentTurnErrorKind
{
	/// <summary>The turn succeeded, or no classification applies.</summary>
	None,

	/// <summary>
	/// The host is not set up to run this turn: the AI provider is not configured (missing endpoint, API key, or
	/// registered client), or a skill the agent needs is not in this host's skill paths.
	/// The accompanying message is actionable and secret-free.
	/// </summary>
	Configuration,

	/// <summary>An unexpected internal error occurred during the turn.</summary>
	Internal,

	/// <summary>
	/// The turn was cancelled via the caller's token (e.g. the client disconnected).
	/// Routine control flow, not an agent failure — transports should abort quietly
	/// rather than recording a health error or surfacing a failure to the user. A
	/// per-request timeout is distinct: it cancels a linked token, surfaces as a
	/// <see cref="System.TimeoutException"/>, and remains an <see cref="Internal"/> error.
	/// </summary>
	Cancelled
}
