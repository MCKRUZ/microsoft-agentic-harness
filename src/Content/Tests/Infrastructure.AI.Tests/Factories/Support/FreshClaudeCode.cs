using System.Reflection;
using Anthropic;
using Application.AI.Common.Interfaces;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using Infrastructure.AI.Factories;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace Infrastructure.AI.Tests.Factories.Support;

/// <summary>
/// New copies of <c>Infrastructure.AI</c> and the Claude SDK, as they are when an app has just started.
/// </summary>
/// <remarks>
/// The SDK reads <c>ANTHROPIC_CUSTOM_HEADERS</c> once per process and keeps the result, so a test that set it for
/// the usual copies could change every later Claude test. Each instance of this class has its own result.
/// </remarks>
internal sealed class FreshClaudeCode() : FreshCode(
    typeof(ChatClientFactory).Assembly,
    typeof(AnthropicClient).Assembly)
{
    /// <summary>Builds this copy's real factory, whose Claude clients can only reach a loopback server.</summary>
    public IChatClientFactory CreateFactory(
        AIAgentFrameworkClientType clientType,
        string baseUrl,
        Action<AgentFrameworkConfig>? configure = null,
        ILoggerProvider? logs = null)
    {
        // Checks that the SDK is a new copy too.
        _ = Find(typeof(AnthropicClient));

        var appConfig = AnthropicLoopback.CreateConfig(clientType, baseUrl, configure);
        var services = new ServiceCollection();
        if (logs is not null)
            services.AddLogging(builder => builder.AddProvider(logs));

        var type = Find(typeof(ChatClientFactory));
        var factory = Activator.CreateInstance(
            type,
            Mock.Of<IOptionsMonitor<AppConfig>>(o => o.CurrentValue == appConfig),
            services.BuildServiceProvider(),
            null)!;
        type.GetProperty(
                nameof(ChatClientFactory.AnthropicDirectBaseUrl), BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(factory, baseUrl);

        return (IChatClientFactory)factory;
    }

    /// <summary>Builds a client from this copy of the SDK alone, without any of the harness's own checks.</summary>
    public IChatClient CreateSdkClient(string baseUrl)
    {
        // Checks that the address is loopback.
        _ = AnthropicLoopback.CreateConfig(AIAgentFrameworkClientType.AnthropicDirect, baseUrl);

        var optionsType = Find(typeof(Anthropic.Core.ClientOptions));
        var options = Activator.CreateInstance(optionsType)!;
        optionsType.GetProperty("BaseUrl")!.SetValue(options, baseUrl);
        optionsType.GetProperty("ApiKey")!.SetValue(options, AnthropicLoopback.ApiKey);

        var client = Activator.CreateInstance(Find(typeof(AnthropicClient)), options);
        var asChatClient = Find(typeof(AnthropicClientExtensions)).GetMethod(
            nameof(AnthropicClientExtensions.AsIChatClient),
            [Find(typeof(IAnthropicClient)), typeof(string), typeof(int?)])!;

        return (IChatClient)asChatClient.Invoke(null, [client, AnthropicLoopback.Model, 100])!;
    }
}
