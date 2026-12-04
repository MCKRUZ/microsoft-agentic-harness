using System.Reflection;
using System.Text.Json;
using Application.AI.Common.Categorization;
using Application.AI.Common.Evaluation.Models;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Notifications;
using Application.AI.Common.Services;
using Application.AI.Common.Services.Context;
using Application.Core.CQRS.Agents.ExecuteAgentTurn;
using Application.Core.Orchestration.Magentic;
using Application.Core.Tests.Helpers;
using Domain.AI.Agents;
using Domain.AI.Governance;
using Domain.AI.Skills;
using FluentAssertions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Application.Core.Tests.CQRS;

/// <summary>
/// The turn handler gives a waiting scorer an unredacted copy of its tool calls. These tests pin that the copy is
/// what the agent saw, and that nothing else the turn produces changes or carries it.
/// </summary>
public sealed class ExecuteAgentTurnCommandHandler_EvidenceTests
{
    private const string Secret = "PLANTED-SECRET";
    private const string Treated = "[treated]";

    /// <summary>What follows one good call. A provider tool is one that the model provider runs itself.</summary>
    private static readonly Dictionary<string, AIContent[]> s_unclear = new()
    {
        ["reused ID"] = [Call("write"), Result()],
        ["blank ID"] = [new FunctionCallContent("", "write")],
        ["second result"] = [Result()],
        ["result with no call"] = [new FunctionResultContent("other", "x")],
        ["provider tool"] = [new McpServerToolCallContent("other", "write", "server")],
        ["provider tool's result"] = [new McpServerToolResultContent("other")],
        ["provider result for a call's ID"] = [new FunctionCallContent("b", "write"), new McpServerToolResultContent("b")],
        ["approval request"] = [new ToolApprovalRequestContent("r", Call("write"))],
        ["approval response"] = [new ToolApprovalResponseContent("r", true, Call("write"))],
        ["unknown kind"] = [new AIContent()]
    };

    private readonly Mock<IAgentConversationCache> _agentCache = new();
    private readonly Mock<IAgentMetadataRegistry> _agents = new();
    private readonly Mock<IObservabilityStore> _store = new();
    private readonly Mock<IToolCallReplayTreatment> _treatment = new();

    public ExecuteAgentTurnCommandHandler_EvidenceTests()
    {
        _treatment.SetupGet(t => t.Enabled).Returns(true);
        _treatment.SetupGet(t => t.MaxCallsPerTurn).Returns(32);
        _treatment.SetupGet(t => t.NoResultPlaceholder).Returns("[none]");
        _treatment.Setup(t => t.Treat(It.IsAny<string>(), It.IsAny<string?>())).Returns(Treated);
        UseAgent(BlockingAgent());
    }

    [Fact]
    public async Task Handle_BlockingTurnBeingScored_GivesExactlyWhatTheAgentSaw()
    {
        var (_, evidence) = await ScoreAsync();

        var call = evidence!.GetCalls().Single();
        (call.ToolName, call.Result).Should().Be(("search", Secret));
        call.Arguments.Should().Contain(Secret);
        evidence.HasEveryCall.Should().BeTrue();
    }

    [Fact]
    public async Task Handle_StreamingTurnBeingScored_GivesExactlyWhatTheAgentSaw()
    {
        var evidence = await ScoreTurnAsync(streaming: true, [Call(), Result()]);

        evidence!.GetCalls().Single().Result.Should().Be(Secret);
        evidence.HasEveryCall.Should().BeTrue();
    }

    public static TheoryData<bool, string> UnclearTurns
    {
        get
        {
            var data = new TheoryData<bool, string>();
            foreach (var turn in s_unclear.Keys)
            {
                data.Add(false, turn);
                data.Add(true, turn);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(UnclearTurns))]
    public async Task Handle_CallsThatCannotBeToldApart_GivesAnIncompleteCopy(bool streaming, string turn)
    {
        var evidence = await ScoreTurnAsync(streaming, [Call(), Result(), .. s_unclear[turn]]);

        evidence!.HasEveryCall.Should().BeFalse();
    }

    [Fact]
    public async Task Handle_TurnBeingScored_ReturnsTheSameTreatedRecordsAsAnOrdinaryTurn()
    {
        var ordinary = await CreateHandler().Handle(Command(), CancellationToken.None);

        var (scored, _) = await ScoreAsync();

        scored.ToolCalls.Should().Equal(ordinary.ToolCalls);
        scored.ToolCalls.Single().Should().Match<AI.Common.Models.Conversations.ToolCallRecord>(
            record => record.Input == Treated && record.Output == Treated);
    }

    [Fact]
    public async Task Handle_TurnBeingScored_PutsNothingRawInItsResultOrTheStore()
    {
        var (result, evidence) = await ScoreAsync();

        evidence!.GetCalls().Single().Result.Should().Be(Secret, "the test must really have captured something");
        JsonSerializer.Serialize(new { result.Response, result.ToolCalls, result.ToolsInvoked, result.Error })
            .Should().NotContain(Secret);
        result.ToString().Should().NotContain(Secret);
        _store.Invocations.SelectMany(i => i.Arguments).OfType<string>()
            .Should().NotContain(text => text.Contains(Secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Handle_ReplaySwitchedOff_StillGivesTheScorerItsCopyButReturnsNoRecords()
    {
        // The setting controls what is kept for later turns. The copy is never kept.
        _treatment.SetupGet(t => t.Enabled).Returns(false);

        var (result, evidence) = await ScoreAsync();

        result.ToolCalls.Should().BeEmpty();
        evidence!.GetCalls().Should().ContainSingle();
    }

    [Fact]
    public async Task Handle_MoreCallsThanReplayKeeps_GivesTheScorerAllOfThem()
    {
        _treatment.SetupGet(t => t.MaxCallsPerTurn).Returns(0);

        var (_, evidence) = await ScoreAsync();

        evidence!.HasEveryCall.Should().BeTrue();
        evidence.GetCalls().Should().ContainSingle();
    }

    [Fact]
    public async Task Handle_TurnUsesNoTools_GivesCompleteEmptyEvidence()
    {
        UseAgent(new TestableAIAgent("no tools"));

        var (_, evidence) = await ScoreAsync();

        (evidence!.HasEveryCall, evidence.GetCalls().Count).Should().Be((true, 0));
    }

    [Fact]
    public async Task Handle_NestedTurn_CannotFillTheOuterTurnsCopy()
    {
        var handler = CreateHandler();
        var nested = new TestableAIAgent("nested, no tools");
        var outer = new TestableAIAgent(async (_, ct) =>
        {
            UseAgent(nested);
            await handler.Handle(Command(), ct);
            return Response();
        });
        UseAgent(outer);

        var (_, evidence) = await ToolCallEvidenceCapture.RunAsync(() => handler.Handle(Command(), CancellationToken.None));

        evidence!.GetCalls().Should().ContainSingle("the outer turn made one call and the nested turn made none");
        evidence.HasEveryCall.Should().BeFalse("the nested turn's calls would not be in the copy");
    }

    [Fact]
    public async Task Handle_FailedTurn_GivesNoEvidence()
    {
        UseAgent(TestableAIAgent.Throwing(new InvalidOperationException("boom")));

        var (result, evidence) = await ScoreAsync();

        result.Success.Should().BeFalse();
        evidence.Should().BeNull();
    }

    [Fact]
    public async Task Handle_MultiAgentTurn_GivesNoEvidenceEvenIfATeamMemberRunsATurn()
    {
        // A multi-agent turn does not report its members' calls. A member's calls must not pass as the whole turn's.
        _agents.Setup(r => r.TryGet("team")).Returns(new AgentDefinition
        {
            Id = "team",
            Name = "team",
            OrchestrationMode = AgentOrchestrationMode.Magentic
        });
        var handler = CreateHandler();

        var (_, evidence) = await ToolCallEvidenceCapture.RunAsync(async () =>
        {
            await handler.Handle(Command("team"), CancellationToken.None);
            return await handler.Handle(Command(), CancellationToken.None);
        });

        evidence.Should().BeNull();
    }

    [Fact]
    public void Evidence_IsNotAMemberOfAnyTypeInThisLayer()
    {
        // Covers the turn's command and result, which go to live streams, stored conversations and background steps.
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public
            | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        typeof(AgentTurnResult).Assembly.GetTypes().SelectMany(type => type.GetFields(all))
            .Where(field => field.FieldType.ToString().Contains(nameof(EvidencedToolCall), StringComparison.Ordinal)
                || field.FieldType == typeof(ToolCallEvidence)
                || field.FieldType.GetGenericArguments().Contains(typeof(ToolCallEvidence)))
            .Select(field => $"{field.DeclaringType}.{field.Name}")
            .Should().BeEmpty();
    }

    private Task<(AgentTurnResult Result, ToolCallEvidence? Evidence)> ScoreAsync() =>
        ToolCallEvidenceCapture.RunAsync(() => CreateHandler().Handle(Command(), CancellationToken.None));

    /// <summary>Scores a turn whose agent produces exactly these contents, by either path through the handler.</summary>
    private async Task<ToolCallEvidence?> ScoreTurnAsync(bool streaming, AIContent[] contents)
    {
        if (!streaming)
        {
            UseAgent(new TestableAIAgent(_ => new AgentResponse([new ChatMessage(ChatRole.Assistant, contents)])));
            return (await ScoreAsync()).Evidence;
        }

        UseAgent(TestableAIAgent.StreamingContent([.. contents.Select(content => new[] { content })]));
        AgentTurnStreamSink.Current = new AgentTurnStreamSink(
            onDelta: (_, _) => Task.CompletedTask,
            onToolCall: (_, _, _, _) => Task.CompletedTask,
            onToolCallResult: (_, _, _) => Task.CompletedTask);
        try
        {
            return (await ScoreAsync()).Evidence;
        }
        finally
        {
            AgentTurnStreamSink.Current = null;
        }
    }

    private void UseAgent(AIAgent agent) =>
        _agentCache.Setup(c => c.GetOrCreateAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<SkillAgentOptions>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(agent);

    private static TestableAIAgent BlockingAgent() => new(_ => Response());

    private static AgentResponse Response() => new(
    [
        new ChatMessage(ChatRole.Assistant, [Call()]),
        new ChatMessage(ChatRole.Tool, [Result()]),
        new ChatMessage(ChatRole.Assistant, "done")
    ]);

    private static FunctionCallContent Call(string name = "search") =>
        new("call-1", name, new Dictionary<string, object?> { ["q"] = Secret });

    private static FunctionResultContent Result() => new("call-1", Secret);

    private static ExecuteAgentTurnCommand Command(string agentName = "TestAgent") => new()
    {
        AgentName = agentName,
        UserMessage = "Hello",
        ConversationHistory = [],
        TurnNumber = 1
    };

    private ExecuteAgentTurnCommandHandler CreateHandler() => new(
        _agentCache.Object,
        Mock.Of<IToolCallAdmissionPipeline>(p => p.GetTrace() == GovernanceTrace.Empty),
        _agents.Object,
        Mock.Of<ISkillMetadataRegistry>(),
        new ConversationRegistrationTracker(),
        _store.Object,
        Mock.Of<ILlmUsageCapture>(c =>
            c.TakeSnapshot() == new LlmUsageSnapshot(0, 0, 0, 0, null, 0m, 0m, Array.Empty<string>())),
        new DefaultContextSnapshotComputer(),
        new NullContextSnapshotNotifier(),
        TimeProvider.System,
        NullLogger<ExecuteAgentTurnCommandHandler>.Instance,
        _treatment.Object,
        Mock.Of<IMagenticAgentTurnRunner>());
}
