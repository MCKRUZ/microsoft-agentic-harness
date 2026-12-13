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
    public void AddTo_Instruction_AddsTheLimitAsTheLastParagraph()
    {
        var result = ToolRoundLimitInstruction.AddTo("Be helpful.", maxToolRounds: 12);

        result.Should().Be("Be helpful.\n\n" + ToolRoundLimitInstruction.For(12));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AddTo_NoInstruction_IsJustTheSentence(string? instruction)
    {
        var result = ToolRoundLimitInstruction.AddTo(instruction, maxToolRounds: 3);

        result.Should().Be(ToolRoundLimitInstruction.For(3));
    }

    [Fact]
    public void For_Limit_SaysWhatHappensOnTheLastRound()
    {
        ToolRoundLimitInstruction.For(5).Should()
            .Contain("up to 5 rounds of tool calls").And.Contain("last round your tools are removed");
    }
}
