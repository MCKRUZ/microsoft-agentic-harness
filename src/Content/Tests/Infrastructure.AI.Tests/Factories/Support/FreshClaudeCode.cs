using System.Reflection;
using System.Runtime.Loader;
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
/// the usual copies could change every later Claude test. Each instance of this class has its own result. All
/// other code, including the interfaces used here, is shared with the test.
/// </remarks>
internal sealed class FreshClaudeCode : AssemblyLoadContext
{
    private static readonly Assembly[] UsualCopies =
        [typeof(ChatClientFactory).Assembly, typeof(AnthropicClient).Assembly];

    private readonly Assembly _harness;
    private readonly Assembly _sdk;

    public FreshClaudeCode() : base(isCollectible: true)
    {
        _harness = LoadNewCopy(UsualCopies[0]);
        _sdk = LoadNewCopy(UsualCopies[1]);
    }

    /// <summary>Builds this copy's real factory, whose Claude clients can only reach a loopback server.</summary>
    public IChatClientFactory CreateFactory(
        AIAgentFrameworkClientType clientType,
        string baseUrl,
        Action<AgentFrameworkConfig>? configure = null,
        ILoggerProvider? logs = null)
    {
        var appConfig = AnthropicLoopback.CreateConfig(clientType, baseUrl, configure);
        var services = new ServiceCollection();
        if (logs is not null)
            services.AddLogging(builder => builder.AddProvider(logs));

        var type = Find(_harness, typeof(ChatClientFactory));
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

        var optionsType = Find(_sdk, typeof(Anthropic.Core.ClientOptions));
        var options = Activator.CreateInstance(optionsType)!;
        optionsType.GetProperty("BaseUrl")!.SetValue(options, baseUrl);
        optionsType.GetProperty("ApiKey")!.SetValue(options, AnthropicLoopback.ApiKey);

        var client = Activator.CreateInstance(Find(_sdk, typeof(AnthropicClient)), options);
        var asChatClient = Find(_sdk, typeof(AnthropicClientExtensions)).GetMethod(
            nameof(AnthropicClientExtensions.AsIChatClient),
            [Find(_sdk, typeof(IAnthropicClient)), typeof(string), typeof(int?)])!;

        return (IChatClient)asChatClient.Invoke(null, [client, AnthropicLoopback.Model, 100])!;
    }

    /// <inheritdoc />
    protected override Assembly? Load(AssemblyName assemblyName) =>
        UsualCopies.FirstOrDefault(usual => usual.GetName().Name == assemblyName.Name) is { } usual
            ? LoadFromAssemblyPath(usual.Location)
            : null;

    private Assembly LoadNewCopy(Assembly usual)
    {
        var copy = LoadFromAssemblyName(usual.GetName());

        return copy != usual && GetLoadContext(copy) == this
            ? copy
            : throw new InvalidOperationException($"{usual.GetName().Name} is not a new copy, so a test could "
                + "change the settings every other Claude test uses.");
    }

    private static Type Find(Assembly copy, Type usual) => copy.GetType(usual.FullName!, throwOnError: true)!;
}
