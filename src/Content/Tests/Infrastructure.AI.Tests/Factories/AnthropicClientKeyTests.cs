using Application.AI.Common.Exceptions;
using Domain.AI.Resilience;
using Domain.Common.Config.AI;
using FluentAssertions;
using Infrastructure.AI.Clients;
using Infrastructure.AI.Tests.Factories.Support;
using Infrastructure.AI.Tests.Resilience;
using Microsoft.Extensions.AI;
using Xunit;

namespace Infrastructure.AI.Tests.Factories;

/// <summary>
/// Pins that space around a Claude API key is ignored, and that a key that still cannot be used fails only the
/// calls made with it, without appearing in the error.
/// </summary>
/// <remarks>
/// A key loaded from a file often ends in a line break. .NET's error for a Bearer value it cannot parse
/// contains the whole value, and callers log that error. The failure must wait for the call. A bad key, like a
/// blocked address, still builds a client, an <see cref="UnusableChatClient"/>, so a fallback chain keeps it until
/// the process restarts. Only a build that throws is tried again.
/// </remarks>
public sealed class AnthropicClientKeyTests : IDisposable
{
    private const string Secret = "s3cret";

    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));

    /// <summary>Keys that cannot be used, for both Claude client types, without and with streaming.</summary>
    public static TheoryData<AIAgentFrameworkClientType, string, bool> UnusableKeys
    {
        get
        {
            var data = new TheoryData<AIAgentFrameworkClientType, string, bool>();
            foreach (var clientType in new[]
                { AIAgentFrameworkClientType.Anthropic, AIAgentFrameworkClientType.AnthropicDirect })
            {
                foreach (var key in new[]
                    { Secret + "\nx", Secret + "\r\nx", Secret + "\tx", Secret + " x", Secret + ",x",
                      Secret + "\"x", Secret + (char)0xE9 })
                {
                    data.Add(clientType, key, false);
                    data.Add(clientType, key, true);
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(UnusableKeys))]
    public async Task Call_KeyCannotBeUsed_FailsWithoutSendingOrRevealingIt(
        AIAgentFrameworkClientType clientType, string key, bool streaming)
    {
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));
        using var factory = AnthropicLoopback.CreateFactory(clientType, server, c => c.ApiKey = key);
        var chat = await factory.GetChatClientAsync(clientType, AnthropicLoopback.Model, _timeout.Token);

        var failure = await Record.ExceptionAsync(() => SendAsync(chat, streaming));

        (failure?.ToString() ?? "").Should().NotContain(Secret);
        failure.Should().BeOfType<AiProviderNotConfiguredException>();
        ResilienceTestSupport.CreateClassifier().Classify(failure!, CancellationToken.None).Kind.Should().Be(
            ProviderFailureKind.FatalForProvider, "it must not be retried, count against the model or stop a chain");
        server.Requests.Count.Should().Be(0);
    }

    /// <summary>
    /// Uses the real factory and chain. A mock factory builds a client whatever the key is, so it would hide a
    /// key check that stops the chain from being built.
    /// </summary>
    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic, false, false)]
    [InlineData(AIAgentFrameworkClientType.Anthropic, false, true)]
    [InlineData(AIAgentFrameworkClientType.Anthropic, true, false)]
    [InlineData(AIAgentFrameworkClientType.Anthropic, true, true)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, false, false)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, false, true)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, true, false)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, true, true)]
    public async Task FallbackChain_ClaudeKeyCannotBeUsed_TheOtherModelStillAnswers(
        AIAgentFrameworkClientType claude, bool claudeFirst, bool streaming)
    {
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));
        using var factory = AnthropicLoopback.CreateFactory(claude, server, c => c.ApiKey = Secret + " x");
        AIAgentFrameworkClientType[] order = claudeFirst
            ? [claude, AIAgentFrameworkClientType.Echo]
            : [AIAgentFrameworkClientType.Echo, claude];

        using var chain = await AnthropicLoopback.CreateChainAsync(factory, order);
        var reply = await SendAsync(chain, streaming);

        reply.Text.Should().Be((await SendAsync(new EchoChatClient(), streaming)).Text).And.NotBeEmpty();
        server.Requests.Count.Should().Be(0);
    }

    /// <summary>A failed assertion about the recorded requests prints them, and a bug could send a real key.</summary>
    [Fact]
    public void StubRequest_InAFailedAssertion_DoesNotShowItsKeys()
    {
        StubRequest[] requests = [new("/path", Secret, $"Bearer {Secret}", null, [])];

        var failure = Record.Exception(() => requests.Should().BeEmpty());

        failure!.Message.Should().Contain("/path").And.NotContain(Secret);
    }

    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic, "\r\n")]
    [InlineData(AIAgentFrameworkClientType.Anthropic, " \t")]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, "\r\n")]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, " \t")]
    public async Task GetChatClientAsync_KeyHasSpaceAroundIt_SendsOnlyTheKey(
        AIAgentFrameworkClientType clientType, string space)
    {
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));
        using var factory = AnthropicLoopback.CreateFactory(
            clientType, server, c => c.ApiKey = space + AnthropicLoopback.ApiKey + space);
        var chat = await factory.GetChatClientAsync(clientType, AnthropicLoopback.Model, _timeout.Token);

        await SendAsync(chat, streaming: false);

        AnthropicLoopback.AssertOnlyConfiguredKeySent(
            server.Requests.Should().ContainSingle().Subject, clientType);
    }

    public void Dispose() => _timeout.Dispose();

    private async Task<ChatResponse> SendAsync(IChatClient chat, bool streaming)
    {
        ChatMessage[] messages = [new(ChatRole.User, "hi")];

        return streaming
            ? await chat.GetStreamingResponseAsync(messages, null, _timeout.Token)
                .ToChatResponseAsync(_timeout.Token)
            : await chat.GetResponseAsync(messages, null, _timeout.Token);
    }
}
