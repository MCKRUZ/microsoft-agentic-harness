using System.Net;
using System.Net.Sockets;
using System.Text;
using Domain.Common.Config.AI;
using FluentAssertions;
using Infrastructure.AI.Tests.Factories.Support;
using Microsoft.Extensions.AI;
using Xunit;

namespace Infrastructure.AI.Tests.Factories;

/// <summary>
/// Pins that a plain http call to this machine never goes through a proxy, which could read its key and prompt,
/// and that an https call still can, because a proxy only relays the encrypted connection.
/// </summary>
/// <remarks>
/// The default proxy belongs to the whole process, and settings such as <c>HTTP_PROXY</c> fill it in. Unless
/// <c>NO_PROXY</c> lists them, calls to this machine use it as well.
/// </remarks>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class AnthropicClientProxyTests : IDisposable
{
    private readonly IWebProxy _originalProxy = HttpClient.DefaultProxy;
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));
    private readonly TcpListener _proxy = new(IPAddress.Loopback, 0);

    public AnthropicClientProxyTests()
    {
        _proxy.Start();
        HttpClient.DefaultProxy = new ProxyForEverything((IPEndPoint)_proxy.LocalEndpoint);
    }

    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic, false)]
    [InlineData(AIAgentFrameworkClientType.Anthropic, true)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, false)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, true)]
    public async Task Call_PlainHttpOnThisMachine_BypassesTheProxy(
        AIAgentFrameworkClientType clientType, bool streaming)
    {
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));
        using var factory = AnthropicLoopback.CreateFactory(clientType, server);
        var chat = await factory.GetChatClientAsync(clientType, AnthropicLoopback.Model, _timeout.Token);
        var proxyConnection = _proxy.AcceptTcpClientAsync(_timeout.Token).AsTask();

        var call = SendAsync(chat, streaming);
        await Task.WhenAny(call, proxyConnection);

        proxyConnection.IsCompleted.Should().BeFalse("the proxy could read the key and prompt");
        (await call).Text.Should().Be("hello back");
        server.Requests.Should().ContainSingle();
    }

    /// <summary>The proxy closes the connection after the first request, so nothing reaches the address.</summary>
    [Fact]
    public async Task Call_Https_AsksTheProxyForAnEncryptedConnection()
    {
        using var factory = AnthropicLoopback.CreateFactory(
            AIAgentFrameworkClientType.Anthropic, "http://127.0.0.1:1", c => c.Endpoint = "https://resource.invalid");
        var chat = await factory.GetChatClientWithoutProviderRetryAsync(
            AIAgentFrameworkClientType.Anthropic, AnthropicLoopback.Model, _timeout.Token);

        var call = Record.ExceptionAsync(() => SendAsync(chat, streaming: false));
        using var connection = await _proxy.AcceptTcpClientAsync(_timeout.Token);
        var buffer = new byte[8192];
        var length = await connection.GetStream().ReadAsync(buffer, _timeout.Token);
        connection.Close();
        await call;

        Encoding.ASCII.GetString(buffer, 0, length).Should()
            .StartWith("CONNECT resource.invalid:443 ").And.NotContain(AnthropicLoopback.ApiKey);
    }

    public void Dispose()
    {
        HttpClient.DefaultProxy = _originalProxy;
        _proxy.Dispose();
        _timeout.Dispose();
    }

    private async Task<ChatResponse> SendAsync(IChatClient chat, bool streaming)
    {
        ChatMessage[] messages = [new(ChatRole.User, "hi")];

        return streaming
            ? await chat.GetStreamingResponseAsync(messages, null, _timeout.Token)
                .ToChatResponseAsync(_timeout.Token)
            : await chat.GetResponseAsync(messages, null, _timeout.Token);
    }

    private sealed class ProxyForEverything(IPEndPoint address) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }

        public Uri GetProxy(Uri destination) => new($"http://{address}");

        public bool IsBypassed(Uri host) => false;
    }
}
