using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Anthropic;
using Application.AI.Common.Exceptions;
using Domain.Common.Config.AI;
using FluentAssertions;
using Infrastructure.AI.Clients;
using Infrastructure.AI.Factories;
using Infrastructure.AI.Tests.Egress.Support;
using Infrastructure.AI.Tests.Factories.Support;
using Microsoft.Extensions.AI;
using Tests.Common;
using Xunit;

namespace Infrastructure.AI.Tests.Factories;

/// <summary>
/// Pins that a Claude key and prompt go only to the configured address: never over plain http to another
/// machine, and never on to wherever that address redirects.
/// </summary>
/// <remarks>
/// As with an unusable key, an unsafe address must fail the call and not the build, or it would stop every
/// other model in a fallback chain.
/// </remarks>
public sealed class AnthropicClientAddressTests : IDisposable
{
    private const string Secret = "s3cret";
    private const string Prompt = "made-up prompt";

    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));

    /// <summary>Addresses that must be refused. HOST stands for a server that would answer them.</summary>
    public static TheoryData<string, bool> UnsafeAddresses
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var address in new[]
                { $"http://user:{Secret}@HOST", $"http://{Secret}@HOST", $"http://HOST?key={Secret}",
                  $"http://HOST/#{Secret}", $"ftp://HOST/{Secret}", $"HOST/{Secret}", Secret })
            {
                data.Add(address, false);
                data.Add(address, true);
            }

            return data;
        }
    }

    /// <summary>Every redirect status, for both Claude client types, without and with streaming.</summary>
    public static TheoryData<AIAgentFrameworkClientType, int, bool> Redirects
    {
        get
        {
            var data = new TheoryData<AIAgentFrameworkClientType, int, bool>();
            foreach (var clientType in new[]
                { AIAgentFrameworkClientType.Anthropic, AIAgentFrameworkClientType.AnthropicDirect })
            {
                foreach (var status in new[] { 301, 302, 303, 307, 308 })
                {
                    data.Add(clientType, status, false);
                    data.Add(clientType, status, true);
                }
            }

            return data;
        }
    }

    /// <summary>
    /// The address is one .NET does not call loopback, although its traffic never leaves this machine, so
    /// the test can see what would be readable on the network without sending anything there.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Call_FoundryAddressIsPlainHttp_SendsNothing(bool streaming)
    {
        using var listener = new TcpListener(IPAddress.Parse("127.0.0.2"), 0);
        listener.Start();
        var address = $"http://[::ffff:127.0.0.2]:{((IPEndPoint)listener.LocalEndpoint).Port}";
        new Uri(address).IsLoopback.Should().BeFalse("otherwise this would be allowed");
        var connection = listener.AcceptTcpClientAsync(_timeout.Token).AsTask();
        using var factory = AnthropicLoopback.CreateFactory(AIAgentFrameworkClientType.Anthropic, address);
        var chat = await CreateChatAsync(factory, AIAgentFrameworkClientType.Anthropic);

        var call = Record.ExceptionAsync(() => SendAsync(chat, streaming));
        await Task.WhenAny(call, connection);

        connection.IsCompleted.Should().BeFalse("anyone on the network path could read the key and prompt");
        (await call).Should().BeOfType<AiProviderNotConfiguredException>();
    }

    [Theory]
    [MemberData(nameof(UnsafeAddresses))]
    public async Task Call_FoundryAddressIsUnsafe_FailsWithoutSendingOrRevealingIt(string address, bool streaming)
    {
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));
        var logger = new CapturingLogger<ChatClientFactory>();
        using var factory = AnthropicLoopback.CreateFactory(
            AIAgentFrameworkClientType.Anthropic,
            server,
            c => c.Endpoint = address.Replace("HOST", new Uri(server.BaseUrl).Authority),
            logger);

        var failure = await Record.ExceptionAsync(async () =>
            await SendAsync(await CreateChatAsync(factory, AIAgentFrameworkClientType.Anthropic), streaming));

        server.Requests.Count.Should().Be(0);
        (failure + string.Concat(logger.Entries.Select(e => e.Message))).Should().NotContain(Secret);
        failure.Should().BeOfType<AiProviderNotConfiguredException>()
            .Which.Message.Should().Contain("AppConfig:AI:AgentFramework:Endpoint");
    }

    /// <summary>The control for the refusals: these are allowed, and reach the path Foundry serves.</summary>
    [Theory]
    [InlineData("http://HOST", "/anthropic/v1/messages")]
    [InlineData("http://HOST/", "/anthropic/v1/messages")]
    [InlineData(" HTTP://HOST/gateway/claude// ", "/gateway/claude/anthropic/v1/messages")]
    public async Task Call_LoopbackAddress_ReachesTheClaudePath(string address, string path)
    {
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));
        using var factory = AnthropicLoopback.CreateFactory(
            AIAgentFrameworkClientType.Anthropic,
            server,
            c => c.Endpoint = address.Replace("HOST", new Uri(server.BaseUrl).Authority));

        await SendAsync(await CreateChatAsync(factory, AIAgentFrameworkClientType.Anthropic), streaming: false);

        server.Requests.Should().ContainSingle().Which.Path.Should().Be(path);
    }

    /// <summary>Only builds the client. A call would leave this machine.</summary>
    [Fact]
    public async Task GetChatClientAsync_FoundryAddressIsHttps_BuildsAWorkingClient()
    {
        using var factory = AnthropicLoopback.CreateFactory(
            AIAgentFrameworkClientType.Anthropic,
            "http://127.0.0.1:1",
            c => c.Endpoint = "https://resource.invalid:8443/gateway/");

        var chat = await CreateChatAsync(factory, AIAgentFrameworkClientType.Anthropic);

        chat.GetService<AnthropicHarnessChatClient>().Should().NotBeNull();
        chat.GetService<IAnthropicClient>()!.BaseUrl.Should().Be("https://resource.invalid:8443/gateway/anthropic");
    }

    /// <summary>
    /// .NET calls the old-style IPv6 addresses loopback, but they are sent out over the network. It accepts the
    /// https addresses below, but rewrites their host into one it cannot read again. Only builds the client, so
    /// nothing can leave this machine even if the check is lost.
    /// </summary>
    [Theory]
    [InlineData("http://resource.invalid")]
    [InlineData("http://[::127.0.0.1]:8080")]
    [InlineData("http://[::7f00:1]:8080")]
    [InlineData("https://resource.invalid\u037E")]
    [InlineData("https://resource.invalid\u1FEF")]
    [InlineData("https://\u200E/path")]
    public async Task GetChatClientAsync_FoundryAddressIsUnsafe_BuildsAClientThatCannotSend(string address)
    {
        AssertHttpsAddressCannotBeReadAgain(address);
        using var factory = AnthropicLoopback.CreateFactory(
            AIAgentFrameworkClientType.Anthropic, "http://127.0.0.1:1", c => c.Endpoint = address);

        var chat = await CreateChatAsync(factory, AIAgentFrameworkClientType.Anthropic);

        chat.GetService<UnusableChatClient>().Should().NotBeNull();
    }

    /// <summary>The control: every usual way to name this machine is still allowed.</summary>
    [Theory]
    [InlineData("http://localhost:8080")]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("http://127.1.2.3:8080")]
    [InlineData("http://[::1]:8080")]
    public async Task GetChatClientAsync_PlainHttpIsLocal_BuildsAWorkingClient(string address)
    {
        using var factory = AnthropicLoopback.CreateFactory(
            AIAgentFrameworkClientType.Anthropic, "http://127.0.0.1:1", c => c.Endpoint = address);

        var chat = await CreateChatAsync(factory, AIAgentFrameworkClientType.Anthropic);

        chat.GetService<AnthropicHarnessChatClient>().Should().NotBeNull();
    }

    [Theory]
    [MemberData(nameof(Redirects))]
    public async Task Call_ServerRedirects_NothingReachesTheOtherAddress(
        AIAgentFrameworkClientType clientType, int status, bool streaming)
    {
        var received = new List<string>();
        using var other = new LocalHttpListener(async context =>
        {
            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            var hasPrompt = (await reader.ReadToEndAsync()).Contains(Prompt);
            var hasKey = context.Request.Headers.AllKeys.Any(
                name => context.Request.Headers[name]!.Contains(AnthropicLoopback.ApiKey));
            lock (received)
                received.Add($"key: {hasKey}, prompt: {hasPrompt}");
        });
        using var configured = CreateRedirectingServer(status, other.BaseUrl, out var requests);
        using var factory = AnthropicLoopback.CreateFactory(clientType, configured.BaseUrl.TrimEnd('/'));
        var chat = await CreateChatAsync(factory, clientType);

        var failure = await Record.ExceptionAsync(() => SendAsync(chat, streaming));

        received.Should().BeEmpty();
        failure.Should().NotBeNull();
        failure!.ToString().Should().NotContain(AnthropicLoopback.ApiKey);
        requests().Should().Be(1, "the configured server is asked once, and a redirect is not retried");
    }

    /// <summary>Uses the real factory and chain, because a mock factory never checks the address.</summary>
    [Theory]
    [InlineData("http://HOST?x=1", false, false)]
    [InlineData("http://HOST?x=1", false, true)]
    [InlineData("http://HOST?x=1", true, false)]
    [InlineData("http://HOST?x=1", true, true)]
    [InlineData("https://resource.invalid\u037E", false, false)]
    [InlineData("https://resource.invalid\u037E", false, true)]
    [InlineData("https://resource.invalid\u037E", true, false)]
    [InlineData("https://resource.invalid\u037E", true, true)]
    public async Task FallbackChain_FoundryAddressIsUnsafe_TheOtherModelStillAnswers(
        string address, bool claudeFirst, bool streaming)
    {
        AssertHttpsAddressCannotBeReadAgain(address);
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));
        using var factory = AnthropicLoopback.CreateFactory(
            AIAgentFrameworkClientType.Anthropic, server,
            c => c.Endpoint = address.Replace("HOST", new Uri(server.BaseUrl).Authority));
        AIAgentFrameworkClientType[] order = claudeFirst
            ? [AIAgentFrameworkClientType.Anthropic, AIAgentFrameworkClientType.Echo]
            : [AIAgentFrameworkClientType.Echo, AIAgentFrameworkClientType.Anthropic];

        using var chain = await AnthropicLoopback.CreateChainAsync(factory, order);
        var reply = await SendAsync(chain, streaming);

        reply.Text.Should().Be((await SendAsync(new EchoChatClient(), streaming)).Text).And.NotBeEmpty();
        server.Requests.Count.Should().Be(0);
    }

    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic, false)]
    [InlineData(AIAgentFrameworkClientType.Anthropic, true)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, false)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, true)]
    public async Task FallbackChain_ClaudeServerRedirects_TheOtherModelAnswers(
        AIAgentFrameworkClientType claude, bool streaming)
    {
        using var other = new AnthropicStubServer(AnthropicStubReply.Text("from the other address"));
        using var configured = CreateRedirectingServer(307, other.BaseUrl, out _);
        using var factory = AnthropicLoopback.CreateFactory(claude, configured.BaseUrl.TrimEnd('/'));

        using var chain = await AnthropicLoopback.CreateChainAsync(
            factory, claude, AIAgentFrameworkClientType.Echo);
        var reply = await SendAsync(chain, streaming);

        reply.Text.Should().Be((await SendAsync(new EchoChatClient(), streaming)).Text).And.NotBeEmpty();
        other.Requests.Count.Should().Be(0);
    }

    /// <summary>
    /// Turning redirects off means replacing the SDK's connection. Its own has no time limit, because a
    /// default .NET connection stops at 100 seconds, before the SDK's limit, and it accepts gzip replies.
    /// </summary>
    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect)]
    public async Task Call_ConnectionReplaced_KeepsTheSdkTimeLimitAndCompression(
        AIAgentFrameworkClientType clientType)
    {
        string? accepted = null;
        using var server = new LocalHttpListener(async context =>
        {
            accepted = context.Request.Headers["Accept-Encoding"];
            using var compressed = new MemoryStream();
            await using (var gzip = new GZipStream(compressed, CompressionMode.Compress, leaveOpen: true))
                await gzip.WriteAsync(Encoding.UTF8.GetBytes(AnthropicStubReply.Text("hello back").ToJson()));
            context.Response.ContentType = "application/json";
            context.Response.Headers["Content-Encoding"] = "gzip";
            await context.Response.OutputStream.WriteAsync(compressed.ToArray());
        });
        using var factory = AnthropicLoopback.CreateFactory(clientType, server.BaseUrl.TrimEnd('/'));
        var chat = await CreateChatAsync(factory, clientType);

        var reply = await SendAsync(chat, streaming: false);

        accepted.Should().Be("gzip");
        reply.Text.Should().Be("hello back");
        chat.GetService<IAnthropicClient>()!.HttpClient.Timeout.Should().Be(Timeout.InfiniteTimeSpan);
    }

    public void Dispose() => _timeout.Dispose();

    private static LocalHttpListener CreateRedirectingServer(int status, string target, out Func<int> requests)
    {
        var count = 0;
        requests = () => Volatile.Read(ref count);
        return new LocalHttpListener(async context =>
        {
            Interlocked.Increment(ref count);
            await context.Request.InputStream.CopyToAsync(Stream.Null);
            context.Response.StatusCode = status;
            context.Response.RedirectLocation = target.TrimEnd('/') + "/elsewhere";
        });
    }

    /// <summary>
    /// Stops a test whose https address no longer needs the check, because a later .NET version handles it
    /// differently. Without this, the test could pass without testing anything, or try to reach the address.
    /// </summary>
    private static void AssertHttpsAddressCannotBeReadAgain(string address)
    {
        if (!address.StartsWith("https:", StringComparison.Ordinal))
            return;

        var rebuilt = new Uri(address).GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        Uri.TryCreate(rebuilt, UriKind.Absolute, out _).Should().BeFalse("otherwise this would not test the gap");
    }

    private Task<IChatClient> CreateChatAsync(ChatClientFactory factory, AIAgentFrameworkClientType clientType) =>
        factory.GetChatClientAsync(clientType, AnthropicLoopback.Model, _timeout.Token);

    private async Task<ChatResponse> SendAsync(IChatClient chat, bool streaming)
    {
        ChatMessage[] messages = [new(ChatRole.User, Prompt)];

        return streaming
            ? await chat.GetStreamingResponseAsync(messages, null, _timeout.Token)
                .ToChatResponseAsync(_timeout.Token)
            : await chat.GetResponseAsync(messages, null, _timeout.Token);
    }
}
