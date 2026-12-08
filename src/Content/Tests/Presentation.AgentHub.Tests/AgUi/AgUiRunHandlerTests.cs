using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Application.AI.Common.Exceptions;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.AI;
using Application.AI.Common.Services;
using Application.AI.Common.Services.AI;
using Application.Common.Exceptions.ExceptionTypes;
using Application.Core.CQRS.Agents.ExecuteAgentTurn;
using Domain.AI.Budget;
using Domain.AI.Telemetry.Conventions;
using FluentAssertions;
using Infrastructure.AI.Conversations;
using MediatR;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Presentation.AgentHub.AgUi;
using Presentation.AgentHub.Tests.Telemetry;
using Xunit;
using Application.AI.Common.Models.Conversations;

namespace Presentation.AgentHub.Tests.AgUi;

public sealed class AgUiRunHandlerTests
{
    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static ClaimsPrincipal MakeUser(string oid) =>
        new(new ClaimsIdentity([new Claim("oid", oid)], "test"));

    /// <summary>
    /// A principal carrying <c>sub</c> and nothing else — the shape of a non-Entra OIDC token.
    /// </summary>
    private static ClaimsPrincipal MakeSubOnlyUser(string sub) =>
        new(new ClaimsIdentity([new Claim("sub", sub)], "test"));

    private static RunAgentInput MakeInput(string threadId, string userContent) =>
        MakeInput(threadId, userContent, Guid.NewGuid().ToString());

    private static RunAgentInput MakeInput(string threadId, string userContent, string userMessageId) =>
        new()
        {
            ThreadId = threadId,
            RunId = Guid.NewGuid().ToString(),
            Messages =
            [
                new AgUiMessage { Id = userMessageId, Role = "user", Content = userContent }
            ]
        };

    private static ConversationRecord MakeRecord(string id, string userId, string agentName = "test-agent") =>
        new(id, agentName, userId,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            [], null, null);

    private static AgentTurnResult MakeSuccessResult(string response) =>
        new()
        {
            Success = true,
            Response = response,
            UpdatedHistory = [new ChatMessage(ChatRole.Assistant, response)]
        };

    private static AgentTurnResult MakeSuccessResultWithUsage(
        string response, int inputTokens = 150, int outputTokens = 80,
        int cacheRead = 40, int cacheWrite = 10, decimal costUsd = 0.003m,
        string model = "gpt-4o", List<string>? tools = null) =>
        new()
        {
            Success = true,
            Response = response,
            UpdatedHistory = [new ChatMessage(ChatRole.Assistant, response)],
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            CacheRead = cacheRead,
            CacheWrite = cacheWrite,
            CostUsd = costUsd,
            Model = model,
            ToolsInvoked = tools ?? [],
        };

    private static AgentTurnResult MakeFailureResult(string error) =>
        new()
        {
            Success = false,
            Response = string.Empty,
            UpdatedHistory = [],
            Error = error
        };

    private static AgentTurnResult MakeConfigFailureResult(string error) =>
        new()
        {
            Success = false,
            Response = string.Empty,
            UpdatedHistory = [],
            Error = error,
            ErrorKind = AgentTurnErrorKind.Configuration
        };

    /// <summary>
    /// Wires a store that resolves <paramref name="threadId"/> for <paramref name="userId"/> and a
    /// mediator whose turn returns <paramref name="result"/> — success or failure alike.
    /// </summary>
    private static (Mock<IMediator> Mediator, Mock<IConversationStore> Store) SetupTurn(
        string threadId, string userId, AgentTurnResult result)
    {
        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();
        store.Setup(s => s.GetAsync(threadId, userId, It.IsAny<CancellationToken>()))
             .ReturnsAsync(MakeRecord(threadId, userId));
        store.Setup(s => s.GetHistoryForDispatch(threadId, userId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync([]);
        store.Setup(s => s.AppendMessageAsync(threadId, userId, It.IsAny<ConversationMessage>(), It.IsAny<CancellationToken>()))
             .Returns(Task.CompletedTask);
        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
                .Returns(() => Admitted(result));
        return (mediator, store);
    }

    /// <summary>
    /// Stands in for the turn handler: admits the turn, which stores the caller's message (#964), then returns
    /// <paramref name="result"/>. A mock that skips this is a turn the pipeline stopped before the handler.
    /// </summary>
    private static async Task<AgentTurnResult> Admitted(AgentTurnResult result)
    {
        await AgentTurnAdmission.AdmitCurrentAsync(CancellationToken.None);
        return result;
    }

    /// <summary>
    /// The run gauge must return to zero however the run ends.
    /// </summary>
    /// <remarks>
    /// <para>
    /// What this transport can honestly count is a run. It used to increment the shared active-sessions
    /// gauge when a session was opened, and there is no moment here that could ever decrement it — a
    /// stateless request leaves the conversation's session open for the next one — so its contribution
    /// was "conversations this transport has ever started", climbing forever and summed with two other
    /// transports answering two other questions (issue #289).
    /// </para>
    /// <para>
    /// The failing case is why the decrement lives in a <c>finally</c>. An up-down counter skipped on
    /// the failure path does not merely under-report; it never recovers, because nothing ever subtracts
    /// the run that errored, and the floor it leaves behind is permanent.
    /// </para>
    /// <para>
    /// Both halves of each assertion earn their place. A gauge nobody touches also nets to zero, so the
    /// measurement count is what proves the instrument was reached at all — every unit test over this
    /// path passed while the leak was live precisely because none of them could see it.
    /// </para>
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleRunAsync_RunEnds_GivesTheRunCountBack(bool turnSucceeds)
    {
        var threadId = turnSucceeds ? "conv-gauge" : "conv-gauge-fail";
        const string userId = "user-1";

        var result = turnSucceeds ? MakeSuccessResult("ok") : MakeFailureResult("boom");
        var (mediator, store) = SetupTurn(threadId, userId, result);
        var handler = BuildHandler(mediator, store);

        using var probe = new GaugeProbe(OrchestrationConventions.RunsActive);
        using var ms = new MemoryStream();
        await handler.HandleRunAsync(MakeInput(threadId, "Hi"), new AgUiEventWriter(ms), MakeUser(userId));

        probe.Measurements.Should().Be(2, "the run must be counted up when it starts and down when it ends");
        probe.Net.Should().Be(0, "a finished run is not a run in flight");
    }

    [Fact]
    public async Task HandleRunAsync_ConversationChangedWhileQueued_DispatchesAgainstTheRereadRecord()
    {
        // The record is loaded before the turn lease is taken, so by the time this turn is exclusive
        // the turn it waited behind — possibly in another host — may already have appended to the
        // transcript. Dispatching from the pre-lease snapshot numbers this turn as though that never
        // happened, and calls the model with settings that have since been replaced.
        const string threadId = "conv-reread";
        const string userId = "user-1";

        var stale = MakeRecord(threadId, userId);

        // The turn that landed while this one queued wrote BOTH halves of what it produces: the
        // exchange, and the conversation's running telemetry. A fixture that advanced only the
        // transcript would describe a state no completed turn can leave behind.
        var fresh = stale with
        {
            Messages =
            [
                new ConversationMessage(Guid.NewGuid(), MessageRole.User, "earlier", DateTimeOffset.UtcNow),
                new ConversationMessage(Guid.NewGuid(), MessageRole.Assistant, "answered", DateTimeOffset.UtcNow),
            ],
            Telemetry = TelemetryAccumulator.Zero with { TurnCount = 1 },
        };

        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();

        // First read is the one before the lease; every read after it sees the newer transcript.
        store.SetupSequence(s => s.GetAsync(threadId, userId, It.IsAny<CancellationToken>()))
             .ReturnsAsync(stale)
             .ReturnsAsync(fresh);
        store.Setup(s => s.GetHistoryForDispatch(threadId, userId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync([]);
        store.Setup(s => s.AppendMessageAsync(threadId, userId, It.IsAny<ConversationMessage>(), It.IsAny<CancellationToken>()))
             .Returns(Task.CompletedTask);

        ExecuteAgentTurnCommand? dispatched = null;
        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
                .Callback<object, CancellationToken>((c, _) => dispatched = (ExecuteAgentTurnCommand)c)
                .Returns(() => Admitted(MakeSuccessResult("ok")));

        var handler = BuildHandler(mediator, store);

        using var ms = new MemoryStream();
        await handler.HandleRunAsync(MakeInput(threadId, "Hi"), new AgUiEventWriter(ms), MakeUser(userId));

        dispatched.Should().NotBeNull();
        dispatched!.TurnNumber.Should().Be(fresh.Telemetry!.TurnCount + 1,
            "the turn must be numbered from the conversation as it stands once the lease is held, not "
            + "from the snapshot taken before waiting for it — the stale record would number this 1");
    }

    [Fact]
    public async Task HandleRunAsync_LeaseLostMidTurn_StopsTheTurnAndSaysWhy()
    {
        // The lease's expiry means a stalled host can have its lease taken while its turn is still
        // running. If that is not linked into the turn's token, the losing host keeps writing to a
        // transcript another host is now writing to — the concurrent turn the lease exists to
        // prevent, reintroduced by the mechanism meant to stop it. Reported distinctly from a client
        // disconnect, because both arrive as a cancellation and only one of them is routine.
        const string threadId = "conv-stolen";
        const string userId = "user-1";

        var logger = new CapturingLogger<AgUiRunHandler>();
        var lease = new ControllableTurnLease();
        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();

        store.Setup(s => s.GetAsync(threadId, userId, It.IsAny<CancellationToken>()))
             .ReturnsAsync(MakeRecord(threadId, userId));
        store.Setup(s => s.GetHistoryForDispatch(threadId, userId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync([]);
        store.Setup(s => s.AppendMessageAsync(threadId, userId, It.IsAny<ConversationMessage>(), It.IsAny<CancellationToken>()))
             .Returns(Task.CompletedTask);

        // Another host takes the lease while the model call is in flight. The turn aborts only if the
        // token it was handed is the linked one — stealing the lease and throwing unconditionally
        // would prove the error message and nothing about the wiring that produces it.
        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
                .Returns<object, CancellationToken>((_, dispatchToken) =>
                {
                    lease.Steal();
                    dispatchToken.ThrowIfCancellationRequested();
                    return Task.FromResult(MakeSuccessResult("the turn was never stopped"));
                });

        var handler = BuildHandler(mediator, store, turnLease: lease, logger: logger);

        using var ms = new MemoryStream();
        await handler.HandleRunAsync(MakeInput(threadId, "Hi"), new AgUiEventWriter(ms), MakeUser(userId));

        RunErrorMessage(ParseSseFrames(ms))
            .Should().Be("This conversation was continued elsewhere; the turn was stopped.");
        logger.Logged(LogLevel.Warning, "was lost").Should().BeTrue(
            "the other half of this rule is that an ordinary disconnect must NOT log this");
        lease.Released.Should().BeTrue("the lease must be released even when the turn ends this way");
    }

    [Fact]
    public async Task HandleRunAsync_ClientDisconnectsAsTheLeaseIsLost_ReportsTheDisconnect()
    {
        // Both can be true at once, and then the disconnect is the honest explanation.
        //
        // Asserted on the log rather than on the stream, because the stream cannot tell the two
        // apart: the client is gone, so the "continued elsewhere" event is written to an already
        // cancelled token, fails, and is swallowed either way. Checking the frames here would pass
        // with the rule wrong — measured, not assumed. What survives a disconnect is the log line an
        // operator later reads, and reporting a lost lease there for an ordinary disconnect sends
        // them looking for a second host that was never involved.
        const string threadId = "conv-both";
        const string userId = "user-1";

        var logger = new CapturingLogger<AgUiRunHandler>();
        var lease = new ControllableTurnLease();
        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();

        store.Setup(s => s.GetAsync(threadId, userId, It.IsAny<CancellationToken>()))
             .ReturnsAsync(MakeRecord(threadId, userId));
        store.Setup(s => s.GetHistoryForDispatch(threadId, userId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync([]);
        store.Setup(s => s.AppendMessageAsync(threadId, userId, It.IsAny<ConversationMessage>(), It.IsAny<CancellationToken>()))
             .Returns(Task.CompletedTask);

        using var caller = new CancellationTokenSource();
        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
                .Returns<object, CancellationToken>((_, dispatchToken) =>
                {
                    lease.Steal();
                    caller.Cancel();
                    dispatchToken.ThrowIfCancellationRequested();
                    return Task.FromResult(MakeSuccessResult("the turn was never stopped"));
                });

        var handler = BuildHandler(mediator, store, turnLease: lease, logger: logger);

        using var ms = new MemoryStream();
        await handler.HandleRunAsync(
            MakeInput(threadId, "Hi"), new AgUiEventWriter(ms), MakeUser(userId), caller.Token);

        logger.Logged(LogLevel.Warning, "was lost").Should().BeFalse(
            "the client disconnected, which explains the cancellation without invoking a second host");
        ParseSseFrames(ms).Select(EventType).Should().NotContain(AgUiEventType.RunError);
        lease.Released.Should().BeTrue();
    }

    [Fact]
    public async Task HandleRunAsync_ClientDisconnects_EndsQuietlyRatherThanReportingALostLease()
    {
        // The control for the test above. A disconnect and a stolen lease both surface as a
        // cancellation, so a handler that reported "continued elsewhere" for either would look
        // correct in the stolen case while lying in the ordinary one.
        const string threadId = "conv-disconnect";
        const string userId = "user-1";

        var lease = new ControllableTurnLease();
        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();

        store.Setup(s => s.GetAsync(threadId, userId, It.IsAny<CancellationToken>()))
             .ReturnsAsync(MakeRecord(threadId, userId));
        store.Setup(s => s.GetHistoryForDispatch(threadId, userId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync([]);
        store.Setup(s => s.AppendMessageAsync(threadId, userId, It.IsAny<ConversationMessage>(), It.IsAny<CancellationToken>()))
             .Returns(Task.CompletedTask);

        // Cancelled, but the lease was never lost.
        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new OperationCanceledException());

        var handler = BuildHandler(mediator, store, turnLease: lease);

        using var ms = new MemoryStream();
        await handler.HandleRunAsync(MakeInput(threadId, "Hi"), new AgUiEventWriter(ms), MakeUser(userId));

        ParseSseFrames(ms).Select(EventType).Should().NotContain(AgUiEventType.RunError);
        lease.Released.Should().BeTrue();
    }

    [Fact]
    public async Task HandleRunAsync_ConversationDeletedWhileQueued_ReportsNotFoundInsteadOfDispatching()
    {
        // The conversation existed when this run started and was gone by the time it held the lease.
        // Dispatching anyway spends a model call on a transcript that no longer exists and then fails
        // on the append, reported as an unexpected error rather than as what actually happened.
        const string threadId = "conv-deleted";
        const string userId = "user-1";

        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();

        store.SetupSequence(s => s.GetAsync(threadId, userId, It.IsAny<CancellationToken>()))
             .ReturnsAsync(MakeRecord(threadId, userId))
             .ReturnsAsync((ConversationRecord?)null);

        var handler = BuildHandler(mediator, store);

        using var ms = new MemoryStream();
        await handler.HandleRunAsync(MakeInput(threadId, "Hi"), new AgUiEventWriter(ms), MakeUser(userId));

        RunErrorMessage(ParseSseFrames(ms)).Should().Be("Conversation not found.");
        mediator.Verify(
            m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static string RunErrorMessage(IEnumerable<JsonDocument> frames) =>
        frames.First(f => EventType(f) == AgUiEventType.RunError)
              .RootElement.GetProperty("message").GetString()!;

    /// <summary>
    /// Parses SSE frames from a MemoryStream and returns the deserialized event objects.
    /// Each frame has the form <c>data: {json}\n\n</c>.
    /// </summary>
    private static List<JsonDocument> ParseSseFrames(MemoryStream stream)
    {
        stream.Position = 0;
        var raw = Encoding.UTF8.GetString(stream.ToArray());
        var frames = raw.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        var docs = new List<JsonDocument>();

        foreach (var frame in frames)
        {
            var line = frame.Trim();
            if (!line.StartsWith("data: ", StringComparison.Ordinal))
                continue;

            var json = line["data: ".Length..];
            docs.Add(JsonDocument.Parse(json));
        }

        return docs;
    }

    private static string EventType(JsonDocument doc) =>
        doc.RootElement.GetProperty("type").GetString()!;

    private static AgUiRunHandler BuildHandler(
        Mock<IMediator> mediator,
        Mock<IConversationStore> store,
        Mock<IObservabilityStore>? observability = null,
        string environmentName = "Development",
        Mock<IConversationBudgetTracker>? budget = null,
        IConversationTurnLease? turnLease = null,
        ILogger<AgUiRunHandler>? logger = null)
    {
        if (observability is null)
        {
            observability = new Mock<IObservabilityStore>();
            observability.Setup(o => o.StartSessionAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Guid.NewGuid());
        }

        if (budget is null)
        {
            // Budget disabled by default — most tests don't exercise the conversation budget.
            budget = new Mock<IConversationBudgetTracker>();
            budget
                .Setup(b => b.GetStatusAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(ConversationBudgetStatus.Disabled);
        }

        var environment = new Mock<IHostEnvironment>();
        environment.SetupGet(e => e.EnvironmentName).Returns(environmentName);

        return new AgUiRunHandler(
            mediator.Object,
            store.Object,
            observability.Object,
            // The real recorder over the mocked stores, for the same reason as the lease below: a mocked
            // recorder would make these tests assertions about an interface rather than about what
            // actually reaches the observability row, which is the whole subject.
            new ConversationTelemetryRecorder(
                observability.Object, store.Object, NullLogger<ConversationTelemetryRecorder>.Instance),
            // The real in-process lease by default, not a mock: a mocked one returns a null handle,
            // and every test below would then run a turn that never leased anything.
            turnLease ?? new InProcessConversationTurnLease(),
            new AgUiEventWriterAccessor(),
            budget.Object,
            // The two limits are stubbed explicitly: an unconfigured Moq int property returns 0, and a
            // zero limit drops every replayed tool call rather than meaning "unlimited".
            Mock.Of<IToolCallReplayTreatment>(t =>
                t.Enabled == true && t.MaxCallsPerTurn == 32 && t.MaxReplayedChars == 65536),
            environment.Object,
            logger ?? NullLogger<AgUiRunHandler>.Instance);
    }

    // -------------------------------------------------------------------------
    // Tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task HandleRunAsync_ConversationNotFound_EmitsRunStartedThenRunError()
    {
        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();
        store.Setup(s => s.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync((ConversationRecord?)null);

        var handler = BuildHandler(mediator, store);
        var input = MakeInput("no-such-thread", "hello");
        var user = MakeUser("user-1");

        using var ms = new MemoryStream();
        var writer = new AgUiEventWriter(ms);

        await handler.HandleRunAsync(input, writer, user);

        var frames = ParseSseFrames(ms);
        frames.Should().HaveCountGreaterThanOrEqualTo(2);
        EventType(frames[0]).Should().Be(AgUiEventType.RunStarted);
        EventType(frames[1]).Should().Be(AgUiEventType.RunError);
        frames.Should().NotContain(f => EventType(f) == AgUiEventType.RunFinished);

        mediator.Verify(m => m.Send(It.IsAny<IRequest<AgentTurnResult>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HandleRunAsync_SubOnlyToken_IsRecognisedAsTheOwner()
    {
        // The drift this covers, behaviourally rather than structurally: GetCallerId used to be a
        // hand-rolled copy of the shared ladder whose comment claimed it "mirrors" the authority. It
        // stopped mirroring it when the shared ladder learned to accept "sub", so a non-Entra OIDC
        // caller who owned the conversation everywhere else in the harness was rejected here.
        // CallerIdentityResolutionBoundaryTests stops a fourth ladder appearing; this asserts the
        // outcome that mattered — the owner is let in.
        const string threadId = "conv-sub-owner";
        const string sub = "sub-only-owner";

        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();
        // Keyed on `sub` as the caller, which is the assertion: the handler has to resolve a sub-only
        // token to that id and hand it to the store. If it resolved to anything else these setups
        // would not match and the run would fail on a null record instead of succeeding.
        store.Setup(s => s.GetAsync(threadId, sub, It.IsAny<CancellationToken>()))
             .ReturnsAsync(MakeRecord(threadId, sub));
        store.Setup(s => s.GetHistoryForDispatch(threadId, sub, It.IsAny<int>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync([]);
        store.Setup(s => s.AppendMessageAsync(threadId, sub, It.IsAny<ConversationMessage>(), It.IsAny<CancellationToken>()))
             .Returns(Task.CompletedTask);
        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
                .Returns(() => Admitted(MakeSuccessResult("Hello.")));

        var handler = BuildHandler(mediator, store);

        using var ms = new MemoryStream();
        await handler.HandleRunAsync(
            MakeInput(threadId, "Hi"), new AgUiEventWriter(ms), MakeSubOnlyUser(sub));

        var frames = ParseSseFrames(ms);
        frames.Should().NotContain(f => EventType(f) == AgUiEventType.RunError,
            "a sub-only owner must not be treated as an intruder");
        frames.Should().Contain(f => EventType(f) == AgUiEventType.RunFinished);
    }

    [Fact]
    public async Task HandleRunAsync_SubOnlyToken_StillCannotReadAnotherOwnersThread()
    {
        // The other half: accepting "sub" must widen who is recognised, never who is authorised.
        // Without this, "resolve sub to the owner id" and "resolve sub to whatever the record says"
        // look identical from the test above.
        const string threadId = "conv-sub-intruder";

        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();
        // The store refuses, because ownership is now its decision rather than the handler's. Stubbed
        // to throw exactly what the real implementations throw: what this test proves is that the
        // handler turns that refusal into a RunError and dispatches nothing — not that it re-derives
        // the ownership rule itself, which it deliberately no longer does.
        store.Setup(s => s.GetAsync(threadId, "someone-else", It.IsAny<CancellationToken>()))
             .ThrowsAsync(new ConversationAccessDeniedException());

        var handler = BuildHandler(mediator, store);

        using var ms = new MemoryStream();
        await handler.HandleRunAsync(
            MakeInput(threadId, "Hi"), new AgUiEventWriter(ms), MakeSubOnlyUser("someone-else"));

        var frames = ParseSseFrames(ms);
        // The message, not merely the presence of an error. This stream reports refusals and faults
        // through the same event, so asserting only "a RunError happened" would still pass if the
        // refusal fell through to the generic handler and reached the client as "an error occurred".
        RunErrorMessage(frames).Should().Be("Access denied.");
        frames.Should().NotContain(f => EventType(f) == AgUiEventType.RunFinished);
        mediator.Verify(
            m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HandleRunAsync_WrongUser_EmitsRunError()
    {
        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();
        // Refused by the store, which is where ownership now lives. See the sub-only intruder test
        // above for why this is stubbed as a throw rather than as a record the handler must reject.
        store.Setup(s => s.GetAsync("conv-1", "different-user", It.IsAny<CancellationToken>()))
             .ThrowsAsync(new ConversationAccessDeniedException());

        var handler = BuildHandler(mediator, store);
        var input = MakeInput("conv-1", "hello");
        var intruder = MakeUser("different-user");

        using var ms = new MemoryStream();
        var writer = new AgUiEventWriter(ms);

        await handler.HandleRunAsync(input, writer, intruder);

        var frames = ParseSseFrames(ms);
        RunErrorMessage(frames).Should().Be("Access denied.",
            "a refusal must reach the client as a refusal, not as a generic failure");
        frames.Should().NotContain(f => EventType(f) == AgUiEventType.RunFinished);

        mediator.Verify(m => m.Send(It.IsAny<IRequest<AgentTurnResult>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [MemberData(nameof(RejectionCases.All), MemberType = typeof(RejectionCases))]
    public async Task HandleRunAsync_RejectedBeforeAdmission_StoresNothingAndTellsTheClientToDropIt(Exception refusal, string toldTheCaller)
    {
        // #959, #964: the next run reads history back from the store unscreened, so a refused message must never be
        // stored. It is stored only once the turn is admitted, so a refusal has nothing to remove. The client shows the
        // message from the moment it is sent, and the code tells it to drop it (#1036).
        var (mediator, store) = SetupRefusableTurn();
        const string threadId = RefusedThread, userId = RefusedUser;
        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(refusal);

        var frames = await RunAsync(mediator, store, threadId, userId);

        RunErrorMessage(frames).Should().Be(toldTheCaller, "a rejection is reported as one, not as an error");
        RunErrorCode(frames).Should().Be(AgUiErrorCodes.MessageRemoved);
        frames.Should().NotContain(f => EventType(f) == AgUiEventType.RunFinished);
        store.Verify(s => s.AppendMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ConversationMessage>(),
            It.IsAny<CancellationToken>()), Times.Never, "nothing of a turn that was never admitted is stored");
        store.Verify(s => s.TruncateFromMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(),
            It.IsAny<CancellationToken>()), Times.Never, "there is nothing to remove");
    }

    [Fact]
    public async Task HandleRunAsync_FailureBeforeAdmission_StoresNothingAndTellsTheClientToDropIt()
    {
        // A failure before screening (identity, a timeout) used to leave the message stored and replayed unscreened.
        var (mediator, store) = SetupRefusableTurn();
        const string threadId = RefusedThread, userId = RefusedUser;
        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TimeoutException());

        var frames = await RunAsync(mediator, store, threadId, userId);

        RunErrorCode(frames).Should().Be(AgUiErrorCodes.MessageRemoved);
        store.Verify(s => s.AppendMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ConversationMessage>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HandleRunAsync_RejectedAfterAdmission_KeepsTheMessageAndSendsNoCode()
    {
        // An output-side block raised after the model answered must not hide a message the conversation still holds.
        var (mediator, store) = SetupRefusableTurn();
        const string threadId = RefusedThread, userId = RefusedUser;
        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    await AgentTurnAdmission.AdmitCurrentAsync(CancellationToken.None);
                    throw new ContentSafetyException("Response contained harmful content.", "violence");
                });

        var frames = await RunAsync(mediator, store, threadId, userId);

        RunErrorCode(frames).Should().BeNull();
        store.Verify(s => s.AppendMessageAsync(threadId, userId,
            It.Is<ConversationMessage>(m => m.Role == MessageRole.User), It.IsAny<CancellationToken>()), Times.Once);
    }

    private const string RefusedThread = "conv-refused";
    private const string RefusedUser = "user-1";

    private static (Mock<IMediator> Mediator, Mock<IConversationStore> Store) SetupRefusableTurn()
    {
        const string threadId = RefusedThread, userId = RefusedUser;
        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();
        store.Setup(s => s.GetAsync(threadId, userId, It.IsAny<CancellationToken>()))
             .ReturnsAsync(MakeRecord(threadId, userId));
        store.Setup(s => s.GetHistoryForDispatch(threadId, userId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync([]);
        store.Setup(s => s.AppendMessageAsync(threadId, userId, It.IsAny<ConversationMessage>(), It.IsAny<CancellationToken>()))
             .Returns(Task.CompletedTask);
        return (mediator, store);
    }

    private async Task<List<JsonDocument>> RunAsync(
        Mock<IMediator> mediator, Mock<IConversationStore> store, string threadId, string userId)
    {
        using var ms = new MemoryStream();
        await BuildHandler(mediator, store).HandleRunAsync(
            MakeInput(threadId, "refused text", Guid.NewGuid().ToString()), new AgUiEventWriter(ms), MakeUser(userId));
        return ParseSseFrames(ms);
    }

    private static string? RunErrorCode(IEnumerable<JsonDocument> frames)
    {
        var error = frames.Single(f => EventType(f) == AgUiEventType.RunError);
        return error.RootElement.TryGetProperty("code", out var c) ? c.GetString() : null;
    }

    [Fact]
    public async Task HandleRunAsync_ConversationBudgetExhausted_EmitsAssistantMessageThenRunFinished_NoDispatch()
    {
        const string threadId = "conv-budget";
        const string userId = "user-1";

        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();
        store.Setup(s => s.GetAsync(threadId, userId, It.IsAny<CancellationToken>()))
             .ReturnsAsync(MakeRecord(threadId, userId));
        store.Setup(s => s.GetHistoryForDispatch(threadId, userId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new List<ConversationMessage>());

        var budget = new Mock<IConversationBudgetTracker>();
        budget
            .Setup(b => b.GetStatusAsync(threadId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConversationBudgetStatus(true, 100, 100));

        var handler = BuildHandler(mediator, store, budget: budget);
        var input = MakeInput(threadId, "hello");
        var user = MakeUser(userId);

        using var ms = new MemoryStream();
        var writer = new AgUiEventWriter(ms);

        await handler.HandleRunAsync(input, writer, user);

        var frames = ParseSseFrames(ms);
        // Graceful: a normal assistant text message + RunFinished, never a RunError.
        frames.Should().Contain(f => EventType(f) == AgUiEventType.TextMessageContent);
        frames.Should().Contain(f => EventType(f) == AgUiEventType.RunFinished);
        frames.Should().NotContain(f => EventType(f) == AgUiEventType.RunError);

        mediator.Verify(
            m => m.Send(It.IsAny<IRequest<AgentTurnResult>>(), It.IsAny<CancellationToken>()), Times.Never,
            "no LLM turn should be dispatched once the conversation budget is exhausted");

        // #964: the message was never screened, so storing it would replay it once the budget comes back.
        store.Verify(s => s.AppendMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ConversationMessage>(),
            It.IsAny<CancellationToken>()), Times.Never, "neither the message nor the notice is stored");
    }

    [Fact]
    public async Task HandleRunAsync_ConfigurationError_InDevelopment_SurfacesActionableMessage()
    {
        const string threadId = "conv-cfg-dev";
        const string userId = "user-cfg";
        const string actionable =
            "Anthropic client is not configured. Set AppConfig:AI:AgentFramework:Endpoint and ApiKey.";

        var (mediator, store) = SetupTurn(threadId, userId, MakeConfigFailureResult(actionable));
        var handler = BuildHandler(mediator, store, environmentName: "Development");

        using var ms = new MemoryStream();
        await handler.HandleRunAsync(MakeInput(threadId, "Hi"), new AgUiEventWriter(ms), MakeUser(userId));

        RunErrorMessage(ParseSseFrames(ms)).Should().Be(actionable);
    }

    [Fact]
    public async Task HandleRunAsync_ConfigurationError_InProduction_StaysGeneric()
    {
        const string threadId = "conv-cfg-prod";
        const string userId = "user-cfg";
        const string actionable =
            "Anthropic client is not configured. Set AppConfig:AI:AgentFramework:Endpoint and ApiKey.";

        var (mediator, store) = SetupTurn(threadId, userId, MakeConfigFailureResult(actionable));
        var handler = BuildHandler(mediator, store, environmentName: "Production");

        using var ms = new MemoryStream();
        await handler.HandleRunAsync(MakeInput(threadId, "Hi"), new AgUiEventWriter(ms), MakeUser(userId));

        RunErrorMessage(ParseSseFrames(ms)).Should().Be("The agent was unable to process your request.");
    }

    [Fact]
    public async Task HandleRunAsync_CancelledTurn_PropagatesCancellation_NoRunError()
    {
        // A cancelled turn (e.g. caller disconnect) is routine — it funnels into the
        // handler's central cancellation sink (no event emitted) rather than surfacing a
        // user-facing RunError. The run aborts gracefully without a RunError or RunFinished.
        const string threadId = "conv-cancel";
        const string userId = "user-cancel";
        var cancelled = new AgentTurnResult
        {
            Success = false,
            Response = string.Empty,
            UpdatedHistory = [],
            Error = "cancelled",
            ErrorKind = AgentTurnErrorKind.Cancelled,
        };

        var (mediator, store) = SetupTurn(threadId, userId, cancelled);
        var handler = BuildHandler(mediator, store);

        using var ms = new MemoryStream();
        var act = () => handler.HandleRunAsync(MakeInput(threadId, "Hi"), new AgUiEventWriter(ms), MakeUser(userId));

        await act.Should().NotThrowAsync();
        var frames = ParseSseFrames(ms);
        frames.Should().NotContain(f => EventType(f) == AgUiEventType.RunError);
        frames.Should().NotContain(f => EventType(f) == AgUiEventType.RunFinished);
    }

    [Theory]
    [InlineData(AgentTurnErrorKind.Internal)]
    [InlineData(AgentTurnErrorKind.Configuration)]
    public async Task HandleRunAsync_TurnFailsAfterSpending_StillChargesTheConversationBudget(AgentTurnErrorKind kind)
    {
        // #778: the run is reported as failed, but the model calls it made were already paid for.
        const string threadId = "conv-failed-spend";
        const string userId = "user-failed-spend";
        var failed = new AgentTurnResult
        {
            Success = false,
            Response = string.Empty,
            UpdatedHistory = [],
            Error = "failed",
            ErrorKind = kind,
            InputTokens = 900,
            OutputTokens = 100,
        };
        var budget = new Mock<IConversationBudgetTracker>();
        budget.Setup(b => b.GetStatusAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ConversationBudgetStatus.Disabled);

        var (mediator, store) = SetupTurn(threadId, userId, failed);
        var handler = BuildHandler(mediator, store, budget: budget);

        using var ms = new MemoryStream();
        await handler.HandleRunAsync(MakeInput(threadId, "Hi"), new AgUiEventWriter(ms), MakeUser(userId));

        budget.Verify(b => b.RecordUsageAsync(threadId, 1000, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task HandleRunAsync_TheMessageBeingSent_IsNotAlsoInTheDispatchedHistory()
    {
        // #785: the turn handler adds the user message itself. #964: it is stored only once the turn is admitted,
        // so the window read before dispatch holds only what came before it.
        const string threadId = "conv-once";
        const string userId = "user-once";
        var sending = Guid.NewGuid();
        var transcript = new List<ConversationMessage>
        {
            new(Guid.NewGuid(), MessageRole.User, "earlier", DateTimeOffset.UtcNow),
            new(Guid.NewGuid(), MessageRole.Assistant, "reply", DateTimeOffset.UtcNow),
        };
        var (mediator, store) = SetupTurn(threadId, userId, MakeSuccessResult("ok"));
        // The window as the real store answers it: the last N of what is stored.
        store.Setup(s => s.GetHistoryForDispatch(threadId, userId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, int n, CancellationToken _) =>
                (IReadOnlyList<ConversationMessage>?)transcript.TakeLast(Math.Max(0, n)).ToList());
        ExecuteAgentTurnCommand? sent = null;
        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
            .Callback<IRequest<AgentTurnResult>, CancellationToken>((c, _) => sent = (ExecuteAgentTurnCommand)c)
            .Returns(() => Admitted(MakeSuccessResult("ok")));
        var handler = BuildHandler(mediator, store);

        using var ms = new MemoryStream();
        await handler.HandleRunAsync(
            MakeInput(threadId, "Hi", sending.ToString()), new AgUiEventWriter(ms), MakeUser(userId));

        sent!.UserMessage.Should().Be("Hi");
        sent.IsUserTurn.Should().BeTrue("an AG-UI run carries the person's own message");
        sent.ConversationHistory.Select(m => m.Text).Should().Equal("earlier", "reply");
    }

    private static AgentTurnResult FailedAfterSpending(AgentTurnErrorKind kind) => new()
    {
        Success = false,
        Response = string.Empty,
        UpdatedHistory = [],
        Error = "failed",
        ErrorKind = kind,
        InputTokens = 900,
        OutputTokens = 100,
        CostUsd = 0.04m,
    };

    private static Mock<IObservabilityStore> ObservabilityWithSession(Guid sessionId)
    {
        var observability = new Mock<IObservabilityStore>();
        observability.Setup(o => o.StartSessionAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(sessionId);
        return observability;
    }

    private static void VerifyRollupCountedTheFailedTurn(Mock<IObservabilityStore> observability, Guid sessionId, Times times) =>
        observability.Verify(
            o => o.UpdateSessionMetricsAsync(
                sessionId, 1, 0, 0, 900, 100, 0, 0, 0.04m, It.IsAny<decimal>(), It.IsAny<string?>(),
                // Never the caller's token: a disconnect cancels it, and the rollup is for exactly that turn.
                It.Is<CancellationToken>(t => !t.CanBeCanceled)),
            times);

    [Theory]
    [InlineData(AgentTurnErrorKind.Internal)]
    [InlineData(AgentTurnErrorKind.Configuration)]
    public async Task HandleRunAsync_TurnFailsAfterSpending_AddsTheTurnToTheSessionRollup(AgentTurnErrorKind kind)
    {
        // #780: the budget gate trips on this spend, so the rollup the dashboards read must carry it too.
        const string threadId = "conv-failed-rollup";
        const string userId = "user-failed-rollup";
        var sessionId = Guid.NewGuid();
        var observability = ObservabilityWithSession(sessionId);
        var (mediator, store) = SetupTurn(threadId, userId, FailedAfterSpending(kind));
        var handler = BuildHandler(mediator, store, observability);

        using var ms = new MemoryStream();
        await handler.HandleRunAsync(MakeInput(threadId, "Hi"), new AgUiEventWriter(ms), MakeUser(userId));

        VerifyRollupCountedTheFailedTurn(observability, sessionId, Times.Once());
    }

    [Fact]
    public async Task HandleRunAsync_TurnCancelledAfterSpending_AddsTheTurnToTheRollupBeforeAbortingQuietly()
    {
        const string threadId = "conv-cancel-rollup";
        const string userId = "user-cancel-rollup";
        var sessionId = Guid.NewGuid();
        var observability = ObservabilityWithSession(sessionId);
        var cancelled = FailedAfterSpending(AgentTurnErrorKind.Cancelled);
        var (mediator, store) = SetupTurn(threadId, userId, cancelled);
        var handler = BuildHandler(mediator, store, observability);

        using var cts = new CancellationTokenSource();
        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cts.Cancel();
                return Task.FromResult(cancelled);
            });

        using var ms = new MemoryStream();
        await handler.HandleRunAsync(MakeInput(threadId, "Hi"), new AgUiEventWriter(ms), MakeUser(userId), cts.Token);

        VerifyRollupCountedTheFailedTurn(observability, sessionId, Times.Once());
    }

    [Fact]
    public async Task HandleRunAsync_LeaseLostDuringATurnThatSpent_DoesNotWriteTheRollup()
    {
        // The rollup is written absolute from this host's baseline; a host that has lost the conversation
        // would overwrite what the host that holds it has since recorded.
        const string threadId = "conv-lost-rollup";
        const string userId = "user-lost-rollup";
        var sessionId = Guid.NewGuid();
        var observability = ObservabilityWithSession(sessionId);
        var lease = new ControllableTurnLease();
        var cancelled = FailedAfterSpending(AgentTurnErrorKind.Cancelled);
        var (mediator, store) = SetupTurn(threadId, userId, cancelled);
        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                lease.Steal();
                return Task.FromResult(cancelled);
            });
        var handler = BuildHandler(mediator, store, observability, turnLease: lease);

        using var ms = new MemoryStream();
        await handler.HandleRunAsync(MakeInput(threadId, "Hi"), new AgUiEventWriter(ms), MakeUser(userId));

        VerifyRollupCountedTheFailedTurn(observability, sessionId, Times.Never());
    }

    [Fact]
    public async Task HandleRunAsync_TurnFailsBeforeSpendingAnything_LeavesTheRollupAlone()
    {
        const string threadId = "conv-failed-nothing";
        const string userId = "user-failed-nothing";
        var observability = ObservabilityWithSession(Guid.NewGuid());
        var (mediator, store) = SetupTurn(
            threadId, userId,
            FailedAfterSpending(AgentTurnErrorKind.Configuration) with { InputTokens = 0, OutputTokens = 0, CostUsd = 0m });
        var handler = BuildHandler(mediator, store, observability);

        using var ms = new MemoryStream();
        await handler.HandleRunAsync(MakeInput(threadId, "Hi"), new AgUiEventWriter(ms), MakeUser(userId));

        observability.Verify(
            o => o.UpdateSessionMetricsAsync(
                It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<decimal>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task HandleRunAsync_TurnCancelledAfterSpending_StillChargesTheBudgetBeforeAbortingQuietly()
    {
        const string threadId = "conv-cancel-spend";
        const string userId = "user-cancel-spend";
        var cancelled = new AgentTurnResult
        {
            Success = false,
            Response = string.Empty,
            UpdatedHistory = [],
            ErrorKind = AgentTurnErrorKind.Cancelled,
            InputTokens = 900,
            OutputTokens = 100,
        };
        var budget = new Mock<IConversationBudgetTracker>();
        budget.Setup(b => b.GetStatusAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ConversationBudgetStatus.Disabled);

        var (mediator, store) = SetupTurn(threadId, userId, cancelled);
        var handler = BuildHandler(mediator, store, budget: budget);

        using var cts = new CancellationTokenSource();
        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cts.Cancel();
                return Task.FromResult(cancelled);
            });

        using var ms = new MemoryStream();
        await handler.HandleRunAsync(MakeInput(threadId, "Hi"), new AgUiEventWriter(ms), MakeUser(userId), cts.Token);

        budget.Verify(b => b.RecordUsageAsync(threadId, 1000, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task HandleRunAsync_HappyPath_EmitsFullEventSequence()
    {
        const string threadId = "conv-happy";
        const string userId = "user-happy";
        const string agentResponse = "Hello! I am your AI assistant.";

        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();
        var record = MakeRecord(threadId, userId);

        store.Setup(s => s.GetAsync(threadId, userId, It.IsAny<CancellationToken>()))
             .ReturnsAsync(record);
        store.Setup(s => s.GetHistoryForDispatch(threadId, userId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync([]);
        store.Setup(s => s.AppendMessageAsync(threadId, userId, It.IsAny<ConversationMessage>(), It.IsAny<CancellationToken>()))
             .Returns(Task.CompletedTask);

        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
                .Returns(() => Admitted(MakeSuccessResult(agentResponse)));

        var budget = new Mock<IConversationBudgetTracker>();
        budget
            .Setup(b => b.GetStatusAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ConversationBudgetStatus.Disabled);

        var handler = BuildHandler(mediator, store, budget: budget);
        var input = MakeInput(threadId, "Hi there");
        var user = MakeUser(userId);

        using var ms = new MemoryStream();
        var writer = new AgUiEventWriter(ms);

        await handler.HandleRunAsync(input, writer, user);

        var frames = ParseSseFrames(ms);
        var types = frames.Select(EventType).ToList();

        // Required ordering
        types[0].Should().Be(AgUiEventType.RunStarted);
        types.Should().Contain(AgUiEventType.TextMessageStart);
        types.Should().Contain(AgUiEventType.TextMessageContent);
        types.Should().Contain(AgUiEventType.TextMessageEnd);
        types.Last().Should().Be(AgUiEventType.RunFinished);

        // TEXT_MESSAGE_START must precede TEXT_MESSAGE_END
        var startIdx = types.IndexOf(AgUiEventType.TextMessageStart);
        var endIdx = types.LastIndexOf(AgUiEventType.TextMessageEnd);
        startIdx.Should().BeLessThan(endIdx);

        // Reconstructed delta content must equal the full response
        var messageId = frames.First(f => EventType(f) == AgUiEventType.TextMessageStart)
                              .RootElement.GetProperty("messageId").GetString();
        var reconstructed = string.Concat(
            frames.Where(f => EventType(f) == AgUiEventType.TextMessageContent)
                  .Select(f => f.RootElement.GetProperty("delta").GetString()));
        reconstructed.Should().Be(agentResponse);

        // All content events share the same messageId as the start event
        frames.Where(f => EventType(f) == AgUiEventType.TextMessageContent)
              .All(f => f.RootElement.GetProperty("messageId").GetString() == messageId)
              .Should().BeTrue();

        // A successful turn folds its usage into the conversation-lifetime budget.
        budget.Verify(
            b => b.RecordUsageAsync(threadId, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);

        // Conversation persistence: user msg + assistant msg both appended
        store.Verify(s => s.AppendMessageAsync(
            threadId, userId,
            It.Is<ConversationMessage>(m => m.Role == MessageRole.User),
            It.IsAny<CancellationToken>()), Times.Once);
        store.Verify(s => s.AppendMessageAsync(
            threadId, userId,
            It.Is<ConversationMessage>(m => m.Role == MessageRole.Assistant),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Proves the actual wiring this handler exists to provide, not just each piece in isolation:
    /// <see cref="AgUiRunHandler"/> must attach a sink to <c>AgentTurnStreamSink.Current</c> *before*
    /// dispatching, so that whatever runs inside the MediatR call — here, a mediator stand-in
    /// driving the ambient sink directly, standing in for what
    /// <c>ExecuteAgentTurnCommandHandler.RunStreamingTurnAsync</c> does for a real turn — reaches the
    /// live SSE stream as real per-delta content and real tool-call events, not the finished
    /// response chunked up after the fact. This is the specific capability the AG-UI protocol choice
    /// was made for; a regression here silently turns AG-UI back into a thin text-only transport
    /// indistinguishable from the SignalR hub it replaced.
    /// </summary>
    [Fact]
    public async Task HandleRunAsync_MediatorDrivesAmbientSink_RealDeltasAndToolCallsReachTheStream()
    {
        const string threadId = "conv-streaming";
        const string userId = "user-streaming";

        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();
        var record = MakeRecord(threadId, userId);

        store.Setup(s => s.GetAsync(threadId, userId, It.IsAny<CancellationToken>()))
             .ReturnsAsync(record);
        store.Setup(s => s.GetHistoryForDispatch(threadId, userId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync([]);
        store.Setup(s => s.AppendMessageAsync(threadId, userId, It.IsAny<ConversationMessage>(), It.IsAny<CancellationToken>()))
             .Returns(Task.CompletedTask);

        mediator
            .Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
            .Returns(async (ExecuteAgentTurnCommand _, CancellationToken ct) =>
            {
                // Stands in for RunStreamingTurnAsync: drives whatever sink the handler attached
                // ambiently before calling Send, exactly as the real streaming loop would.
                var sink = Application.AI.Common.Services.AgentTurnStreamSink.Current;
                sink.Should().NotBeNull(
                    "AgUiRunHandler must attach a sink before dispatch, or a real turn silently falls back to the blocking, tool-invisible path");

                await sink!.EmitAsync("Let me check. ", ct);
                await sink.EmitToolCallAsync(
                    "call-1", "search_memory", new StreamedToolCallArguments("{\"q\":\"eyes\"}", false), ct);
                await sink.EmitToolCallResultAsync(
                    "call-1", new StreamedToolCallResult("green", false), ct);
                await sink.EmitAsync("Green.", ct);

                return MakeSuccessResult("Let me check. Green.");
            });

        var budget = new Mock<IConversationBudgetTracker>();
        budget.Setup(b => b.GetStatusAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ConversationBudgetStatus.Disabled);

        var handler = BuildHandler(mediator, store, budget: budget);
        var input = MakeInput(threadId, "Do you remember my eyes?");
        var user = MakeUser(userId);

        using var ms = new MemoryStream();
        var writer = new AgUiEventWriter(ms);

        await handler.HandleRunAsync(input, writer, user);

        var frames = ParseSseFrames(ms);
        var types = frames.Select(EventType).ToList();

        types.Should().Equal(
            AgUiEventType.RunStarted,
            AgUiEventType.TextMessageStart,
            AgUiEventType.TextMessageContent,
            AgUiEventType.ToolCallStart,
            AgUiEventType.ToolCallArgs,
            AgUiEventType.ToolCallEnd,
            AgUiEventType.ToolCallResult,
            AgUiEventType.TextMessageContent,
            AgUiEventType.TextMessageEnd,
            AgUiEventType.RunFinished);

        // The two content deltas arrived separately, not as one post-hoc chunk of the final response —
        // this is the difference between real streaming and the artificial chunking it replaced.
        var deltas = frames.Where(f => EventType(f) == AgUiEventType.TextMessageContent)
            .Select(f => f.RootElement.GetProperty("delta").GetString())
            .ToList();
        deltas.Should().Equal("Let me check. ", "Green.");

        var toolResult = frames.Single(f => EventType(f) == AgUiEventType.ToolCallResult);
        toolResult.RootElement.GetProperty("toolCallId").GetString().Should().Be("call-1");
        toolResult.RootElement.GetProperty("result").GetString().Should().Be("green");

        // The ambient sink must be detached again once dispatch finishes, or a later turn on the same
        // async flow would silently inherit this one's writer.
        Application.AI.Common.Services.AgentTurnStreamSink.Current.Should().BeNull();
    }

    [Fact]
    public async Task HandleRunAsync_ClientSuppliesUserMessageId_PersistsUserMessageUnderThatId()
    {
        const string threadId = "conv-clientid";
        const string userId = "user-clientid";
        var clientUserId = Guid.NewGuid();

        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();
        var appended = new List<ConversationMessage>();

        store.Setup(s => s.GetAsync(threadId, userId, It.IsAny<CancellationToken>()))
             .ReturnsAsync(MakeRecord(threadId, userId));
        store.Setup(s => s.GetHistoryForDispatch(threadId, userId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync([]);
        store.Setup(s => s.AppendMessageAsync(threadId, userId, It.IsAny<ConversationMessage>(), It.IsAny<CancellationToken>()))
             .Callback<string, string, ConversationMessage, CancellationToken>((_, _, m, _) => appended.Add(m))
             .Returns(Task.CompletedTask);
        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
                .Returns(() => Admitted(MakeSuccessResult("reply")));

        var handler = BuildHandler(mediator, store);

        using var ms = new MemoryStream();
        await handler.HandleRunAsync(
            MakeInput(threadId, "Hi", clientUserId.ToString()), new AgUiEventWriter(ms), MakeUser(userId));

        var userMsg = appended.Single(m => m.Role == MessageRole.User);
        userMsg.Id.Should().Be(clientUserId, "the server must persist the user message under the client-supplied id so retry/edit can reference it");
    }

    [Fact]
    public async Task HandleRunAsync_ClientSuppliesNonGuidId_GeneratesServerSideId()
    {
        const string threadId = "conv-badid";
        const string userId = "user-badid";

        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();
        var appended = new List<ConversationMessage>();

        store.Setup(s => s.GetAsync(threadId, userId, It.IsAny<CancellationToken>()))
             .ReturnsAsync(MakeRecord(threadId, userId));
        store.Setup(s => s.GetHistoryForDispatch(threadId, userId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync([]);
        store.Setup(s => s.AppendMessageAsync(threadId, userId, It.IsAny<ConversationMessage>(), It.IsAny<CancellationToken>()))
             .Callback<string, string, ConversationMessage, CancellationToken>((_, _, m, _) => appended.Add(m))
             .Returns(Task.CompletedTask);
        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
                .Returns(() => Admitted(MakeSuccessResult("reply")));

        var handler = BuildHandler(mediator, store);

        using var ms = new MemoryStream();
        await handler.HandleRunAsync(
            MakeInput(threadId, "Hi", "not-a-guid"), new AgUiEventWriter(ms), MakeUser(userId));

        var userMsg = appended.Single(m => m.Role == MessageRole.User);
        userMsg.Id.Should().NotBe(Guid.Empty, "a non-GUID client id must fall back to a server-generated id");
    }

    [Fact]
    public async Task HandleRunAsync_AssistantMessage_StreamedIdMatchesPersistedId()
    {
        const string threadId = "conv-asstid";
        const string userId = "user-asstid";

        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();
        var appended = new List<ConversationMessage>();

        store.Setup(s => s.GetAsync(threadId, userId, It.IsAny<CancellationToken>()))
             .ReturnsAsync(MakeRecord(threadId, userId));
        store.Setup(s => s.GetHistoryForDispatch(threadId, userId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync([]);
        store.Setup(s => s.AppendMessageAsync(threadId, userId, It.IsAny<ConversationMessage>(), It.IsAny<CancellationToken>()))
             .Callback<string, string, ConversationMessage, CancellationToken>((_, _, m, _) => appended.Add(m))
             .Returns(Task.CompletedTask);
        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
                .Returns(() => Admitted(MakeSuccessResult("assistant reply")));

        var handler = BuildHandler(mediator, store);

        using var ms = new MemoryStream();
        await handler.HandleRunAsync(MakeInput(threadId, "Hi"), new AgUiEventWriter(ms), MakeUser(userId));

        var frames = ParseSseFrames(ms);
        var streamedId = frames.First(f => EventType(f) == AgUiEventType.TextMessageStart)
                               .RootElement.GetProperty("messageId").GetString();
        var persistedAssistant = appended.Single(m => m.Role == MessageRole.Assistant);

        persistedAssistant.Id.ToString().Should().Be(
            streamedId, "the streamed assistant message id must equal the persisted id so retry-from-assistant resolves");
    }

    [Fact]
    public async Task HandleRunAsync_AgentFails_EmitsRunErrorNoTextEvents()
    {
        const string threadId = "conv-fail";
        const string userId = "user-fail";

        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();
        var record = MakeRecord(threadId, userId);

        store.Setup(s => s.GetAsync(threadId, userId, It.IsAny<CancellationToken>()))
             .ReturnsAsync(record);
        store.Setup(s => s.GetHistoryForDispatch(threadId, userId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync([]);
        store.Setup(s => s.AppendMessageAsync(threadId, userId, It.IsAny<ConversationMessage>(), It.IsAny<CancellationToken>()))
             .Returns(Task.CompletedTask);

        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(MakeFailureResult("Internal agent error."));

        var handler = BuildHandler(mediator, store);
        var input = MakeInput(threadId, "Do something");
        var user = MakeUser(userId);

        using var ms = new MemoryStream();
        var writer = new AgUiEventWriter(ms);

        await handler.HandleRunAsync(input, writer, user);

        var frames = ParseSseFrames(ms);
        var types = frames.Select(EventType).ToList();

        types[0].Should().Be(AgUiEventType.RunStarted);
        types.Should().Contain(AgUiEventType.RunError);
        types.Should().NotContain(AgUiEventType.TextMessageStart);
        types.Should().NotContain(AgUiEventType.TextMessageContent);
        types.Should().NotContain(AgUiEventType.TextMessageEnd);
        types.Should().NotContain(AgUiEventType.RunFinished);
    }

    [Fact]
    public async Task HandleRunAsync_NoUserMessage_EmitsRunError()
    {
        const string threadId = "conv-nomsg";
        const string userId = "user-nomsg";

        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();
        var record = MakeRecord(threadId, userId);
        store.Setup(s => s.GetAsync(threadId, userId, It.IsAny<CancellationToken>()))
             .ReturnsAsync(record);

        var handler = BuildHandler(mediator, store);
        var input = new RunAgentInput
        {
            ThreadId = threadId,
            RunId = Guid.NewGuid().ToString(),
            Messages = [new AgUiMessage { Id = "1", Role = "assistant", Content = "hi" }]
        };
        var user = MakeUser(userId);

        using var ms = new MemoryStream();
        var writer = new AgUiEventWriter(ms);

        await handler.HandleRunAsync(input, writer, user);

        var frames = ParseSseFrames(ms);
        frames.Should().Contain(f => EventType(f) == AgUiEventType.RunError);
        frames.Should().NotContain(f => EventType(f) == AgUiEventType.RunFinished);
        mediator.Verify(m => m.Send(It.IsAny<IRequest<AgentTurnResult>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HandleRunAsync_FirstTurn_CreatesSessionAndPersistsMetrics()
    {
        const string threadId = "conv-telemetry-1";
        const string userId = "user-tel-1";
        const string agentResponse = "Here are your tools.";

        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();
        var observability = new Mock<IObservabilityStore>();
        var sessionId = Guid.NewGuid();

        var record = MakeRecord(threadId, userId);
        store.Setup(s => s.GetAsync(threadId, userId, It.IsAny<CancellationToken>()))
             .ReturnsAsync(record);
        store.Setup(s => s.GetHistoryForDispatch(threadId, userId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync([]);
        store.Setup(s => s.AppendMessageAsync(threadId, userId, It.IsAny<ConversationMessage>(), It.IsAny<CancellationToken>()))
             .Returns(Task.CompletedTask);
        store.Setup(s => s.UpdateTelemetryAsync(threadId, userId, It.IsAny<Guid>(), It.IsAny<TelemetryAccumulator>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(record);

        observability.Setup(o => o.StartSessionAsync(threadId, "test-agent", null, It.IsAny<CancellationToken>()))
                     .ReturnsAsync(sessionId);

        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(MakeSuccessResultWithUsage(agentResponse, inputTokens: 100, outputTokens: 50, costUsd: 0.01m));

        var handler = BuildHandler(mediator, store, observability);
        var input = MakeInput(threadId, "What tools do you have?");
        var user = MakeUser(userId);

        using var ms = new MemoryStream();
        var writer = new AgUiEventWriter(ms);

        await handler.HandleRunAsync(input, writer, user);

        // Session was started in the observability store
        observability.Verify(o => o.StartSessionAsync(threadId, "test-agent", null, It.IsAny<CancellationToken>()), Times.Once);

        // Session metrics were updated with non-zero values
        observability.Verify(o => o.UpdateSessionMetricsAsync(
            sessionId,
            1, 0, 0,
            100, 50,
            It.IsAny<int>(), It.IsAny<int>(),
            0.01m,
            It.IsAny<decimal>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);

        // Telemetry was persisted to conversation store (twice: once for Zero on session start, once after turn)
        store.Verify(s => s.UpdateTelemetryAsync(
            threadId, userId, sessionId,
            It.IsAny<TelemetryAccumulator>(),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task HandleRunAsync_SecondTurn_ReusesSessionAndAccumulatesMetrics()
    {
        const string threadId = "conv-telemetry-2";
        const string userId = "user-tel-2";
        var sessionId = Guid.NewGuid();

        var mediator = new Mock<IMediator>();
        var store = new Mock<IConversationStore>();
        var observability = new Mock<IObservabilityStore>();
        observability.Setup(o => o.ResumeSessionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var existingTelemetry = new TelemetryAccumulator(1, 0, 100, 50, 40, 10, 0.01m);
        var record = new ConversationRecord(
            threadId, "test-agent", userId,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            [new ConversationMessage(Guid.NewGuid(), MessageRole.User, "first msg", DateTimeOffset.UtcNow),
             new ConversationMessage(Guid.NewGuid(), MessageRole.Assistant, "first reply", DateTimeOffset.UtcNow)],
            "first msg", null, sessionId, existingTelemetry);

        store.Setup(s => s.GetAsync(threadId, userId, It.IsAny<CancellationToken>()))
             .ReturnsAsync(record);
        store.Setup(s => s.GetHistoryForDispatch(threadId, userId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(record.Messages);
        store.Setup(s => s.AppendMessageAsync(threadId, userId, It.IsAny<ConversationMessage>(), It.IsAny<CancellationToken>()))
             .Returns(Task.CompletedTask);
        store.Setup(s => s.UpdateTelemetryAsync(threadId, userId, sessionId, It.IsAny<TelemetryAccumulator>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(record);

        mediator.Setup(m => m.Send(It.IsAny<ExecuteAgentTurnCommand>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(MakeSuccessResultWithUsage("second reply", inputTokens: 200, outputTokens: 100,
                    cacheRead: 60, cacheWrite: 20, costUsd: 0.02m, tools: ["file_system"]));

        var handler = BuildHandler(mediator, store, observability);
        var input = MakeInput(threadId, "Use a tool please");
        var user = MakeUser(userId);

        using var ms = new MemoryStream();
        var writer = new AgUiEventWriter(ms);

        await handler.HandleRunAsync(input, writer, user);

        // Should NOT start a new session
        observability.Verify(o => o.StartSessionAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);

        // Session metrics should be accumulated (turn1 + turn2)
        observability.Verify(o => o.UpdateSessionMetricsAsync(
            sessionId,
            2, 1, 0,
            300, 150, 100, 30,
            0.03m,
            It.IsAny<decimal>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);

        // Telemetry persisted once (only after turn, no session start)
        store.Verify(s => s.UpdateTelemetryAsync(
            threadId, userId, sessionId,
            It.Is<TelemetryAccumulator>(t => t.TurnCount == 2 && t.ToolCallCount == 1),
            It.IsAny<CancellationToken>()), Times.Once);
    }
}
