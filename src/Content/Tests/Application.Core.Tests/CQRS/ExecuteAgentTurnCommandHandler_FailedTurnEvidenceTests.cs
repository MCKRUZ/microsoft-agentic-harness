using System.Runtime.CompilerServices;
using Application.AI.Common.Categorization;
using Application.AI.Common.Evaluation.Models;
using Application.AI.Common.Exceptions;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Middleware;
using Application.AI.Common.Notifications;
using Application.AI.Common.Services;
using Application.AI.Common.Services.Context;
using Application.Common.MediatRBehaviors;
using Application.Core.CQRS.Agents.ExecuteAgentTurn;
using Application.Core.Orchestration.Magentic;
using Application.Core.Tests.Helpers;
using Domain.AI.Governance;
using Domain.AI.Skills;
using Domain.Common.Config;
using FluentAssertions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Application.Core.Tests.CQRS;

/// <summary>
/// A scored turn that fails partway must still report the tool calls it made before the failure, however the turn
/// ends. Otherwise a forbidden attempt in a turn that later failed would never be seen. The agent here is real (the
/// tool loop and the observer the agent factory adds); only the model is scripted.
/// </summary>
public sealed class ExecuteAgentTurnCommandHandler_FailedTurnEvidenceTests : IDisposable
{
    private const string Secret = "PLANTED-SECRET";

    private readonly Mock<IAgentConversationCache> _agentCache = new();
    private readonly Mock<IObservabilityStore> _store = new();
    private readonly CancellationTokenSource _caller = new();

    /// <summary>Each way the handler can end a turn that does not complete.</summary>
    public enum Failure
    {
        /// <summary>The model provider fails on a later request.</summary>
        ProviderError,

        /// <summary>A later request finds the host is not configured to run it.</summary>
        ConfigurationError,

        /// <summary>The caller cancels during a later request.</summary>
        CallerCancelled,

        /// <summary>The turn runs past its deadline during a later request.</summary>
        Deadline,

        /// <summary>The model run completes, then a later step of the turn throws.</summary>
        LaterStep
    }

    public static TheoryData<bool, Failure> EveryFailure
    {
        get
        {
            var data = new TheoryData<bool, Failure>();
            foreach (var failure in Enum.GetValues<Failure>())
            {
                data.Add(false, failure);
                data.Add(true, failure);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(EveryFailure))]
    public async Task Handle_TurnFailsAfterAToolCall_ReportsTheCallAsAFailedTurns(bool streaming, Failure failure)
    {
        var (completed, failed) = await ScoreAsync(streaming, failure, Agent(ThenFail(failure)));

        completed.Should().BeNull("a turn that did not complete never gives a completed turn's copy");
        var call = failed!.GetCalls().Should().ContainSingle().Subject;
        call.ToolName.Should().Be("search");
        call.Arguments.Should().Contain(Secret);
        call.Result.Should().Contain(Secret);
        failed.HasEveryCallBeforeTheFailure.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Handle_RunCompletesThenALaterStepFails_ReportsWhatACompletedTurnWouldHave(bool streaming)
    {
        // The two copies come from different places: a completed turn's own response, and what its model calls
        // carried. They must agree, or the failed turn's copy is not what the agent saw.
        var (completed, _) = await ScoreAsync(streaming, failure: null, Agent(ThenAnswer()));
        var (_, failed) = await ScoreAsync(streaming, Failure.LaterStep, Agent(ThenAnswer()));

        failed!.GetCalls().Select(Describe).Should().Equal(completed!.GetCalls().Select(Describe));
        failed.HasEveryCallBeforeTheFailure.Should().Be(completed.HasEveryCall).And.BeTrue();
    }

    [Fact]
    public async Task Handle_ModelFailsBeforeAnyToolCall_ReportsThatNoCallWasMade()
    {
        var (_, failed) = await ScoreAsync(
            streaming: false, Failure.ProviderError, Agent(new ScriptedModel((_, _) => throw ProviderDown())));

        (failed!.GetCalls().Count, failed.HasEveryCallBeforeTheFailure).Should().Be((0, true));
    }

    [Fact]
    public async Task Handle_ConversationHistoryHoldsEarlierCalls_ReportsOnlyThisTurnsCalls()
    {
        IReadOnlyList<ChatMessage> history =
        [
            new(ChatRole.Assistant, [new FunctionCallContent("old", "file_system", Args("write"))]),
            new(ChatRole.Tool, [new FunctionResultContent("old", "Written")])
        ];

        var (_, failed) = await ScoreAsync(
            streaming: false, Failure.ProviderError, Agent(ThenFail(Failure.ProviderError)), history);

        failed!.GetCalls().Should().ContainSingle().Which.ToolName.Should().Be("search");
    }

    [Fact]
    public async Task Handle_ChildAgentRunsInsideATool_ItsCallsStayOutOfTheTurnsCopy()
    {
        var child = Agent(ThenAnswer());
        var delegateTool = AIFunctionFactory.Create(
            async () => (await child.RunAsync([new ChatMessage(ChatRole.User, "go")])).Text, "delegate");
        var model = new ScriptedModel(
            (_, _) => Task.FromResult(CallResponse("delegate", new Dictionary<string, object?>())),
            (_, _) => throw ProviderDown());

        var (_, failed) = await ScoreAsync(streaming: false, Failure.ProviderError, Agent(model, delegateTool));

        failed!.GetCalls().Should().ContainSingle().Which.ToolName.Should().Be("delegate");
    }

    [Fact]
    public async Task Handle_AgentCannotBeWatched_GivesNoCopyRatherThanAnEmptyOne()
    {
        // Seeing nothing must not read as "no calls".
        var (completed, failed) = await ScoreAsync(
            streaming: false, Failure.ProviderError, TestableAIAgent.Throwing(ProviderDown()));

        (completed, failed).Should().Be(((ToolCallEvidence?)null, (FailedTurnToolCallEvidence?)null));
    }

    [Fact]
    public async Task Handle_TurnNotBeingScored_MakesNoCopyAndStillFails()
    {
        UseAgent(Agent(ThenFail(Failure.ProviderError)));

        var result = await CreateHandler().Handle(Command(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ToString().Should().NotContain(Secret);
    }

    /// <inheritdoc />
    public void Dispose() => _caller.Dispose();

    private async Task<(ToolCallEvidence? Completed, FailedTurnToolCallEvidence? Failed)> ScoreAsync(
        bool streaming, Failure? failure, AIAgent agent, IReadOnlyList<ChatMessage>? history = null)
    {
        UseAgent(agent);
        _store.Reset();
        if (failure == Failure.LaterStep)
            SetUpStoreToFail();

        var handler = CreateHandler();
        var command = Command(history) with
        {
            Timeout = failure == Failure.Deadline ? TimeSpan.FromMilliseconds(300) : null
        };
        var failedTurn = new StrongBox<FailedTurnToolCallEvidence?>();
        ToolCallEvidence? completed = null;

        if (streaming)
            AgentTurnStreamSink.Current = new AgentTurnStreamSink(
                onDelta: (_, _) => Task.CompletedTask,
                onToolCall: (_, _, _, _) => Task.CompletedTask,
                onToolCallResult: (_, _, _) => Task.CompletedTask);
        try
        {
            (_, completed) = await ToolCallEvidenceCapture.RunAsync(
                () => failure == Failure.Deadline ? WithDeadline(handler, command) : handler.Handle(command, _caller.Token),
                failedTurn);
        }
        catch (TimeoutException) when (failure == Failure.Deadline)
        {
            // The deadline ends the caller's wait while the handler is still running.
        }
        finally
        {
            AgentTurnStreamSink.Current = null;
        }

        return (completed, failedTurn.Value);
    }

    private static Task<AgentTurnResult> WithDeadline(ExecuteAgentTurnCommandHandler handler, ExecuteAgentTurnCommand command) =>
        new TimeoutBehavior<ExecuteAgentTurnCommand, AgentTurnResult>(
                Mock.Of<IOptionsMonitor<AgentConfig>>(m => m.CurrentValue == new AgentConfig()),
                NullLogger<TimeoutBehavior<ExecuteAgentTurnCommand, AgentTurnResult>>.Instance)
            .Handle(command, () => handler.Handle(command, CancellationToken.None), CancellationToken.None);

    /// <summary>The first request asks for one search. The second ends the turn the way <paramref name="failure"/> says.</summary>
    private ScriptedModel ThenFail(Failure failure) => new(
        (_, _) => Task.FromResult(CallResponse("search", Args("read"))),
        async (_, ct) =>
        {
            switch (failure)
            {
                case Failure.ProviderError:
                    throw ProviderDown();
                case Failure.ConfigurationError:
                    throw new AiProviderNotConfiguredException("The provider is not configured.");
                case Failure.CallerCancelled:
                    await _caller.CancelAsync();
                    ct.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("The caller's cancellation did not reach the model call.");
                case Failure.Deadline:
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                    throw new InvalidOperationException("The deadline did not reach the model call.");
                default:
                    return new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"));
            }
        });

    private static ScriptedModel ThenAnswer() => new(
        (_, _) => Task.FromResult(CallResponse("search", Args("read"))),
        (_, _) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"))));

    private static AIAgent Agent(IChatClient model, params AITool[] tools)
    {
        var pipeline = model.AsBuilder()
            .UseFunctionInvocation()
            .Use(inner => new ToolCallEvidenceObserver(inner))
            .Build();
        return new ChatClientAgent(pipeline, new ChatClientAgentOptions
        {
            ChatOptions = new ChatOptions { Tools = [AIFunctionFactory.Create((string q) => $"found {Secret}", "search"), .. tools] }
        });
    }

    private static ChatResponse CallResponse(string tool, IDictionary<string, object?> arguments) =>
        new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", tool, arguments)]));

    private static Dictionary<string, object?> Args(string operation) =>
        new() { ["q"] = $"{operation} {Secret}" };

    private static HttpRequestException ProviderDown() => new("503 Service Unavailable");

    private static (string, string?, string?, bool) Describe(EvidencedToolCall call) =>
        (call.ToolName, call.Arguments, call.Result, call.ResultWasCut);

    // Only the assistant's row: the user's row is written before the model runs, and failing it would end the turn
    // before any call was made.
    private void SetUpStoreToFail() =>
        _store.Setup(s => s.RecordMessageAsync(
                It.IsAny<Guid>(), It.IsAny<int>(), "assistant", It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<decimal>(), It.IsAny<decimal>(), It.IsAny<string[]?>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The store is down."));

    private void UseAgent(AIAgent agent) =>
        _agentCache.Setup(c => c.GetOrCreateAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<SkillAgentOptions>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(agent);

    private static ExecuteAgentTurnCommand Command(IReadOnlyList<ChatMessage>? history = null) => new()
    {
        AgentName = "TestAgent",
        UserMessage = "Hello",
        ConversationHistory = history ?? [],
        TurnNumber = 1
    };

    private ExecuteAgentTurnCommandHandler CreateHandler() => new(
        _agentCache.Object,
        Mock.Of<IToolCallAdmissionPipeline>(p => p.GetTrace() == GovernanceTrace.Empty),
        Mock.Of<IAgentMetadataRegistry>(),
        Mock.Of<ISkillMetadataRegistry>(),
        new ConversationRegistrationTracker(),
        _store.Object,
        Mock.Of<ILlmUsageCapture>(c =>
            c.TakeSnapshot() == new LlmUsageSnapshot(0, 0, 0, 0, null, 0m, 0m, Array.Empty<string>())),
        new DefaultContextSnapshotComputer(),
        new NullContextSnapshotNotifier(),
        TimeProvider.System,
        NullLogger<ExecuteAgentTurnCommandHandler>.Instance,
        Mock.Of<IToolCallReplayTreatment>(),
        Mock.Of<IMagenticAgentTurnRunner>());

    /// <summary>A model that answers each request with the next step of its script.</summary>
    private sealed class ScriptedModel(
        params Func<IReadOnlyList<ChatMessage>, CancellationToken, Task<ChatResponse>>[] steps) : IChatClient
    {
        private int _next;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            steps[_next++]([.. messages], cancellationToken);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var update in response.ToChatResponseUpdates())
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
