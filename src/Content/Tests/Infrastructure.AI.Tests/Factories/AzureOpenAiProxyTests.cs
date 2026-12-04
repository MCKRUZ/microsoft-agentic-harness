using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Infrastructure.AI.Helpers;
using Infrastructure.AI.Tests.Egress.Support;
using Infrastructure.AI.Tests.Factories.Support;
using Microsoft.Extensions.AI;
using Xunit;

namespace Infrastructure.AI.Tests.Factories;

/// <summary>
/// Pins that a plain http Azure OpenAI call stays on this machine: it never goes through a proxy, which could read
/// its key and prompt, or on to wherever the server redirects. An https call can still use a proxy, because a
/// proxy only relays the encrypted connection.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class AzureOpenAiProxyTests : IDisposable
{
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));
    private readonly DefaultProxyListener _proxy = new();
    private readonly FreshAzureOpenAICode _code = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Call_PlainHttpOnThisMachine_BypassesTheProxy(bool streaming)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var chat = _code.CreateChatClient(new Uri($"http://{server.LocalEndpoint}"));
        var proxyConnection = _proxy.AcceptAsync(_timeout.Token);
        var serverConnection = server.AcceptTcpClientAsync(_timeout.Token).AsTask();

        var call = Record.ExceptionAsync(() => SendAsync(chat, streaming));
        var connected = await Task.WhenAny(proxyConnection, serverConnection);
        var request = await ReadRequestAndCloseAsync(await connected);
        await call;

        proxyConnection.IsCompleted.Should().BeFalse("the proxy could read the key and prompt");
        request.Should().StartWith("POST /openai/v1/chat/completions ");
    }

    /// <summary>The proxy closes the connection after the first request, so nothing reaches the address.</summary>
    [Fact]
    public async Task Call_Https_AsksTheProxyForAnEncryptedConnection()
    {
        var chat = _code.CreateChatClient(new Uri("https://resource.invalid"));
        var proxyConnection = _proxy.AcceptAsync(_timeout.Token);

        var call = Record.ExceptionAsync(() => SendAsync(chat, streaming: false));
        var request = await ReadRequestAndCloseAsync(await proxyConnection);
        await call;

        request.Should().StartWith("CONNECT resource.invalid:443 ").And.NotContain(FreshAzureOpenAICode.ApiKey);
    }

    [Theory]
    [InlineData(307, false)]
    [InlineData(307, true)]
    [InlineData(308, false)]
    public async Task Call_PlainHttpServerRedirects_NothingReachesTheOtherAddress(int status, bool streaming)
    {
        // The default proxy would take the place of both servers.
        _proxy.Dispose();
        var requests = new List<string>();
        using var other = new LocalHttpListener(context => RecordAsync("other", context));
        using var server = new LocalHttpListener(context =>
        {
            context.Response.StatusCode = status;
            context.Response.RedirectLocation = other.BaseUrl;
            return RecordAsync("configured", context);
        });

        var failure = await Record.ExceptionAsync(
            () => SendAsync(_code.CreateChatClient(new Uri(server.BaseUrl)), streaming));

        failure.Should().NotBeNull();
        requests.Should().Equal("configured");

        async Task RecordAsync(string name, HttpListenerContext context)
        {
            lock (requests)
                requests.Add(name);
            await context.Request.InputStream.CopyToAsync(Stream.Null);
        }
    }

    /// <summary>.NET's default of 100 seconds would end a call before the SDK's network timeout does.</summary>
    [Fact]
    public void CreateLocalHttpClient_Always_HasNoTimeLimitOfItsOwn()
    {
        using var client = AgentFrameworkHelper.CreateLocalHttpClient();

        client.Timeout.Should().Be(Timeout.InfiniteTimeSpan);
    }

    public void Dispose()
    {
        _proxy.Dispose();
        _timeout.Dispose();
        _code.Unload();
    }

    private async Task<string> ReadRequestAndCloseAsync(TcpClient connection)
    {
        using (connection)
        {
            var buffer = new byte[8192];
            var length = await connection.GetStream().ReadAsync(buffer, _timeout.Token);

            return Encoding.ASCII.GetString(buffer, 0, length);
        }
    }

    private async Task<ChatResponse> SendAsync(IChatClient chat, bool streaming)
    {
        ChatMessage[] messages = [new(ChatRole.User, "made-up prompt")];

        return streaming
            ? await chat.GetStreamingResponseAsync(messages, null, _timeout.Token)
                .ToChatResponseAsync(_timeout.Token)
            : await chat.GetResponseAsync(messages, null, _timeout.Token);
    }
}
