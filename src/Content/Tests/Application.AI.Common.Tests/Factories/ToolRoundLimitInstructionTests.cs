using Application.AI.Common.Factories;
using Domain.AI.Caching;
using FluentAssertions;
using Xunit;

namespace Application.AI.Common.Tests.Factories;

/// <summary>
/// An agent is told its tool-round limit in its instructions, so it can plan its work to fit instead of being
/// cut off with no warning.
/// </summary>
public sealed class ToolRoundLimitInstructionTests
{
    private const string Marker = PromptCacheConventions.CacheBoundaryMarker;

    [Fact]
    public void AddTo_AgentWithTools_AddsTheLimitAsTheLastParagraph()
    {
        var result = ToolRoundLimitInstruction.AddTo("Be helpful.", hasTools: true, maxToolRounds: 12);

        result.Should().Be("Be helpful.\n\n" + ToolRoundLimitInstruction.For(12));
    }

    [Fact]
    public void AddTo_AgentWithoutTools_LeavesTheInstructionUnchanged()
    {
        var result = ToolRoundLimitInstruction.AddTo("Be helpful.", hasTools: false, maxToolRounds: 12);

        result.Should().Be("Be helpful.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AddTo_NoInstruction_IsJustTheSentence(string? instruction)
    {
        var result = ToolRoundLimitInstruction.AddTo(instruction, hasTools: true, maxToolRounds: 3);

        result.Should().Be(ToolRoundLimitInstruction.For(3));
    }

    [Fact]
    public void AddTo_InstructionEndsWithTheCacheMarker_PutsTheSentenceBeforeTheMarker()
    {
        // Everything before the marker is cached; the sentence is fixed text, so it belongs in that part.
        var result = ToolRoundLimitInstruction.AddTo("Be helpful." + Marker, hasTools: true, maxToolRounds: 4);

        result.Should().Be("Be helpful.\n\n" + ToolRoundLimitInstruction.For(4) + Marker);
    }

    [Fact]
    public void AddTo_InstructionAlreadyStatesTheLimit_DoesNotAddItTwice()
    {
        // An evaluation candidate's prompt snapshot may have been captured from instructions that already had it.
        var once = ToolRoundLimitInstruction.AddTo("Be helpful.", hasTools: true, maxToolRounds: 9);

        ToolRoundLimitInstruction.AddTo(once, hasTools: true, maxToolRounds: 9).Should().Be(once);
    }

    [Fact]
    public void AddTo_InstructionStatesADifferentLimit_DoesNotStateASecondOne()
    {
        // The context factory states the limit before AgentFactory reads it again; a configuration reload between
        // the two must not leave the agent with two different numbers.
        var stated = ToolRoundLimitInstruction.AddTo("Be helpful.", hasTools: true, maxToolRounds: 40);

        ToolRoundLimitInstruction.AddTo(stated, hasTools: true, maxToolRounds: 12).Should().Be(stated);
    }

    [Fact]
    public void For_Limit_SaysWhatHappensOnTheLastRound()
    {
        ToolRoundLimitInstruction.For(5).Should()
            .Contain("up to 5 rounds of tool calls").And.Contain("last round your tools are removed");
    }
}
