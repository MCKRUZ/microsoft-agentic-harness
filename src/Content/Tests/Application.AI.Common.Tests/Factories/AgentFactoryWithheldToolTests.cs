using Application.AI.Common.Factories;
using Application.AI.Common.Middleware;
using Application.AI.Common.Models;
using Application.AI.Common.Tests.Fakes;
using Domain.AI.Agents;
using Domain.Common.Config.AI;
using FluentAssertions;
using Microsoft.Extensions.AI;

namespace Application.AI.Common.Tests.Factories;

/// <summary>
/// A tool withheld for an unmet skill prerequisite stays in the tool loop's own list, so the model can still name it.
/// Through the pipeline <see cref="AgentFactory"/> builds, such a call is answered "not available" instead of being
/// run, and the turn carries on to an answer.
/// </summary>
public sealed class AgentFactoryWithheldToolTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAgentAsync_ModelCallsAToolWithheldForAnUnmetPrerequisite_TheToolIsNotRun(bool streaming)
    {
        // Arrange
        var runs = new List<string>();
        var model = new FakeChatClient()
            .EnqueueResponseWithToolCall("deploy_exec", "call-1")
            .WithDefaultResponse("final answer");
        var agent = await AgentFactoryTurnLimitTests.CreateFactory(model, maxToolRounds: 40)
            .CreateAgentAsync(ValidateThenDeployAgent(runs));

        // Act
        await AgentFactoryTurnLimitTests.RunAsync(agent, "deploy it", streaming);

        // Assert
        runs.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAgentAsync_ModelCallsAToolWithheldForAnUnmetPrerequisite_ModelIsToldItIsNotAvailable(
        bool streaming)
    {
        // Arrange
        var model = new FakeChatClient()
            .EnqueueResponseWithToolCall("deploy_exec", "call-1")
            .WithDefaultResponse("final answer");
        var agent = await AgentFactoryTurnLimitTests.CreateFactory(model, maxToolRounds: 40)
            .CreateAgentAsync(ValidateThenDeployAgent([]));

        // Act
        await AgentFactoryTurnLimitTests.RunAsync(agent, "deploy it", streaming);

        // Assert: the turn went on to another model call, which carries the refusal as the call's result.
        model.RequestHistory.Should().HaveCount(2);
        model.RequestHistory[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .Should().ContainSingle(r => r.CallId == "call-1")
            .Which.Result.Should().Be(OfferedToolsGuardMiddleware.NotAvailable("deploy_exec"));
    }

    /// <summary>
    /// An agent whose "deploy" skill waits on "validate", which is not complete, so deploy_exec is withheld from the
    /// model while check is offered.
    /// </summary>
    private static AgentExecutionContext ValidateThenDeployAgent(List<string> runs) => new()
    {
        Name = "withheld-tool-agent",
        Instruction = "You are a test agent.",
        AIAgentFrameworkType = AIAgentFrameworkClientType.AzureOpenAI,
        Tools = new List<AITool>
        {
            AIFunctionFactory.Create(() => { lock (runs) runs.Add("check"); return "ok"; }, "check"),
            AIFunctionFactory.Create(() => { lock (runs) runs.Add("deploy_exec"); return "ok"; }, "deploy_exec")
        },
        AdditionalProperties = new Dictionary<string, object>
        {
            [AgentFactory.ConversationIdPropertyKey] = "conv-withheld",
            [SkillPrerequisiteMap.AdditionalPropertiesKey] = new SkillPrerequisiteMap
            {
                Skills = new Dictionary<string, SkillPrerequisiteEntry>(StringComparer.OrdinalIgnoreCase)
                {
                    ["validate"] = new() { SkillId = "validate", Prerequisites = [], CompletionTool = "check", ToolNames = ["check"] },
                    ["deploy"] = new() { SkillId = "deploy", Prerequisites = ["validate"], CompletionTool = null, ToolNames = ["deploy_exec"] }
                }
            }
        }
    };
}
