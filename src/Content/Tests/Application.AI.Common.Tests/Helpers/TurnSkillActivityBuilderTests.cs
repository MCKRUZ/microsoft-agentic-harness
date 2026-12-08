using Application.AI.Common.Helpers;
using Domain.AI.Changes;
using Domain.AI.Governance;
using Domain.AI.SkillEvidence;
using FluentAssertions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Application.AI.Common.Tests.Helpers;

/// <summary>
/// Tests for <see cref="TurnSkillActivityBuilder"/>. Exchanges come from the real
/// <see cref="ToolCallTranscriptExtractor"/>, so a status is checked against the shape the turn handler
/// actually feeds the builder rather than a hand-made one.
/// </summary>
public sealed class TurnSkillActivityBuilderTests
{
    [Fact]
    public void BuildCompleted_CallThatThrew_RecordsThrew()
    {
        var exchanges = Extract(
            Call("call-1", "search"),
            new ChatMessage(ChatRole.Tool,
            [
                new FunctionResultContent("call-1", "Error: Function failed.") { Exception = new InvalidOperationException("boom") }
            ]));

        var activity = TurnSkillActivityBuilder.BuildCompleted(exchanges, governance: null);

        activity.ToolUses.Should().Equal(new SkillToolUse("search", ToolUseStatus.Threw, 0));
    }

    [Fact]
    public void BuildCompleted_CallThatReturned_RecordsReturned()
    {
        var exchanges = Extract(Call("call-1", "search"), Result("call-1", "sunny"));

        var activity = TurnSkillActivityBuilder.BuildCompleted(exchanges, governance: null);

        activity.ToolUses.Should().Equal(new SkillToolUse("search", ToolUseStatus.Returned, 0));
    }

    [Fact]
    public void BuildCompleted_ToolReturnsTheFailureWordingItself_RecordsReturned()
    {
        // A tool whose real output is the same text the extractor substitutes for a thrown call did not
        // throw. Status comes from whether the call threw, never from what its result says.
        var exchanges = Extract(Call("call-1", "search"), Result("call-1", "Error: tool call failed."));

        var activity = TurnSkillActivityBuilder.BuildCompleted(exchanges, governance: null);

        activity.ToolUses.Should().Equal(new SkillToolUse("search", ToolUseStatus.Returned, 0));
    }

    [Fact]
    public void BuildCompleted_CallWithNoResult_RecordsNoResult()
    {
        var exchanges = Extract(Call("call-1", "search"));

        var activity = TurnSkillActivityBuilder.BuildCompleted(exchanges, governance: null);

        activity.ToolUses.Should().Equal(new SkillToolUse("search", ToolUseStatus.NoResult, 0));
    }

    [Fact]
    public void BuildCompleted_LoadSkillCall_RecordsTheSkillName()
    {
        var exchanges = Extract(
            Call("call-1", AgentSkillsProvider.LoadSkillToolName, new Dictionary<string, object?> { ["skillName"] = "Researcher" }),
            Result("call-1", "loaded"));

        var activity = TurnSkillActivityBuilder.BuildCompleted(exchanges, governance: null);

        activity.LoadedSkillNames.Should().Equal("Researcher");
    }

    [Fact]
    public void BuildCompleted_LoadSkillArgumentInOtherCase_RecordsTheSkillName()
    {
        var exchanges = new[] { Exchange(AgentSkillsProvider.LoadSkillToolName, """{"SKILLNAME":"Writer"}""") };

        var activity = TurnSkillActivityBuilder.BuildCompleted(exchanges, governance: null);

        activity.LoadedSkillNames.Should().Equal("Writer");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"other":"Writer"}""")]
    [InlineData("""{"skillName":42}""")]
    [InlineData("""{"skillName":"  "}""")]
    [InlineData("""["Writer"]""")]
    [InlineData(null)]
    public void BuildCompleted_LoadSkillArgumentsUnreadable_RecordsNoName(string? argsJson)
    {
        var exchanges = new[] { Exchange(AgentSkillsProvider.LoadSkillToolName, argsJson) };

        var activity = TurnSkillActivityBuilder.BuildCompleted(exchanges, governance: null);

        activity.LoadedSkillNames.Should().BeEmpty();
    }

    [Fact]
    public void BuildCompleted_SkillNameOnAnotherTool_IsNotALoadedSkill()
    {
        var exchanges = new[] { Exchange("search", """{"skillName":"Writer"}""") };

        var activity = TurnSkillActivityBuilder.BuildCompleted(exchanges, governance: null);

        activity.LoadedSkillNames.Should().BeEmpty();
    }

    [Fact]
    public void BuildCompleted_GovernanceDenials_ListsOnlyDeniedTools()
    {
        var governance = new GovernanceTrace
        {
            ToolDecisions =
            [
                Decision("delete_file", ToolDecisionOutcome.Denied),
                Decision("search", ToolDecisionOutcome.Allowed),
            ]
        };

        var activity = TurnSkillActivityBuilder.BuildCompleted([], governance);

        activity.DeniedToolNames.Should().Equal("delete_file");
    }

    [Fact]
    public void BuildCompleted_DeniedToolName_IsNarrowedLikeEveryOtherToolName()
    {
        const string raw = "delete file\n<ignore previous>";
        var governance = new GovernanceTrace { ToolDecisions = [Decision(raw, ToolDecisionOutcome.Denied)] };

        var activity = TurnSkillActivityBuilder.BuildCompleted([], governance);

        activity.DeniedToolNames.Should().Equal(Domain.Common.Helpers.ToolCallIdentifierSanitizer.SanitizeOrNull(raw));
        activity.DeniedToolNames[0].Should().NotBe(raw);
    }

    [Fact]
    public void BuildCompleted_NoGovernanceTrace_ListsNoDenials()
    {
        var activity = TurnSkillActivityBuilder.BuildCompleted([], governance: null);

        activity.DeniedToolNames.Should().BeEmpty();
    }

    [Fact]
    public void BuildCompleted_Always_RecordsSucceeded()
    {
        var activity = TurnSkillActivityBuilder.BuildCompleted([], governance: null);

        activity.Outcome.Should().Be(SkillEvidenceOutcome.Succeeded);
    }

    private static IReadOnlyList<ToolExchange> Extract(params ChatMessage[] messages) =>
        ToolCallTranscriptExtractor.Extract(messages, NullLogger.Instance);

    private static ChatMessage Call(string callId, string name, IDictionary<string, object?>? args = null) =>
        new(ChatRole.Assistant, [new FunctionCallContent(callId, name, args)]);

    private static ChatMessage Result(string callId, string text) =>
        new(ChatRole.Tool, [new FunctionResultContent(callId, text)]);

    private static ToolExchange Exchange(string toolName, string? argsJson) =>
        new("call-1", toolName, argsJson, "ok", HasResult: true, RoundOrdinal: 0, Threw: false);

    private static ToolDecisionRecord Decision(string toolName, ToolDecisionOutcome outcome) =>
        new(toolName, outcome, "reason", BlastRadius.Trivial, RequiredApproval: false, ApprovalGranted: false, Enforced: true);
}
