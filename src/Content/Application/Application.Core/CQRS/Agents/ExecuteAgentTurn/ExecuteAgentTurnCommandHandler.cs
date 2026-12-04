using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using Application.AI.Common.Categorization;
using Application.AI.Common.Evaluation.Models;
using Application.AI.Common.Exceptions;
using Application.AI.Common.Helpers;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Context;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Models.Conversations;
using Application.AI.Common.OpenTelemetry.Metrics;
using Application.AI.Common.Services;
using Application.AI.Common.Services.Governance;
using Application.Common.MediatRBehaviors;
using Application.Core.Orchestration.Magentic;
using Domain.AI.Agents;
using Domain.AI.Context;
using Domain.AI.Governance;
using Domain.AI.Skills;
using Domain.AI.Telemetry.Conventions;
using Domain.Common.Extensions;
using Domain.Common.Helpers;
using MediatR;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Application.Core.CQRS.Agents.ExecuteAgentTurn;

/// <summary>
/// Handles <see cref="ExecuteAgentTurnCommand"/> by creating an agent
/// and executing a single conversation turn via the MS Agent Framework.
/// </summary>
/// <remarks>
/// Split across partials by responsibility, following this project's Partial Class Pattern: this
/// file owns the single-agent path; <c>ExecuteAgentTurnCommandHandler.Magentic.cs</c> owns the
/// branch for an <see cref="Domain.AI.Agents.AgentOrchestrationMode.Magentic"/> supervisor agent.
/// This is the one place every live surface (chat, the bundle API, the planner, orchestrated-task
/// delegation) already funnels a turn through, so branching here — rather than teaching every
/// caller about a second command type — is what makes a Magentic supervisor reachable everywhere
/// a normal agent already is, the moment its manifest opts in.
/// </remarks>
public partial class ExecuteAgentTurnCommandHandler : IRequestHandler<ExecuteAgentTurnCommand, AgentTurnResult>
{
	private readonly IAgentConversationCache _agentCache;
	private readonly IToolCallAdmissionPipeline _admissionPipeline;
	private readonly IAgentMetadataRegistry _agentRegistry;
	private readonly ISkillMetadataRegistry _skillRegistry;
	private readonly IConversationRegistrationTracker _registrationTracker;
	private readonly IObservabilityStore _observabilityStore;
	private readonly ILlmUsageCapture _usageCapture;
	private readonly IContextSnapshotComputer _snapshotComputer;
	private readonly IContextSnapshotNotifier _snapshotNotifier;
	private readonly TimeProvider _timeProvider;
	private readonly ILogger<ExecuteAgentTurnCommandHandler> _logger;
	private readonly ISecretRedactor? _redactor;
	private readonly IToolCallReplayTreatment _toolCallReplayTreatment;
	private readonly IMagenticAgentTurnRunner _magenticTurnRunner;

	public ExecuteAgentTurnCommandHandler(
		IAgentConversationCache agentCache,
		IToolCallAdmissionPipeline admissionPipeline,
		IAgentMetadataRegistry agentRegistry,
		ISkillMetadataRegistry skillRegistry,
		IConversationRegistrationTracker registrationTracker,
		IObservabilityStore observabilityStore,
		ILlmUsageCapture usageCapture,
		IContextSnapshotComputer snapshotComputer,
		IContextSnapshotNotifier snapshotNotifier,
		TimeProvider timeProvider,
		ILogger<ExecuteAgentTurnCommandHandler> logger,
		IToolCallReplayTreatment toolCallReplayTreatment,
		IMagenticAgentTurnRunner magenticTurnRunner,
		ISecretRedactor? redactor = null)
	{
		_agentCache = agentCache;
		_admissionPipeline = admissionPipeline;
		_agentRegistry = agentRegistry;
		_skillRegistry = skillRegistry;
		_registrationTracker = registrationTracker;
		_observabilityStore = observabilityStore;
		_usageCapture = usageCapture;
		_snapshotComputer = snapshotComputer;
		_snapshotNotifier = snapshotNotifier;
		_timeProvider = timeProvider;
		_logger = logger;
		_toolCallReplayTreatment = toolCallReplayTreatment;
		_magenticTurnRunner = magenticTurnRunner;
		_redactor = redactor;
	}

	/// <summary>The deadline <c>TimeoutBehavior</c> publishes for this turn, or None outside that pipeline.</summary>
	private static CancellationToken TurnDeadline =>
		TimeoutBehavior<ExecuteAgentTurnCommand, AgentTurnResult>.AmbientTimeoutToken;

	/// <summary>
	/// Links <paramref name="cancellationToken"/> with <see cref="TurnDeadline"/>. <c>TimeoutBehavior</c> cancels
	/// only its ambient token, not this handler's, so every path that runs an agent for the turn must run
	/// on the linked token or it keeps making model calls after the caller was told the turn timed out.
	/// </summary>
	private static CancellationTokenSource LinkToTurnDeadline(CancellationToken cancellationToken) =>
		CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, TurnDeadline);

	public async Task<AgentTurnResult> Handle(ExecuteAgentTurnCommand request, CancellationToken cancellationToken)
	{
		Activity.Current?.SetTag(AgentConventions.Name, request.AgentName);
		Activity.Current?.AddBaggage(AgentConventions.Name, request.AgentName);

		_logger.LogInformation("Executing turn {TurnNumber} for agent {AgentName}",
			request.TurnNumber, request.AgentName);

		// Every request check has passed by the time the handler runs, so this is where a transport's message is
		// stored (#964). First, before either branch below, so no path runs the model on an unstored message.
		await AgentTurnAdmission.AdmitCurrentAsync(cancellationToken);

		// Claimed before the agent runs, and on every path, so no turn nested inside this one can claim it instead.
		// Null unless a scorer is waiting. Only a completed single-agent turn records into it; a turn that fails after
		// the agent started leaves what the agent was watched doing.
		var evidenceCapture = ToolCallEvidenceCapture.ClaimCurrent();

		// Hoisted above the try so a failure caught below still reports which skill(s) this turn was
		// attempting to run under (#695) — attribution matters for a failed outcome too, not only a
		// successful one. Stays empty if the turn fails before resolution reaches it.
		IReadOnlyList<string> skillIds = [];

		// Hoisted likewise: the run's drained usage, for a later step that throws.
		LlmUsageSnapshot? takenUsage = null;

		// And whether the completed turn's own assistant row has been written, so a later step that throws
		// does not add a second row for the same turn (see FailedTurnAsync).
		var assistantRowWritten = false;

		try
		{
			// AgentName from the hub is an agent id — resolve the declared skill ids from the
			// AGENT.md manifest. If the manifest has no `skills:` entry or the id isn't in the
			// registry, fall back to treating AgentName as a skill id directly so callers
			// which still pass skill ids (tests, tools) keep working.
			var agentDef = _agentRegistry.TryGet(request.AgentName);

			if (agentDef?.OrchestrationMode == Domain.AI.Agents.AgentOrchestrationMode.Magentic)
				return await HandleMagenticTurnAsync(request, agentDef, cancellationToken);

			skillIds = AgentDefinition.ResolveSkillIds(agentDef, request.AgentName);

			var agent = await _agentCache.GetOrCreateAsync(
				request.ConversationId,
				skillIds,
				new SkillAgentOptions
				{
					AdditionalContext = request.SystemPromptOverride,
					AgentInstructions = agentDef?.Instructions,
					AllowedTools = agentDef?.AllowedTools,
					OwningAgentId = agentDef?.Id,
					DeploymentName = request.DeploymentOverride,
					Temperature = request.Temperature,
				},
				cancellationToken);

			// Build conversation messages
			var messages = new List<ChatMessage>(request.ConversationHistory)
			{
				new(ChatRole.User, request.UserMessage)
			};

			await RecordUserMessageAsync(request, cancellationToken);

			// Clear stale usage data before the agent turn
			_usageCapture.TakeSnapshot();

			// Same bridge for tool admission: the agent (and its cached tool functions) outlive this
			// scope, so expose this turn's scoped admission chain ambiently for the governed tool
			// wrapper to consult at invocation time. Reset first: nested MediatR sends within a
			// conversation share one scope (one chain), so clear prior turns' governance decisions and
			// loop-guard call history so this turn reflects only this turn — mirrors the _usageCapture
			// clear above. One reset covers every stateful stage; there is no longer a second one to
			// forget.
			//
			// Ordered BEFORE the two ambient assignments below, and that ordering is load-bearing:
			// only the try/finally further down clears them, so anything that can throw between an
			// assignment and that try would leave a stale scope armed on this async flow — applying
			// one turn's state to a later, unrelated turn. Reset() is the only throwing statement in
			// that window, so hoisting it above the assignments closes the window rather than
			// narrowing it.
			_admissionPipeline.Reset();

			// Set ambient capture so the singleton-scoped ObservabilityMiddleware
			// records to this handler's scoped ILlmUsageCapture instance.
			LlmUsageCapture.Current = _usageCapture;

			// Seed this turn's caller-supplied context (mood, memory, etc. — distinct from the
			// persistent SystemPromptOverride) for CallerTurnContextProvider to pick up on the
			// per-invocation AIContextProvider rail. Null when the caller sent none, which the
			// provider treats as "contribute nothing."
			CallerTurnContextScope.Current = request.TurnContext;

			// Snapshot which tool-call ids are already present in the seed history — a replayed
			// conversation's FunctionResultContent is indistinguishable, by content alone, from one
			// this turn is about to produce for real. ToolDiagnosticsMiddleware consults this ambient
			// scope to skip re-recording the former while still recording the latter. Seeded once,
			// before dispatch, then grown in place by that middleware: see ReplayedToolCallScope's
			// remarks for why the seed is taken here rather than re-derived mid-turn.
			ReplayedToolCallScope.Current = new ReplayedToolCallSet(
				messages
					.SelectMany(m => m.Contents)
					.OfType<FunctionResultContent>()
					.Select(r => r.CallId));

			object? response;
			IReadOnlyList<ToolExchange> toolExchanges;
			IEnumerable<AIContent> toolContents;
			var turnSw = Stopwatch.StartNew();

			// Begin rather than assign-and-null: nulling on teardown would disarm whatever an
			// enclosing flow had armed, leaving the outer call ungoverned for the rest of its life.
			// Watched for the whole run, so a turn that fails partway still shows what it did. Null still matters: it keeps
			// this turn's agent from reporting into a capture an enclosing turn is watching with.
			using (ToolAdmissionAccessor.Begin(_admissionPipeline))
			using (ToolCallEvidenceCapture.Watch(evidenceCapture, agent, messages))
			{
				try
				{
					// When a transport has attached a streaming sink, stream assistant text
					// deltas as the model generates them (real perceived-latency win). Usage
					// and tool capture still flow through the chat-client middleware, so the
					// post-turn accounting below is identical to the blocking path. With no
					// sink (tests, batch callers) fall back to a single blocking call.
					// The run also watches the turn deadline (see LinkToTurnDeadline); only the run is linked, so
					// the catch below still classifies caller cancellation by cancellationToken itself.
					using var runCts = LinkToTurnDeadline(cancellationToken);

					var streamSink = AgentTurnStreamSink.Current;
					if (streamSink is not null)
					{
						var (text, exchanges, contents) = await RunStreamingTurnAsync(
							agent, messages, streamSink, _redactor, _logger, runCts.Token);
						response = text;
						toolExchanges = exchanges;
						toolContents = contents;
					}
					else
					{
						var agentResponse = await agent.RunAsync(messages, cancellationToken: runCts.Token);
						response = agentResponse;
						toolExchanges = ToolCallTranscriptExtractor.Extract(agentResponse, _logger);
						toolContents = agentResponse.Messages.SelectMany(message => message.Contents);
					}

					turnSw.Stop();
				}
				finally
				{
					LlmUsageCapture.Current = null;
					ReplayedToolCallScope.Current = null;
					CallerTurnContextScope.Current = null;
				}
			}

			// Capture accumulated token usage from all LLM calls during this turn
			var usage = _usageCapture.TakeSnapshot();
			takenUsage = usage;

			// Extract response text; tool names come from the ambient capture
			var responseText = ExtractResponseText(response);
			var toolsInvoked = usage.ToolNames;
			var toolCalls = BuildTreatedToolCallRecords(toolExchanges);

			if (toolsInvoked.Count > 0)
			{
				_logger.LogInformation("Agent {AgentName} turn {TurnNumber} invoked {ToolCount} tools: {Tools}",
					request.AgentName, request.TurnNumber, toolsInvoked.Count, string.Join(", ", toolsInvoked));
			}

			var source = toolsInvoked.Count > 0 ? "assistant_mixed" : "assistant_text";
			var assistantMessageId = await _observabilityStore.RecordMessageAsync(
				request.ObservabilitySessionId, request.TurnNumber, "assistant", source,
				responseText.Truncate(500), usage.Model,
				usage.InputTokens, usage.OutputTokens, usage.CacheRead, usage.CacheWrite,
				usage.CostUsd, usage.CacheHitPct,
				toolsInvoked.Count > 0 ? toolsInvoked.ToArray() : null,
				responseText, cancellationToken);
			assistantRowWritten = true;

			// Pair captured per-CallId invocations with the assistant message that
			// requested them so the per-invocation deep-link can resolve back to
			// its parent. Fall back to the simple name-only path when no
			// invocations were captured (mostly tests with mocked middleware).
			if (usage.ToolInvocations.Count > 0)
			{
				foreach (var inv in usage.ToolInvocations)
				{
					ToolExecutionMetrics.Invocations.Add(1, new TagList
					{
						{ ToolConventions.Name, inv.ToolName },
						{ ToolConventions.Status, ToolConventions.StatusValues.Success }
					});

					await _observabilityStore.RecordToolExecutionAsync(
						request.ObservabilitySessionId, assistantMessageId,
						inv.ToolName, "keyed_di",
						0, "success", null, inv.Stdout?.Length,
						inv.CallId, inv.ArgsJson, inv.Stdout, cancellationToken);
				}
			}
			else
			{
				await RecordSimpleToolInvocationsAsync(
					request.ObservabilitySessionId, assistantMessageId, toolsInvoked, "keyed_di", cancellationToken);
			}

			// Build updated history (add user message + assistant response)
			var updatedHistory = new List<ChatMessage>(messages)
			{
				new(ChatRole.Assistant, responseText)
			};

			// #517: pre-response history — the state the last call's prompt actually saw. updatedHistory
			// additionally carries this turn's own assistant reply, which is output, never billed as
			// input, and would misalign Messages against usage.LastCallPromptTokens by exactly one
			// message.
			await RecordContextSnapshotAsync(
				request.ConversationId, request.TurnNumber, agentDef, request.UserMessage, responseText,
				toolsInvoked, promptHistory: messages, usage.LastCallPromptTokens, request.AgentName,
				cancellationToken);

			RecordTurnCompletionMetrics(
				request.AgentName, request.TurnNumber, turnSw.Elapsed, usage.InputTokens, usage.OutputTokens, usage.CostUsd);

			var governance = _admissionPipeline.GetTrace();

			var completed = new AgentTurnResult
			{
				Success = true,
				Response = responseText,
				UpdatedHistory = updatedHistory,
				ToolsInvoked = toolsInvoked,
				ToolCalls = toolCalls,
				Governance = governance,
				SkillIds = skillIds,
				SkillActivity = TurnSkillActivityBuilder.BuildCompleted(toolExchanges, governance)
			}.WithUsage(usage);

			// Last, once nothing in the turn can fail: a turn recorded here counts as completed.
			evidenceCapture?.Record(toolExchanges, toolContents);
			return completed;
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			// The caller's token cancelled mid-turn (e.g. client disconnect). Routine
			// control flow, not an agent failure: tag it Cancelled so the transport can
			// abort quietly instead of recording a health error. Deliberately not counted
			// via RecordTurnError. A per-request timeout cancels a linked token (this
			// handler's token stays uncancelled), so it never lands here — it is the next catch.
			_logger.LogInformation("Agent {AgentName} turn {TurnNumber} cancelled by caller",
				request.AgentName, request.TurnNumber);

			return await FailedTurnAsync(
				request, skillIds, takenUsage, assistantRowWritten, "The agent turn was cancelled.", AgentTurnErrorKind.Cancelled);
		}
		catch (OperationCanceledException) when (TurnDeadline.IsCancellationRequested)
		{
			// The run was stopped by the turn deadline (see LinkToTurnDeadline). TimeoutBehavior has
			// already told the caller; this records the turn as the timeout it was rather than letting it
			// fall into the generic handler below and read as an unexplained internal error.
			_logger.LogWarning("Agent {AgentName} turn {TurnNumber} stopped at its deadline",
				request.AgentName, request.TurnNumber);

			RecordTurnError(request.AgentName);

			return await FailedTurnAsync(
				request, skillIds, takenUsage, assistantRowWritten, "The agent turn exceeded its time limit.",
				AgentTurnErrorKind.Internal);
		}
		catch (Exception ex) when (FindConfigurationError(ex) is { } configError)
		{
			_logger.LogError(ex,
				"Agent {AgentName} turn {TurnNumber} failed — the host is not configured to run it",
				request.AgentName, request.TurnNumber);

			RecordTurnError(request.AgentName);

			return await FailedTurnAsync(
				request, skillIds, takenUsage, assistantRowWritten, DescribeConfigurationError(configError, request.AgentName),
				AgentTurnErrorKind.Configuration);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Agent {AgentName} turn {TurnNumber} failed", request.AgentName, request.TurnNumber);

			RecordTurnError(request.AgentName);

			return await FailedTurnAsync(
				request, skillIds, takenUsage, assistantRowWritten, "An internal error occurred during the agent turn.",
				AgentTurnErrorKind.Internal);
		}
	}

	/// <summary>
	/// Runs the turn in streaming mode, emitting each assistant text delta to
	/// <paramref name="sink"/> as it arrives and returning the concatenated full text.
	/// Also forwards tool-call activity — <see cref="FunctionCallContent"/> (the model's decision to
	/// call a tool) and <see cref="FunctionResultContent"/> (the tool's output, once
	/// <c>FunctionInvokingChatClient</c> has actually invoked it) both arrive as part of the same
	/// <c>update.Contents</c> stream. Both are redacted via <see cref="ToolPayloadRedactor"/> before
	/// reaching the sink — the same treatment <c>ToolDiagnosticsMiddleware</c> applies before the
	/// identical data is persisted, since a live SSE stream is just as much an exposure point for
	/// secrets as the observability store is. Neither is ever truncated — truncating mid-JSON would
	/// silently hand a client invalid, unparseable data for arguments, and a truncated result past
	/// <see cref="ToolPayloadRedactor.MaxStructuralRedactionCeiling"/> could still contain an
	/// unredacted secret — so above <see cref="ToolPayloadRedactor.MaxStreamedToolCallPayloadLength"/>
	/// both are withheld whole instead (<see cref="StreamedToolCallArguments.Withheld"/>,
	/// <see cref="StreamedToolCallResult.Withheld"/>), since a size cap and a truncation cap are not
	/// the same thing. When the tool failed, a generic message is streamed instead of
	/// <see cref="FunctionResultContent.Result"/>'s raw text, since <c>IncludeDetailedErrors</c> bakes
	/// the exception message into that string (see <see cref="RedactedResultForStreaming"/>). Usage and
	/// tool-call capture still flow through the chat-client middleware, so the caller's post-turn
	/// accounting is unchanged. The same <paramref name="cancellationToken"/> flows to
	/// <c>RunStreamingAsync</c>, so a disconnected consumer aborts the model call.
	/// </summary>
	/// <remarks>
	/// Also returns this turn's tool exchanges for #249 item 6's replay memory. The non-streaming path
	/// extracts these from <see cref="AgentResponse.Messages"/> after the call returns; a streaming run
	/// never produces that aggregate object, so this method accumulates the same
	/// <see cref="FunctionCallContent"/>/<see cref="FunctionResultContent"/> pairs itself as they arrive
	/// in <c>update.Contents</c> and feeds them through the identical
	/// <see cref="ToolCallTranscriptExtractor"/> pairing logic — one extraction algorithm, two content
	/// sources, so the two paths cannot silently diverge on how a call is paired to its result.
	/// It returns those contents too, with anything else that might show tool use, such as an approval request.
	/// A scorer needs them to tell whether the exchanges show everything.
	/// </remarks>
	private static async Task<(string Text, IReadOnlyList<ToolExchange> ToolExchanges, IReadOnlyList<AIContent> Contents)>
		RunStreamingTurnAsync(
		AIAgent agent,
		IReadOnlyList<ChatMessage> messages,
		IAgentTurnStreamSink sink,
		ISecretRedactor? redactor,
		ILogger logger,
		CancellationToken cancellationToken)
	{
		var builder = new StringBuilder();
		var capturedContents = new List<AIContent>();
		// Wraps the ambient sink for the lifetime of this one turn only — never held past this method
		// or reused across turns. See ToolCallOrderingSink's remarks for why per-turn construction
		// (not, say, wrapping once per run) is load-bearing: some providers reuse simple call ids
		// across turns, and a wrapper that lived longer than one turn would misidentify a reused id as
		// a duplicate.
		var orderedSink = new ToolCallOrderingSink(sink);
		await foreach (var update in agent.RunStreamingAsync(messages, cancellationToken: cancellationToken))
		{
			var delta = update.Text;
			if (!string.IsNullOrEmpty(delta))
			{
				builder.Append(delta);
				await orderedSink.EmitAsync(delta, cancellationToken);
			}

			foreach (var content in update.Contents)
			{
				await EmitToolCallActivityAsync(content, orderedSink, redactor, logger, cancellationToken);

				if (ToolCallEvidence.CanShowToolUse(content))
					capturedContents.Add(content);
			}
		}

		var toolExchanges = capturedContents.Count == 0
			? []
			: ToolCallTranscriptExtractor.Extract(
				[new ChatMessage(ChatRole.Assistant, capturedContents)], logger);

		return (builder.ToString(), toolExchanges, capturedContents);
	}

	/// <summary>
	/// Handles one item from a streaming update's <c>Contents</c> — a tool-call decision or a tool's
	/// result — forwarding it to <paramref name="sink"/> when it's one of the two content types this
	/// stream cares about. Extracted from <see cref="RunStreamingTurnAsync"/> to keep that method under
	/// the 50-line convention. <paramref name="sink"/> is expected to be a
	/// <see cref="ToolCallOrderingSink"/> (or another sink honoring the same ordering contract), so this
	/// method applies only the semantic guards a well-formed frame requires — a non-empty
	/// <c>CallId</c>, and a non-empty <c>Name</c> for the call side — and leaves duplicate-start and
	/// orphaned-result enforcement to the sink.
	/// </summary>
	/// <remarks>
	/// <strong>CallId and Name are sanitized (#556) before either reaches <paramref name="sink"/>.</strong>
	/// Before this, a hallucinated or injection-shaped provider/model-supplied CallId or tool name
	/// reached the live dashboard/AG-UI client completely raw — <see cref="RedactedArgsJson"/> and
	/// <see cref="RedactedResultForStreaming"/> only ever covered the payload, never the identifiers.
	/// Uses the same deterministic transform as <c>ToolCallTranscriptExtractor.SanitizeIdentifier</c>
	/// (#513, the replay-persistence path) via the now-shared <see cref="ToolCallIdentifierSanitizer"/>,
	/// applied consistently to both the call-emit CallId and the result-emit CallId for the same raw
	/// id. This is safe for <see cref="ToolCallOrderingSink"/>'s correlation, not despite it: the
	/// transform is a pure function of the raw value alone, so the SAME raw CallId always sanitizes to
	/// the SAME value on both the call and result side — the ordering sink's plain string-equality
	/// check never sees the raw id at all, only its (consistently) sanitized replacement, and
	/// correlation cannot break.
	/// <para>
	/// <strong>Sanitizes inline here rather than as an <see cref="IAgentTurnStreamSink"/> decorator</strong>
	/// (matching <see cref="ToolCallOrderingSink"/>'s own pattern for a cross-cutting sink concern) —
	/// considered during #556 code-review. A decorator would only pay off if a second production
	/// caller of <see cref="IAgentTurnStreamSink.EmitToolCallAsync"/>/<see cref="IAgentTurnStreamSink.EmitToolCallResultAsync"/>
	/// existed to risk forgetting the same protection; a repo-wide search confirms this method is
	/// still the ONLY one. <c>AgUiClientToolBridge</c> (raised as a candidate second caller) implements
	/// the unrelated <c>IClientToolBridge</c> interface for the client-invoked tool round-trip and
	/// never calls either method — it shares only <see cref="ToolPayloadRedactor.RedactForStreaming"/>
	/// with <see cref="RedactedArgsJson"/>, a different helper for a different purpose. If a genuine
	/// second caller is ever added, revisit this as a decorator then, rather than preemptively
	/// building one for a caller that does not exist.
	/// </para>
	/// </remarks>
	private static async Task EmitToolCallActivityAsync(
		AIContent content,
		IAgentTurnStreamSink sink,
		ISecretRedactor? redactor,
		ILogger logger,
		CancellationToken cancellationToken)
	{
		switch (content)
		{
			// Guards on both CallId and Name: a call with no id can't be matched to its later
			// result (an empty toolCallId would violate the wire contract's required field), and
			// a call with no name has nothing meaningful to announce.
			case FunctionCallContent { CallId.Length: > 0 } call when !string.IsNullOrEmpty(call.Name):
				var safeCallId = SanitizeStreamedIdentifier(call.CallId, logger, "CallId", correlationId: null);
				var safeName = SanitizeStreamedIdentifier(call.Name, logger, "ToolName", correlationId: safeCallId);
				await sink.EmitToolCallAsync(
					safeCallId, safeName,
					RedactedArgsJson(call, safeName, safeCallId, redactor, logger), cancellationToken);
				break;

			// A non-empty CallId is the only guard needed here — the sink itself drops a result with
			// no matching preceding TOOL_CALL_START (e.g. a call skipped above for an empty Name).
			case FunctionResultContent { CallId.Length: > 0 } result:
				var safeResultCallId = SanitizeStreamedIdentifier(result.CallId, logger, "CallId", correlationId: null);
				await sink.EmitToolCallResultAsync(
					safeResultCallId,
					RedactedResultForStreaming(result, safeResultCallId, redactor, logger), cancellationToken);
				break;
		}
	}

	/// <summary>
	/// Narrows a tool CallId or tool name to identifier shape before it reaches the live streaming
	/// sink (#556) — the same transform, and the same CWE-117 logging discipline (never log the raw,
	/// attacker-controlled value; only its already-sanitized replacement or a correlation id derived
	/// from one), as <c>ToolCallTranscriptExtractor.SanitizeIdentifier</c> uses for the replay-memory
	/// path. See <see cref="EmitToolCallActivityAsync"/>'s remarks for why applying this consistently
	/// to both the call-emit and result-emit CallId preserves <see cref="ToolCallOrderingSink"/>
	/// correlation rather than risking it.
	/// </summary>
	private static SanitizedIdentifier SanitizeStreamedIdentifier(string value, ILogger logger, string fieldName, string? correlationId) =>
		ToolCallIdentifierLogging.SanitizeAndLogIfChanged(
			value, logger, nameof(ExecuteAgentTurnCommandHandler), fieldName, correlationId,
			"before streaming to the client");

	/// <summary>
	/// Serializes and redacts a tool call's arguments for streaming. An unserializable argument value
	/// (an unsupported CLR type from a poorly-behaved tool) must degrade to a withheld result, not
	/// abort the whole turn — text already streamed to the client before this tool call must not be
	/// thrown away over it. Redaction failure and the size ceiling are both handled by
	/// <see cref="ToolPayloadRedactor.RedactForStreaming"/>, which this method shares with
	/// <c>AgUiClientToolBridge</c>'s identical need on the AG-UI client round-trip transport.
	/// Deliberately independent of <c>ToolDiagnosticsMiddleware.LogToolCallsInResponse</c>, which
	/// redacts the same <see cref="FunctionCallContent.Arguments"/> a second time for the persisted
	/// observability record (#389, investigated and closed as won't-fix) — see that method's comment
	/// for why.
	/// </summary>
	/// <param name="call">The call whose arguments are serialized — only <see cref="FunctionCallContent.Arguments"/> is read.</param>
	/// <param name="safeName">
	/// <paramref name="call"/>'s tool name, ALREADY sanitized by <see cref="SanitizeStreamedIdentifier"/>
	/// (#556 code-review: this method's own failure-path logging below, and
	/// <see cref="ToolPayloadRedactor.RedactForStreaming"/>'s, both log a tool-name/CallId pair on
	/// their own failure branches — passed explicitly rather than read off <paramref name="call"/>'s
	/// raw <see cref="FunctionCallContent.Name"/>/<c>CallId</c> so those
	/// branches can't silently reintroduce the exact raw-identifier-reaches-a-log-sink gap #556 exists
	/// to close).
	/// </param>
	/// <param name="safeCallId"><paramref name="call"/>'s CallId, already sanitized — see <paramref name="safeName"/>.</param>
	private static StreamedToolCallArguments RedactedArgsJson(
		FunctionCallContent call, SanitizedIdentifier safeName, SanitizedIdentifier safeCallId, ISecretRedactor? redactor, ILogger logger)
	{
		if (call.Arguments is not { Count: > 0 } args)
			return new StreamedToolCallArguments("{}", Withheld: false);

		string serialized;
		try
		{
			serialized = JsonSerializer.Serialize(args);
		}
		catch (Exception ex)
		{
			logger.LogWarning(ex,
				"Failed to serialize streamed tool-call arguments for {ToolName} CallId={CallId}",
				safeName, safeCallId);
			return new StreamedToolCallArguments("{}", Withheld: true);
		}

		return ToolPayloadRedactor.RedactForStreaming(serialized, redactor, logger, safeName, safeCallId);
	}

	/// <summary>
	/// Builds a safe, streamable representation of a tool's result — the result-path counterpart to
	/// <see cref="RedactedArgsJson"/>, sharing the same withhold-above-a-ceiling treatment
	/// <see cref="ToolPayloadRedactor.RedactResultForStreaming"/> applies instead of the fixed-length
	/// truncation this method used before (#417): a truncated preview past
	/// <see cref="ToolPayloadRedactor.MaxStructuralRedactionCeiling"/> could still contain an
	/// unredacted secret (<c>PatternSecretRedactor</c> falls back to a regex-only pass above that
	/// size, which cannot see through the escaped-nested-JSON secret shape #391 closed for smaller
	/// payloads), and a client parsing a streamed result as structured data — not just a human-read
	/// preview — could receive truncated, invalid data either way. No separate 64KB pre-check is
	/// needed here: <see cref="ToolPayloadRedactor.MaxStreamedToolCallPayloadLength"/> (16KB) is
	/// already below <see cref="ToolPayloadRedactor.MaxStructuralRedactionCeiling"/> (64KB), so
	/// <c>RedactResultForStreaming</c>'s own ceiling always withholds first.
	/// <see cref="ToolPayloadRedactor.SafeResultText"/> substitutes a generic message when the call
	/// failed, since <c>FunctionInvokingChatClient</c>'s <c>IncludeDetailedErrors</c> option (set
	/// unconditionally by <c>AgentFactory</c>) bakes the raw exception message into
	/// <see cref="FunctionResultContent.Result"/> — the same substitution <c>ToolDiagnosticsMiddleware</c>
	/// applies before persisting to the trace store a dashboard later renders, since that is just as
	/// much an exposure point as this client-facing SSE frame.
	/// </summary>
	/// <param name="safeCallId">
	/// <paramref name="result"/>'s CallId, already sanitized by <see cref="SanitizeStreamedIdentifier"/>
	/// (#556 code-review) — see <see cref="RedactedArgsJson"/>'s identical parameter for why this is
	/// passed explicitly rather than read off <paramref name="result"/>'s raw <c>CallId</c>.
	/// </param>
	private static StreamedToolCallResult RedactedResultForStreaming(
		FunctionResultContent result, SanitizedIdentifier safeCallId, ISecretRedactor? redactor, ILogger logger) =>
		ToolPayloadRedactor.RedactResultForStreaming(ToolPayloadRedactor.SafeResultText(result), redactor, logger, safeCallId);

	private static void RecordTurnError(string agentName)
	{
		var errorTag = new TagList { { AgentConventions.Name, agentName } };
		OrchestrationMetrics.TurnsTotal.Add(1, errorTag);
		OrchestrationMetrics.TurnErrors.Add(1, errorTag);
	}

	/// <summary>
	/// Records the turn's opening user message. Shared by the single-agent path and
	/// <see cref="HandleMagenticTurnAsync"/> — identical for both, since the message a caller sent is
	/// the message a caller sent regardless of which orchestration handles it.
	/// </summary>
	private Task RecordUserMessageAsync(ExecuteAgentTurnCommand request, CancellationToken cancellationToken) =>
		_observabilityStore.RecordMessageAsync(
			request.ObservabilitySessionId, request.TurnNumber, "user", "user_message",
			request.UserMessage.Truncate(500), null, 0, 0, 0, 0, 0m, 0m, null,
			request.UserMessage, cancellationToken);

	/// <summary>
	/// Records tool-execution metrics and observability rows for a turn's invoked tools when only
	/// names are available (no per-call args/result detail) — the single-agent path's fallback branch
	/// when <c>usage.ToolInvocations</c> is empty, and the Magentic path's only shape (it has no
	/// per-invocation detail; see <c>MagenticAgentTurnRunner</c>'s "known v1 limitation" remarks).
	/// </summary>
	/// <param name="sourceLabel">
	/// Distinguishes which execution path produced these tool calls in the persisted record —
	/// <c>"keyed_di"</c> for the single-agent path, <c>"magentic_participant"</c> for a Magentic turn.
	/// </param>
	/// <remarks>
	/// Writes run concurrently, not sequentially — each is an independent row for a different tool
	/// name with no ordering dependency between them.
	/// </remarks>
	private async Task RecordSimpleToolInvocationsAsync(
		Guid observabilitySessionId,
		Guid assistantMessageId,
		IReadOnlyList<string> toolNames,
		string sourceLabel,
		CancellationToken cancellationToken)
	{
		if (toolNames.Count == 0)
			return;

		foreach (var toolName in toolNames)
		{
			ToolExecutionMetrics.Invocations.Add(1, new TagList
			{
				{ ToolConventions.Name, toolName },
				{ ToolConventions.Status, ToolConventions.StatusValues.Success }
			});
		}

		await Task.WhenAll(toolNames.Select(toolName => _observabilityStore.RecordToolExecutionAsync(
			observabilitySessionId, assistantMessageId, toolName, sourceLabel,
			0, "success", cancellationToken: cancellationToken)));
	}

	/// <summary>
	/// Computes, persists, and broadcasts the per-turn context snapshot — shared by the single-agent
	/// path and <see cref="HandleMagenticTurnAsync"/>. <see cref="BuildTurnLoadedItems"/> itself was
	/// already shared before this extraction; this wraps the surrounding compute/persist/notify
	/// orchestration and its belt-and-braces try/catch so a snapshot bug can never fail a turn whose
	/// answer is already produced, for both paths identically.
	/// </summary>
	/// <param name="promptHistory">
	/// The history the model's prompt actually saw — for the single-agent path, prior turns plus this
	/// turn's user message but NOT its own assistant reply (#517: the reply is output, never billed as
	/// input). Callers build this list themselves rather than this method deriving it, since the two
	/// paths construct their pre-response message list differently.
	/// </param>
	/// <param name="lastCallPromptTokens">
	/// The turn's last model call's own prompt size, when known — null when unavailable (the Magentic
	/// path does not currently source this; see <c>MagenticAgentTurnRunner</c>'s remarks).
	/// </param>
	/// <param name="agentNameForLogging">Used only in the catch block's warning log.</param>
	private async Task RecordContextSnapshotAsync(
		string conversationId,
		int turnNumber,
		AgentDefinition? agentDef,
		string userMessage,
		string responseText,
		IReadOnlyList<string> toolsInvoked,
		IReadOnlyList<ChatMessage> promptHistory,
		int? lastCallPromptTokens,
		string agentNameForLogging,
		CancellationToken cancellationToken)
	{
		try
		{
			var (turnLoaded, turnLoadedBodies, registrations) = BuildTurnLoadedItems(
				conversationId, agentDef, userMessage, responseText, toolsInvoked);
			var snapshot = _snapshotComputer.Compute(
				conversationId: conversationId,
				turnIndex: turnNumber,
				turnId: $"t-{turnNumber:D2}",
				history: promptHistory,
				registrations: registrations,
				turnLoaded: turnLoaded,
				capturedAtUtc: _timeProvider.GetUtcNow(),
				lastCallPromptTokens: lastCallPromptTokens);

			// RecordLoadedBodiesAsync writes to the context_snapshot_loaded_bodies
			// sidecar table — keeps the snapshot row + SignalR wire small (just
			// labels + token counts) while still making the full prompt / skill /
			// tool-schema text available to the drawer via the lazy
			// GET /sessions/:id/turns/:turn/loaded/:idx/body endpoint.
			await Task.WhenAll(
				_observabilityStore.RecordContextSnapshotAsync(snapshot, cancellationToken),
				_observabilityStore.RecordLoadedBodiesAsync(
					conversationId, turnNumber, turnLoadedBodies, cancellationToken),
				_snapshotNotifier.NotifyAsync(snapshot, cancellationToken))
				.ConfigureAwait(false);
		}
		catch (Exception snapshotEx)
		{
			_logger.LogWarning(snapshotEx,
				"Context snapshot for agent {AgentName} turn {TurnNumber} skipped — handler continues",
				agentNameForLogging, turnNumber);
		}
	}

	/// <summary>
	/// Records the turn-duration metric, the completed-turns counter, and the completion log line —
	/// shared by the single-agent path and <see cref="HandleMagenticTurnAsync"/>.
	/// </summary>
	private void RecordTurnCompletionMetrics(
		string agentName, int turnNumber, TimeSpan elapsed, int inputTokens, int outputTokens, decimal costUsd)
	{
		var agentTag = new TagList { { AgentConventions.Name, agentName } };
		OrchestrationMetrics.TurnDuration.Record(elapsed.TotalMilliseconds, agentTag);
		OrchestrationMetrics.TurnsTotal.Add(1, agentTag);

		_logger.LogInformation("Agent {AgentName} turn {TurnNumber} completed — {InputTokens} in, {OutputTokens} out, ${Cost:F4}",
			agentName, turnNumber, inputTokens, outputTokens, costUsd);
	}

	/// <summary>
	/// Finds a setup problem the operator can fix and whose message is written to be shown, even when the agent
	/// pipeline wraps it. An <see cref="AiProviderNotConfiguredException"/> anywhere among the causes comes first.
	/// Otherwise, it is a <see cref="SkillNotFoundException"/> in the chain of inner exceptions, for a skill the agent
	/// needs that is not in this host's skill paths. Anything else stays a generic internal error.
	/// </summary>
	private static Exception? FindConfigurationError(Exception? ex)
	{
		if (AiProviderNotConfiguredException.FindIn(ex) is { } settingsError)
			return settingsError;

		for (; ex is not null; ex = ex.InnerException)
			if (ex is SkillNotFoundException)
				return ex;
		return null;
	}

	/// <summary>
	/// The message a configuration error reports. A name no agent answers to is read as a skill id (see
	/// <see cref="AgentDefinition.ResolveSkillIds"/>), so when it matches neither, the factory's "Skill 'X' not found"
	/// blamed a skill for what was really a mistyped or undiscovered agent (#1071). Both registries are asked again
	/// here, so a missing skill that a real agent or skill depends on still reports that skill.
	/// </summary>
	private string DescribeConfigurationError(Exception configError, string agentName)
	{
		if (configError is SkillNotFoundException
			&& _agentRegistry.TryGet(agentName) is null
			&& _skillRegistry.TryGet(agentName) is null)
		{
			return $"No agent or skill named '{agentName}' was found. Check that it is in this host's agent paths " +
				"(AI:Agents) or skill paths (AI:Skills).";
		}

		return configError.Message;
	}


	/// <summary>
	/// Builds the per-turn <see cref="LoadedItem"/> delta — the artifacts that arrived
	/// in the model's context window this turn. On the first turn (or whenever a
	/// registration changes mid-conversation) this includes the System prompt, Skills,
	/// native Tools, MCP Tools, and Sub-agents the registration tracker flags as new.
	/// Every turn also emits the user/assistant Messages and any tools invoked this turn.
	/// </summary>
	/// <remarks>
	/// Token accounting matches what the model receives:
	/// <list type="bullet">
	///   <item>Skills carry their own <c>Instructions</c> tokens.</item>
	///   <item>System prompt tokens = est(merged instruction) − Σ est(skill.Instructions)
	///   so System + Skills sums equal the full system message size without double-counting.</item>
	///   <item>Tools/MCP tools are sized from their JSON schema (when available) plus a
	///   floor of <c>est(name + description)</c> so a schemaless tool still has signal.</item>
	/// </list>
	/// </remarks>
	private (IReadOnlyList<LoadedItem> Items, IReadOnlyList<LoadedItemBody> Bodies, CategoryBreakdown Registrations)
		BuildTurnLoadedItems(
		string conversationId,
		AgentDefinition? agentDef,
		string userMessage,
		string assistantResponse,
		IReadOnlyList<string> toolsInvoked)
	{
		var items = new List<LoadedItem>(8 + toolsInvoked.Count);
		// Bodies are sparse — only registration items (system / skills / tools /
		// mcp / sub-agents) carry body text. Messages get their full text via
		// the separate /messages/:messageId endpoint, so they're skipped here.
		var bodies = new List<LoadedItemBody>(8);

		// Cumulative registration totals for the context bar, alongside the per-turn delta items for
		// the inspector drawer. Both are derived from the same RegistrationSnapshot and the same
		// per-item arithmetic (RegistrationBreakdownCalculator), so the bar and the drawer cannot
		// disagree about the turn they are both describing — they answer different questions
		// (running state vs. what changed) from one measurement.
		//
		// Empty when no agent context is resolvable: nothing is KNOWN to be registered, so nothing is
		// claimed. The bar then reads empty rather than inventing a figure — which is a real gap, not a
		// resolved one: a reader cannot currently tell "nothing was loaded" from "we could not see what
		// was loaded". Surfacing that distinction needs the reconciliation deferred to #517.
		var registrations = CategoryBreakdown.Empty;

		var ctx = _agentCache.TryGetContext(conversationId);
		if (ctx is not null)
		{
			var snapshot = BuildRegistrationSnapshot(ctx, agentDef);
			registrations = RegistrationBreakdownCalculator.From(snapshot);
			var delta = _registrationTracker.DiffAndUpdate(conversationId, snapshot);
			AppendRegistrationItems(items, bodies, snapshot, delta);
		}

		// Always emit messages — those are the per-turn delta the inspector itemizes.
		items.Add(new LoadedItem(
			What: "User message",
			Tokens: TokenEstimationHelper.EstimateTokens(userMessage),
			Category: ContextCategory.Messages,
			Reference: null));
		items.Add(new LoadedItem(
			What: "Assistant message",
			Tokens: TokenEstimationHelper.EstimateTokens(assistantResponse),
			Category: ContextCategory.Messages,
			Reference: null));

		foreach (var toolName in toolsInvoked)
		{
			items.Add(new LoadedItem(
				What: $"Tool: {toolName}",
				Tokens: 0,
				Category: ContextCategory.Messages,
				Reference: toolName));
		}

		return (items, bodies, registrations);
	}

	/// <summary>
	/// Projects <see cref="AgentExecutionContext"/> + <see cref="AgentDefinition"/> into the
	/// shape the tracker diffs against. Splits the agent's tool list into native vs MCP
	/// using <c>AgentExecutionContext.McpToolNames</c>; resolves skill instructions from
	/// the registry so per-skill token sizing is accurate.
	/// </summary>
	private RegistrationSnapshot BuildRegistrationSnapshot(
		AgentExecutionContext ctx,
		AgentDefinition? agentDef)
	{
		// A skill being in scope does not mean its body is in the prompt: the framework serves Tier-2
		// bodies on demand by default, and the merge that built ctx.Instruction deliberately omits them.
		// Carrying that distinction is what stops the context bar sizing the system prompt as
		// "instruction minus every registered skill" and subtracting text that was never there (#507).
		var disclosedOnDemand = ctx.DisclosedOnDemandSkillIds;
		var skills = new List<SkillRegistration>();
		if (ctx.SkillIds is not null)
		{
			foreach (var id in ctx.SkillIds)
			{
				var skill = _skillRegistry.TryGet(id);
				if (skill is null) continue;
				skills.Add(new SkillRegistration(
					skill.Id,
					skill.Name,
					skill.Instructions,
					InlinedInPrompt: disclosedOnDemand?.Contains(skill.Id) != true));
			}
		}

		var mcpNames = ctx.McpToolNames ?? (IReadOnlySet<string>)new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var native = new List<ToolRegistration>();
		var mcp = new List<ToolRegistration>();
		if (ctx.Tools is not null)
		{
			foreach (var tool in ctx.Tools)
			{
				var aiFunc = tool as AIFunction;
				string? schema = aiFunc?.JsonSchema.ToString();
				var reg = new ToolRegistration(tool.Name, tool.Description, schema);
				if (mcpNames.Contains(tool.Name)) mcp.Add(reg);
				else native.Add(reg);
			}
		}

		// Sub-agents: only AGENT.md-discoverable peers count for the Agents lane today. Self-exclusion
		// is the same rule PeerAgentContextProvider applies to the prompt injection itself (#518) —
		// shared via PeerAgentContextFormatter.GetPeers so the two never drift into different filters.
		var subAgents = agentDef is null
			? []
			: Application.AI.Common.Services.Agent.PeerAgentContextFormatter.GetPeers(_agentRegistry, agentDef.Id);

		return new RegistrationSnapshot(
			SystemPromptText: ctx.Instruction,
			Skills: skills,
			NativeTools: native,
			McpTools: mcp,
			SubAgents: subAgents);
	}

	/// <summary>
	/// Emits one <see cref="LoadedItem"/> per registration delta entry into <paramref name="items"/>
	/// and, in lockstep, one <see cref="LoadedItemBody"/> per item into <paramref name="bodies"/>.
	/// Per-item sizing goes through <see cref="RegistrationBreakdownCalculator"/> — the same methods the
	/// context bar sums — so the drawer and the bar cannot quote different numbers for one turn. That
	/// includes charging nothing for a skill body the prompt does not contain (#507).
	/// Body capture pairs each LoadedItem with its actual text (composed system prompt, skill
	/// instructions, tool JSON schema, MCP descriptor, sub-agent description) so the dashboard
	/// drawer can render the real content via the lazy
	/// <c>GET /sessions/:id/turns/:turn/loaded/:idx/body</c> endpoint.
	/// </summary>
	private static void AppendRegistrationItems(
		List<LoadedItem> items,
		List<LoadedItemBody> bodies,
		RegistrationSnapshot snapshot,
		RegistrationDelta delta)
	{
		if (delta.SystemPromptIsNew && !string.IsNullOrEmpty(snapshot.SystemPromptText))
		{
			items.Add(new LoadedItem(
				What: "System prompt",
				Tokens: RegistrationBreakdownCalculator.SystemPromptTokens(snapshot),
				Category: ContextCategory.System,
				Reference: null));
			bodies.Add(new LoadedItemBody(items.Count - 1, snapshot.SystemPromptText));
		}

		foreach (var skill in delta.NewSkills)
		{
			items.Add(new LoadedItem(
				What: $"Skill: {skill.Name}",
				Tokens: RegistrationBreakdownCalculator.TokensFor(skill),
				Category: ContextCategory.Skills,
				Reference: skill.Id));
			if (!string.IsNullOrEmpty(skill.InstructionsText))
				bodies.Add(new LoadedItemBody(items.Count - 1, skill.InstructionsText));
		}

		foreach (var tool in delta.NewNativeTools)
		{
			items.Add(new LoadedItem(
				What: $"Tool: {tool.Name}",
				Tokens: RegistrationBreakdownCalculator.TokensFor(tool),
				Category: ContextCategory.Tools,
				Reference: tool.Name));
			var body = BuildToolBody(tool);
			if (!string.IsNullOrEmpty(body))
				bodies.Add(new LoadedItemBody(items.Count - 1, body));
		}

		foreach (var tool in delta.NewMcpTools)
		{
			items.Add(new LoadedItem(
				What: $"MCP: {tool.Name}",
				Tokens: RegistrationBreakdownCalculator.TokensFor(tool),
				Category: ContextCategory.Mcp,
				Reference: tool.Name));
			var body = BuildToolBody(tool);
			if (!string.IsNullOrEmpty(body))
				bodies.Add(new LoadedItemBody(items.Count - 1, body));
		}

		foreach (var peer in delta.NewSubAgents)
		{
			items.Add(new LoadedItem(
				What: $"Agent: {peer.Name}",
				Tokens: RegistrationBreakdownCalculator.TokensFor(peer),
				Category: ContextCategory.Agents,
				Reference: peer.Id));
			if (!string.IsNullOrEmpty(peer.Description))
				bodies.Add(new LoadedItemBody(items.Count - 1, peer.Description));
		}
	}

	/// <summary>
	/// Builds the drawer body text for a tool / MCP-tool registration. Prefers
	/// the JSON schema (what the LLM actually sees) and falls back to a "Name —
	/// Description" line so a tool without a serialised schema still has
	/// something readable to render.
	/// </summary>
	private static string BuildToolBody(ToolRegistration tool)
	{
		if (!string.IsNullOrEmpty(tool.SchemaText)) return tool.SchemaText;
		if (!string.IsNullOrEmpty(tool.Description)) return $"{tool.Name} — {tool.Description}";
		return tool.Name;
	}

	/// <summary>
	/// Treats each extracted tool exchange for durable, model-facing replay and builds the persisted
	/// record for it (#249 item 6).
	/// </summary>
	/// <remarks>
	/// Enforces the severity-one invariant structurally rather than by caller discipline: every record
	/// this method returns has a non-null <c>ToolCallRecord.Output</c>, substituting
	/// <see cref="IToolCallReplayTreatment.NoResultPlaceholder"/> for an orphaned call
	/// (<see cref="ToolExchange.HasResult"/> false) rather than persisting one with no result — a
	/// persisted assistant <c>tool_calls</c> message with no matching result message is a malformed
	/// conversation a provider rejects, permanently, on every subsequent turn.
	/// <para>
	/// <c>ToolCallRecord.DurationMs</c> is set to <c>0</c> — no per-call wall-clock timer feeds
	/// this path today, matching the same placeholder <c>ApproveChangeProposalCommandHandler</c> and its
	/// siblings already use where a real duration isn't tracked. Adding one is out of scope for a
	/// replay-memory feature.
	/// </para>
	/// <para>
	/// Checks <see cref="IToolCallReplayTreatment.Enabled"/> first and returns empty when a deployment
	/// has opted the feature off — the check has to live here, before any treatment work happens, not
	/// after: treating a payload and then discarding it would still have run the sanitize/redact pass
	/// this method exists to gate, and would leave a caller-visible difference between "opted out" and
	/// "genuinely made no tool calls" only in the log, never in what gets persisted.
	/// </para>
	/// <para>
	/// Caps the turn at <see cref="IToolCallReplayTreatment.MaxCallsPerTurn"/> records for the same
	/// before-any-work reason, keeping the newest and logging how many it dropped. This is the
	/// write-side half of the bound; it cannot be the whole of it, because it does nothing for rows
	/// persisted before the cap existed — <c>ConversationMessageMapping.ToChatMessages</c> enforces the
	/// read-side character budget that covers those, and trims from the same end so the two compose
	/// into one coherent policy rather than a middle slice.
	/// </para>
	/// </remarks>
	private IReadOnlyList<ToolCallRecord> BuildTreatedToolCallRecords(IReadOnlyList<ToolExchange> exchanges)
	{
		if (exchanges.Count == 0 || !_toolCallReplayTreatment.Enabled)
			return [];

		// Read once into a local, not four times off IOptionsMonitor.CurrentValue: a hot config reload
		// between the comparison and the Take would apply one limit while reporting another, or skip the
		// cap entirely. Same reason DurableTranscript snapshots its own budget at construction — half a
		// policy applied mid-decision is worse than either whole one.
		var maxCallsPerTurn = _toolCallReplayTreatment.MaxCallsPerTurn;

		// Bound what one turn persists before treating anything, for the same reason the Enabled check
		// above comes first: treating a payload and then discarding it would still have run the
		// sanitize/redact pass this cap exists to avoid paying for. Nothing upstream bounds this — the
		// framework's per-request iteration limit caps tool-calling ROUNDS, while the chat client is
		// built with concurrent invocation allowed, so one round's parallel calls are unbounded.
		//
		// Newest-first, matching ConversationMessageMapping's read-side budget exactly. The two halves
		// of one policy must trim from the same end: keeping the earliest here and the newest there
		// would compose into a middle slice — neither the beginning of the turn's reasoning nor its
		// conclusions — and would make the read side's contiguous-newest-tail guarantee false of the
		// system even though it holds of that method. Newest is the right shared direction because this
		// is a memory, not an audit log: a later turn reasons about what the agent last found, and the
		// assistant prose persisted beside these records summarizes the outcome rather than the opening
		// moves.
		var admitted = exchanges;
		if (exchanges.Count > maxCallsPerTurn)
		{
			var dropped = exchanges.Count - maxCallsPerTurn;
			_logger.LogWarning(
				"[ToolCallReplay] Turn produced {Total} tool calls, above the {Cap} persisted per turn; " +
				"dropping the {Dropped} earliest from replay history.",
				exchanges.Count, maxCallsPerTurn, dropped);

			admitted = exchanges
				.OrderBy(e => e.RoundOrdinal)
				.TakeLast(maxCallsPerTurn)
				.ToList();
		}

		var records = new List<ToolCallRecord>(admitted.Count);
		foreach (var exchange in admitted)
		{
			var treatedInput = string.IsNullOrEmpty(exchange.ArgsJson)
				? null
				: _toolCallReplayTreatment.Treat(exchange.ArgsJson, exchange.ToolName);

			var treatedOutput = exchange.HasResult
				? _toolCallReplayTreatment.Treat(exchange.ResultText ?? string.Empty, exchange.ToolName)
				: _toolCallReplayTreatment.NoResultPlaceholder;

			records.Add(new ToolCallRecord(
				exchange.ToolName,
				treatedInput,
				treatedOutput,
				DurationMs: 0,
				CallId: exchange.CallId,
				RoundOrdinal: exchange.RoundOrdinal));
		}

		return records;
	}

	/// <summary>
	/// Extracts text content from the agent RunAsync response.
	/// Handles <see cref="AgentResponse"/>, <see cref="ChatResponse"/>, string, and reflection fallbacks.
	/// </summary>
	private static string ExtractResponseText(object? response)
	{
		if (response is null)
			return string.Empty;

		if (response is string str)
			return str;

		if (response is AgentResponse agentResponse)
			return agentResponse.Text ?? string.Empty;

		if (response is ChatResponse chatResponse)
		{
			var textParts = chatResponse.Messages
				.Where(m => m.Role == ChatRole.Assistant)
				.SelectMany(m => m.Contents.OfType<TextContent>())
				.Select(tc => tc.Text);

			return string.Join("\n", textParts);
		}

		var textProp = response.GetType().GetProperty("Text")
			?? response.GetType().GetProperty("Content");
		if (textProp != null)
			return textProp.GetValue(response)?.ToString() ?? string.Empty;

		return response.ToString() ?? string.Empty;
	}
}
