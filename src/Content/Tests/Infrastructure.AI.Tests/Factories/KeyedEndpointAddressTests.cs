using Domain.Common.Config.AI;
using FluentAssertions;
using Infrastructure.AI.Clients;
using Infrastructure.AI.Helpers;
using Infrastructure.AI.Tests.Factories.Support;
using Xunit;

namespace Infrastructure.AI.Tests.Factories;

/// <summary>
/// Pins that Azure OpenAI and Claude through Foundry agree on which addresses are safe to send a key to: https,
/// or plain http that stays on this machine. Anyone on the network path can read a key sent over plain http.
/// </summary>
/// <remarks>Only builds the clients, so nothing can leave this machine even if the check is lost.</remarks>
public sealed class KeyedEndpointAddressTests
{
    private static readonly AIAgentFrameworkClientType[] ClientTypes =
        [AIAgentFrameworkClientType.AzureOpenAI, AIAgentFrameworkClientType.Anthropic];

    /// <summary>.NET calls these old-style IPv6 addresses loopback, but they are sent out over the network.</summary>
    public static TheoryData<AIAgentFrameworkClientType, string> FalseLoopbackAddresses =>
        ForEachClientType("http://[::127.0.0.1]:8080", "http://[::7f00:1]:8080");

    public static TheoryData<AIAgentFrameworkClientType, string> OtherUnsafeAddresses =>
        ForEachClientType("http://resource.invalid:8080", "ftp://localhost:8080");

    /// <summary>The control: https, and the usual ways to name this machine. .NET reads "loopback" as "localhost".</summary>
    public static TheoryData<AIAgentFrameworkClientType, string> SafeAddresses =>
        ForEachClientType(
            "https://resource.invalid:8443",
            "http://localhost:8080",
            "http://loopback:8080",
            "http://127.0.0.1:8080",
            "http://127.1.2.3:8080",
            "http://[::1]:8080");

    [Theory]
    [MemberData(nameof(FalseLoopbackAddresses))]
    public async Task CreateClient_AddressOnlyLooksLocal_IsRefused(
        AIAgentFrameworkClientType clientType, string address)
    {
        new Uri(address).IsLoopback.Should().BeTrue("otherwise this would not test the gap");

        (await IsRefusedAsync(clientType, address)).Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(OtherUnsafeAddresses))]
    public async Task CreateClient_AddressIsNotHttpsOrLocalHttp_IsRefused(
        AIAgentFrameworkClientType clientType, string address)
    {
        (await IsRefusedAsync(clientType, address)).Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(SafeAddresses))]
    public async Task CreateClient_AddressIsHttpsOrLocalHttp_IsAllowed(
        AIAgentFrameworkClientType clientType, string address)
    {
        (await IsRefusedAsync(clientType, address)).Should().BeFalse();
    }

    private static TheoryData<AIAgentFrameworkClientType, string> ForEachClientType(params string[] addresses)
    {
        var data = new TheoryData<AIAgentFrameworkClientType, string>();
        foreach (var clientType in ClientTypes)
        {
            foreach (var address in addresses)
                data.Add(clientType, address);
        }

        return data;
    }

    private static Task<bool> IsRefusedAsync(AIAgentFrameworkClientType clientType, string address) =>
        clientType == AIAgentFrameworkClientType.AzureOpenAI
            ? Task.FromResult(IsRefusedByAzureOpenAI(address))
            : IsRefusedByFoundryClaudeAsync(address);

    /// <summary>Azure OpenAI refuses an address when the client is built. Any other error fails the test.</summary>
    private static bool IsRefusedByAzureOpenAI(string address)
    {
        try
        {
            AgentFrameworkHelper.CreateAzureOpenAIV1Client(new Uri(address), "fake-key");
            return false;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("must use https", StringComparison.Ordinal))
        {
            return true;
        }
    }

    /// <summary>
    /// Claude is still built, but with a client that can only fail. An allowed address must get the real Claude
    /// client, so a client that is neither fails the test.
    /// </summary>
    private static async Task<bool> IsRefusedByFoundryClaudeAsync(string address)
    {
        using var factory = AnthropicLoopback.CreateFactory(
            AIAgentFrameworkClientType.Anthropic, "http://127.0.0.1:1", c => c.Endpoint = address);

        var chat = await factory.GetChatClientAsync(AIAgentFrameworkClientType.Anthropic, AnthropicLoopback.Model);
        var refused = chat.GetService(typeof(UnusableChatClient)) is not null;
        var working = chat.GetService(typeof(AnthropicHarnessChatClient)) is not null;

        return refused != working
            ? refused
            : throw new InvalidOperationException($"Expected either a refused or a working Claude client for {address}.");
    }
}
