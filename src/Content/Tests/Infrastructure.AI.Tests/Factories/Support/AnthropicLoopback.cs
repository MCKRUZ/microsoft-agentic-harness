using System.Net;
using Application.AI.Common.Interfaces;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using Domain.Common.Config.AI.Resilience;
using FluentAssertions;
using Infrastructure.AI.Factories;
using Infrastructure.AI.Resilience;
using Infrastructure.AI.Tests.Resilience;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Infrastructure.AI.Tests.Factories.Support;

/// <summary>
/// Builds a real <see cref="ChatClientFactory"/> whose Claude clients can only reach a loopback server.
/// </summary>
/// <remarks>
/// For <c>AnthropicDirect</c> the configured endpoint is an address nothing listens on, so a test also fails
/// if that client type ever starts taking its address from configuration.
/// </remarks>
internal static class AnthropicLoopback
{
    public const string Model = "stub-model";
    public const string ApiKey = "fake-key";

    private const string UnusedEndpoint = "http://127.0.0.1:1";

    public static ChatClientFactory CreateFactory(
        AIAgentFrameworkClientType clientType,
        AnthropicStubServer server,
        Action<AgentFrameworkConfig>? configure = null,
        ILogger<ChatClientFactory>? logger = null) =>
        CreateFactory(clientType, server.BaseUrl, configure, logger);

    /// <summary>Builds the factory for a server that is not an <see cref="AnthropicStubServer"/>.</summary>
    public static ChatClientFactory CreateFactory(
        AIAgentFrameworkClientType clientType,
        string baseUrl,
        Action<AgentFrameworkConfig>? configure = null,
        ILogger<ChatClientFactory>? logger = null)
    {
        var appConfig = CreateConfig(clientType, baseUrl, configure);
        var services = new ServiceCollection();
        if (logger is not null)
            services.AddSingleton(logger);

        return new ChatClientFactory(
            Mock.Of<IOptionsMonitor<AppConfig>>(o => o.CurrentValue == appConfig),
            services.BuildServiceProvider())
        {
            AnthropicDirectBaseUrl = baseUrl
        };
    }

    /// <summary>Builds the factory's settings, and refuses an address that is not loopback.</summary>
    public static AppConfig CreateConfig(
        AIAgentFrameworkClientType clientType, string baseUrl, Action<AgentFrameworkConfig>? configure = null)
    {
        if (!IPAddress.TryParse(new Uri(baseUrl).Host, out var address)
            || !IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address))
            throw new InvalidOperationException($"Refusing to continue: '{baseUrl}' is not loopback.");

        var framework = new AgentFrameworkConfig
        {
            ApiKey = ApiKey,
            Endpoint = clientType == AIAgentFrameworkClientType.AnthropicDirect ? UnusedEndpoint : baseUrl,
            ClientType = clientType,
        };
        configure?.Invoke(framework);

        return new AppConfig { AI = new AIConfig { AgentFramework = framework } };
    }

    /// <summary>Builds the real fallback chain over <paramref name="factory"/>, in the order given.</summary>
    public static Task<IChatClient> CreateChainAsync(
        IChatClientFactory factory, params IEnumerable<AIAgentFrameworkClientType> order)
    {
        var config = ResilienceTestSupport.CreateConfig();
        config.Enabled = true;
        config.FallbackChain =
        [
            .. order.Select(t => new FallbackProviderConfig { ClientType = t, DeploymentId = $"{t}-model" })
        ];

        return new ResilientChatClientProvider(
            factory,
            Mock.Of<IOptionsMonitor<ResilienceConfig>>(o => o.CurrentValue == config),
            Mock.Of<IOptionsMonitor<AppConfig>>(o => o.CurrentValue == new AppConfig()),
            new PollyProviderHealthMonitor(null),
            ResilienceTestSupport.CreateClassifier(config),
            NullLoggerFactory.Instance,
            NullLogger<ResilientChatClientProvider>.Instance).GetResilientChatClientAsync();
    }

    /// <summary>
    /// Asserts that the request carries only the configured key, in the header this client type uses.
    /// </summary>
    /// <remarks>
    /// The values are exact, so a header sent twice (which arrives comma-joined) fails as well. They are
    /// compared before the assertion so that a failure does not print them: a bug could send a real key from
    /// the environment.
    /// </remarks>
    public static void AssertOnlyConfiguredKeySent(StubRequest request, AIAgentFrameworkClientType clientType)
    {
        (string?, string?) expected = clientType == AIAgentFrameworkClientType.Anthropic
            ? (ApiKey, null)
            : (null, $"Bearer {ApiKey}");

        ((request.ApiKey, request.Authorization) == expected).Should().BeTrue(
            "only the configured key may be sent, in the header {0} uses", clientType);
    }
}
