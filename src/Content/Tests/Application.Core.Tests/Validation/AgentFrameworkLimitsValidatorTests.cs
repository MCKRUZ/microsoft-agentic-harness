using Application.Core.Validation;
using Domain.Common.Config.AI;
using FluentAssertions;
using Xunit;

namespace Application.Core.Tests.Validation;

/// <summary>
/// Tests for <see cref="AgentFrameworkLimitsValidator"/>. A zero tool-round limit would stop every agent from
/// using a tool, a zero Claude output limit would make every Claude call fail, and a zero turn token budget would send
/// every call without its tools, so all three are refused at startup.
/// </summary>
public class AgentFrameworkLimitsValidatorTests
{
    private readonly AgentFrameworkLimitsValidator _validator = new();

    [Fact]
    public void Validate_Defaults_NoErrors()
    {
        var result = _validator.Validate(new AIConfig());

        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Validate_ToolRoundLimitNotPositive_HasError(int value)
    {
        var config = new AIConfig { AgentFramework = new AgentFrameworkConfig { MaxToolRoundsPerRequest = value } };

        var result = _validator.Validate(config);

        result.Errors.Should().ContainSingle(e => e.ErrorMessage.Contains("MaxToolRoundsPerRequest"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Validate_ClaudeOutputLimitNotPositive_HasError(int value)
    {
        var config = new AIConfig { AgentFramework = new AgentFrameworkConfig { ClaudeMaxOutputTokens = value } };

        var result = _validator.Validate(config);

        result.Errors.Should().ContainSingle(e => e.ErrorMessage.Contains("ClaudeMaxOutputTokens"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Validate_TurnTokenBudgetNotPositive_HasError(int value)
    {
        // The budget is enforced while a turn runs, so 0 would send every call without its tools.
        var config = new AIConfig { AgentFramework = new AgentFrameworkConfig { DefaultTokenBudget = value } };

        var result = _validator.Validate(config);

        result.Errors.Should().ContainSingle(e => e.ErrorMessage.Contains("DefaultTokenBudget"));
    }

    [Fact]
    public void Validate_AllLimitsOne_NoErrors()
    {
        var config = new AIConfig
        {
            AgentFramework = new AgentFrameworkConfig
            {
                MaxToolRoundsPerRequest = 1, ClaudeMaxOutputTokens = 1, DefaultTokenBudget = 1
            }
        };

        var result = _validator.Validate(config);

        result.IsValid.Should().BeTrue();
    }
}
