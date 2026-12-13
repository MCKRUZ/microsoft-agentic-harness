using Application.AI.Common.Factories;
using FluentAssertions;
using Xunit;

namespace Application.AI.Common.Tests.Factories;

/// <summary>
/// An agent is told both limits on one message in its instructions, the tool rounds and the tokens, so it can plan its
/// work to fit instead of being cut off with no warning.
/// </summary>
public sealed class TurnLimitInstructionTests
{
    [Fact]
    public void AddTo_Instruction_AddsTheLimitsAsTheLastParagraph()
    {
        var result = TurnLimitInstruction.AddTo("Be helpful.", maxToolRounds: 12, maxTurnTokens: 50_000);

        result.Should().Be("Be helpful.\n\n" + TurnLimitInstruction.For(12, 50_000));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AddTo_NoInstruction_IsJustTheSentence(string? instruction)
    {
        var result = TurnLimitInstruction.AddTo(instruction, maxToolRounds: 3, maxTurnTokens: 1_000);

        result.Should().Be(TurnLimitInstruction.For(3, 1_000));
    }

    [Fact]
    public void For_Limits_StatesBothAndWhatHappensAtThem()
    {
        TurnLimitInstruction.For(5, 200_000).Should()
            .Contain("up to 5 rounds of tool calls")
            .And.Contain("up to 200,000 tokens")
            .And.Contain("your tools are removed and you must give your final answer");
    }

    [Fact]
    public void For_Tokens_SaysThatRereadingTheConversationCounts()
    {
        // The model re-reads the whole conversation on every call; an agent that thinks only its replies count
        // would plan for far more rounds than the token limit allows.
        TurnLimitInstruction.For(5, 200_000).Should().Contain("re-reading this conversation");
    }
}
