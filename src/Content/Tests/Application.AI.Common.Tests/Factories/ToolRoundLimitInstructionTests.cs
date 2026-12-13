using Application.AI.Common.Factories;
using FluentAssertions;
using Xunit;

namespace Application.AI.Common.Tests.Factories;

/// <summary>
/// An agent is told its tool-round limit in its instructions, so it can plan its work to fit instead of being
/// cut off with no warning.
/// </summary>
public sealed class ToolRoundLimitInstructionTests
{
    [Fact]
    public void AppendTo_AgentWithTools_AddsTheLimit()
    {
        var result = ToolRoundLimitInstruction.AppendTo("Be helpful.", hasTools: true, maxToolRounds: 12);

        result.Should().StartWith("Be helpful.").And.Contain("up to 12 rounds of tool calls");
    }

    [Fact]
    public void AppendTo_AgentWithoutTools_LeavesTheInstructionUnchanged()
    {
        var result = ToolRoundLimitInstruction.AppendTo("Be helpful.", hasTools: false, maxToolRounds: 12);

        result.Should().Be("Be helpful.");
    }

    [Fact]
    public void AppendTo_NoInstruction_StillStatesTheLimit()
    {
        var result = ToolRoundLimitInstruction.AppendTo(null, hasTools: true, maxToolRounds: 3);

        result.Should().Contain("up to 3 rounds of tool calls");
    }

    [Fact]
    public void For_SaysWhatHappensOnTheLastRound()
    {
        ToolRoundLimitInstruction.For(5).Should().Contain("last round your tools are removed");
    }
}
