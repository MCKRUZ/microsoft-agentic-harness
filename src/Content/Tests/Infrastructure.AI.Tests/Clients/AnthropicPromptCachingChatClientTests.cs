using Anthropic.Models.Messages;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using FluentAssertions;
using Infrastructure.AI.Clients;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests.Clients;

/// <summary>
/// Tests <see cref="AnthropicPromptCachingChatClient"/> without the outer client the factory adds. That client
/// copies the options first, which would hide a change this one made to the caller's own.
/// </summary>
public sealed class AnthropicPromptCachingChatClientTests
{
    [Fact]
    public async Task GetResponseAsync_CachingEnabled_MarksCopies_NotTheCallersOptionsToolsOrMessages()
    {
        // Agents reuse these objects on every turn, so a mark left on one would outlive the setting.
        ChatOptions? sentOptions = null;
        IEnumerable<ChatMessage>? sentMessages = null;
        var inner = new Mock<IChatClient>();
        inner.Setup(c => c.GetResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken>((messages, options, _) =>
                (sentMessages, sentOptions) = (messages, options))
            .ReturnsAsync(new ChatResponse());
        var appConfig = new AppConfig
        {
            AI = new AIConfig { AgentFramework = new AgentFrameworkConfig { EnablePromptCaching = true } }
        };
        var client = new AnthropicPromptCachingChatClient(
            inner.Object, Mock.Of<IOptionsMonitor<AppConfig>>(o => o.CurrentValue == appConfig));
        var tool = AIFunctionFactory.Create(() => "sunny", "get_weather");
        IList<AITool> tools = [tool];
        var options = new ChatOptions { Tools = tools };
        var text = new TextContent("Be brief.");
        var system = new ChatMessage(ChatRole.System, [text]);

        await client.GetResponseAsync([system], options);

        // The marks were sent, so the checks below are not passing because nothing happened.
        sentOptions!.Tools!.Single().AdditionalProperties.Should().ContainKey(nameof(Tool.CacheControl));
        sentMessages!.Single().Contents.Single().AdditionalProperties.Should().NotBeNullOrEmpty();

        options.Tools.Should().BeSameAs(tools);
        tools.Should().ContainSingle().Which.Should().BeSameAs(tool);
        tool.AdditionalProperties.Should().BeEmpty();
        system.Contents.Should().ContainSingle().Which.Should().BeSameAs(text);
        text.AdditionalProperties.Should().BeNullOrEmpty();
    }
}
