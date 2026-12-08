using Domain.Common.Config.AI;
using FluentAssertions;
using Infrastructure.AI.Factories;
using Infrastructure.AI.Tests.Factories.Support;
using Xunit;

namespace Infrastructure.AI.Tests.Factories;

/// <summary>
/// Tests that a Claude client type counts as available only if its calls can be sent. Otherwise the health page
/// says it is ready while every call fails. The status is public, so it must never show a setting's value.
/// </summary>
public sealed class ClaudeAvailabilityTests
{
    private const string Address = "http://127.0.0.1:1";
    private const string Secret = "s3cret";
    private const string KeySetting = "AppConfig:AI:AgentFramework:ApiKey";
    private const string AddressSetting = "AppConfig:AI:AgentFramework:Endpoint";

    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic, "")]
    [InlineData(AIAgentFrameworkClientType.Anthropic, Secret + " x")]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, "")]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, Secret + " x")]
    public void GetProviderStatus_KeyCannotBeUsed_NamesTheKeySetting(AIAgentFrameworkClientType clientType, string key)
    {
        using var factory = AnthropicLoopback.CreateFactory(clientType, Address, c => c.ApiKey = key);

        AssertUnavailable(factory, clientType, KeySetting);
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://" + Secret + "@127.0.0.1")]
    [InlineData("http://example.invalid/" + Secret)]
    [InlineData(Secret)]
    public void GetProviderStatus_FoundryAddressCannotBeUsed_NamesTheAddressSetting(string address)
    {
        const AIAgentFrameworkClientType clientType = AIAgentFrameworkClientType.Anthropic;
        using var factory = AnthropicLoopback.CreateFactory(clientType, Address, c => c.Endpoint = address);

        AssertUnavailable(factory, clientType, AddressSetting);
    }

    [Fact]
    public void GetProviderStatus_NeitherSettingCanBeUsed_NamesBoth()
    {
        const AIAgentFrameworkClientType clientType = AIAgentFrameworkClientType.Anthropic;
        using var factory = AnthropicLoopback.CreateFactory(clientType, Address, c =>
        {
            c.ApiKey = Secret + " x";
            c.Endpoint = Secret;
        });

        AssertUnavailable(factory, clientType, KeySetting, AddressSetting);
    }

    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic, "fake-key", Address)]
    [InlineData(AIAgentFrameworkClientType.Anthropic, "fake-key ", "https://example.invalid/")]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, "fake-key ", Address)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, "fake-key", Secret)]
    public void GetProviderStatus_SettingsCanBeUsed_IsAvailable(
        AIAgentFrameworkClientType clientType, string key, string address)
    {
        // AnthropicDirect does not use the address.
        using var factory = AnthropicLoopback.CreateFactory(clientType, Address, c =>
        {
            c.ApiKey = key;
            c.Endpoint = address;
        });

        var status = factory.GetProviderStatus();

        factory.IsAvailable(clientType).Should().BeTrue();
        status.IsConfigured.Should().BeTrue();
        status.MissingSettings.Should().BeEmpty();
    }

    [Fact]
    public void GetMissingSettings_ChecksTheTypeItIsGiven_AndNamesNoneForAnAvailableType()
    {
        using var factory = AnthropicLoopback.CreateFactory(AIAgentFrameworkClientType.AnthropicDirect, Address, c =>
        {
            c.ApiKey = "";
            c.Endpoint = "";
        });

        factory.GetMissingSettings(AIAgentFrameworkClientType.AnthropicDirect).Should().Equal(KeySetting);
        factory.GetMissingSettings(AIAgentFrameworkClientType.Anthropic).Should()
            .BeEquivalentTo(KeySetting, AddressSetting);
        factory.GetMissingSettings(AIAgentFrameworkClientType.Echo).Should().BeEmpty();
    }

    private static void AssertUnavailable(
        ChatClientFactory factory, AIAgentFrameworkClientType clientType, params string[] settings)
    {
        var status = factory.GetProviderStatus();

        factory.IsAvailable(clientType).Should().BeFalse();
        status.IsConfigured.Should().BeFalse();
        status.MissingSettings.Should().BeEquivalentTo(settings);
    }
}
