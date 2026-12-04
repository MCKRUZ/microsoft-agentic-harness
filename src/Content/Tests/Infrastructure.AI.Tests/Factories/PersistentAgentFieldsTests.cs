using System.Text.Json.Nodes;
using Domain.Common.Config.AI;
using FluentAssertions;
using Infrastructure.AI.Tests.Caching.Support;
using Xunit;

namespace Infrastructure.AI.Tests.Factories;

/// <summary>
/// Tests which field each value is saved in when an agent is saved in Azure. The SDK takes the description before
/// the instructions, and both are text, so the compiler cannot tell if they are swapped. Anything that runs the
/// saved agent as it is, such as the Foundry portal, would then follow the description.
/// </summary>
public sealed class PersistentAgentFieldsTests
{
    [Theory]
    [InlineData("Do this.", "About this.")]
    [InlineData("Do this.", null)]
    [InlineData(null, "About this.")]
    [InlineData(null, null)]
    public async Task CreatePersistentAgentAsync_SavesEachValueInItsOwnField(string? instructions, string? description)
    {
        using var connection = new CapturedConnection(AIAgentFrameworkClientType.PersistentAgents);

        await connection.Factory.CreatePersistentAgentAsync(
            CapturedConnection.Model, "agent-name", instructions, description);

        var saved = JsonNode.Parse(connection.Bodies.Should().ContainSingle().Subject)!;
        ((string?)saved["model"]).Should().Be(CapturedConnection.Model);
        ((string?)saved["name"]).Should().Be("agent-name");
        ((string?)saved["instructions"]).Should().Be(instructions);
        ((string?)saved["description"]).Should().Be(description);
    }

    [Fact]
    public async Task AgentTurn_SavesTheAgentsInstructionsAsInstructions()
    {
        using var connection = new CapturedConnection(AIAgentFrameworkClientType.PersistentAgents);

        var error = await connection.RunAgentTurnAsync(streaming: false);

        connection.Bodies.Should().HaveCount(2, "the agent is saved before its turn runs, but got {0}", error);
        var saved = JsonNode.Parse(connection.Bodies[0])!;
        ((string?)saved["instructions"] ?? "").Should().Contain(CapturedConnection.Stable);
        ((string?)saved["description"] ?? "").Should().NotContain(CapturedConnection.Stable);
    }
}
