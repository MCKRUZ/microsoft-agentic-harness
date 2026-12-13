using System.Text.Json.Nodes;
using Domain.Common.Config.AI;
using FluentAssertions;
using Infrastructure.AI.Tests.Caching.Support;
using Microsoft.Extensions.AI;
using Xunit;

namespace Infrastructure.AI.Tests.Factories;

/// <summary>
/// The output limit a Claude call sends when the request sets none comes from
/// <see cref="AgentFrameworkConfig.ClaudeMaxOutputTokens"/>. It used to be a fixed 4,096, which Claude's thinking,
/// on by default for current models, can use up before the visible reply is finished.
/// </summary>
public sealed class ClaudeOutputLimitTests
{
    public static TheoryData<AIAgentFrameworkClientType, bool> ClaudeCalls() => new()
    {
        { AIAgentFrameworkClientType.Anthropic, false },
        { AIAgentFrameworkClientType.Anthropic, true },
        { AIAgentFrameworkClientType.AnthropicDirect, false },
        { AIAgentFrameworkClientType.AnthropicDirect, true },
    };

    [Theory]
    [MemberData(nameof(ClaudeCalls))]
    public async Task ChatCall_RequestSetsNoLimit_SendsTheConfiguredLimit(
        AIAgentFrameworkClientType clientType, bool streaming)
    {
        using var connection = new CapturedConnection(clientType);
        connection.Framework.ClaudeMaxOutputTokens = 12_345;

        var body = await SendAsync(connection, clientType, options: null, streaming);

        MaxTokens(body).Should().Be(12_345);
    }

    [Theory]
    [MemberData(nameof(ClaudeCalls))]
    public async Task ChatCall_RequestSetsItsOwnLimit_SendsTheRequestsLimit(
        AIAgentFrameworkClientType clientType, bool streaming)
    {
        using var connection = new CapturedConnection(clientType);
        connection.Framework.ClaudeMaxOutputTokens = 12_345;

        var body = await SendAsync(connection, clientType, new ChatOptions { MaxOutputTokens = 321 }, streaming);

        MaxTokens(body).Should().Be(321);
    }

    [Fact]
    public void ClaudeMaxOutputTokens_Default_IsLargeEnoughForThinkingAndAReply()
    {
        new AgentFrameworkConfig().ClaudeMaxOutputTokens.Should().Be(16_000);
    }

    private static int? MaxTokens(string body) => (int?)JsonNode.Parse(body)!["max_tokens"];

    private static async Task<string> SendAsync(
        CapturedConnection connection, AIAgentFrameworkClientType clientType, ChatOptions? options, bool streaming)
    {
        var chat = await connection.Factory.GetChatClientWithoutProviderRetryAsync(clientType, CapturedConnection.Model);
        var messages = new[] { new ChatMessage(ChatRole.User, "hi") };

        var error = await Record.ExceptionAsync(async () =>
        {
            if (streaming)
                await foreach (var _ in chat.GetStreamingResponseAsync(messages, options)) { }
            else
                await chat.GetResponseAsync(messages, options);
        });

        return connection.Bodies.Should()
            .ContainSingle("the call must send one request, but got {0}", error).Subject;
    }
}
