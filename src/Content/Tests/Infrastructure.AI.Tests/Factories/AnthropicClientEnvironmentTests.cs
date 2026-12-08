using System.Collections.Concurrent;
using System.Diagnostics;
using Anthropic;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using FluentAssertions;
using Infrastructure.AI.Factories;
using Infrastructure.AI.Tests.Factories.Support;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests.Factories;

/// <summary>
/// Pins that the environment variables the Claude SDK reads for itself cannot replace what the harness is
/// configured with.
/// </summary>
/// <remarks>
/// The SDK falls back to these variables for anything a client leaves unset, so a key meant for another tool
/// could reach Azure, requests could go to another host, or message text could be written to traces.
/// <para>
/// It reads the variables tested here for each client, so setting them during a test is a real check.
/// <c>ANTHROPIC_CUSTOM_HEADERS</c> is different: it is read once per process, so it is tested in
/// <see cref="AnthropicCustomHeadersTests"/>, with new copies of the code.
/// </para>
/// </remarks>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class AnthropicClientEnvironmentTests : IDisposable
{
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));
    private readonly Dictionary<string, string?> _original = [];

    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic, "ANTHROPIC_API_KEY")]
    [InlineData(AIAgentFrameworkClientType.Anthropic, "ANTHROPIC_AUTH_TOKEN")]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, "ANTHROPIC_API_KEY")]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect, "ANTHROPIC_AUTH_TOKEN")]
    public async Task CredentialInTheEnvironment_IsNeverSent(
        AIAgentFrameworkClientType clientType, string variable)
    {
        Set(variable, "environment-secret");
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));

        await SendAsync(clientType, server);

        AnthropicLoopback.AssertOnlyConfiguredKeySent(
            server.Requests.Should().ContainSingle().Subject, clientType);
    }

    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect)]
    public async Task BaseUrlInTheEnvironment_DoesNotMoveTheRequest(AIAgentFrameworkClientType clientType)
    {
        Set("ANTHROPIC_BASE_URL", "http://127.0.0.1:1");
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));

        await SendAsync(clientType, server);

        server.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task DirectClient_ByDefault_TargetsProduction_WhateverConfigurationOrTheEnvironmentSays()
    {
        // Builds the client without sending anything.
        Set("ANTHROPIC_BASE_URL", "http://127.0.0.1:1");
        var appConfig = new AppConfig
        {
            AI = new AIConfig
            {
                AgentFramework = new AgentFrameworkConfig
                {
                    ApiKey = AnthropicLoopback.ApiKey,
                    Endpoint = "http://127.0.0.1:2",
                    ClientType = AIAgentFrameworkClientType.AnthropicDirect,
                }
            }
        };
        using var factory = new ChatClientFactory(
            Mock.Of<IOptionsMonitor<AppConfig>>(o => o.CurrentValue == appConfig),
            new ServiceCollection().BuildServiceProvider());

        var chat = await factory.GetChatClientAsync(
            AIAgentFrameworkClientType.AnthropicDirect, AnthropicLoopback.Model, _timeout.Token);

        chat.GetService<IAnthropicClient>()!.BaseUrl.Should().Be("https://api.anthropic.com");
    }

    [Theory]
    [InlineData(AIAgentFrameworkClientType.Anthropic)]
    [InlineData(AIAgentFrameworkClientType.AnthropicDirect)]
    public async Task TraceSettingsInTheEnvironment_DoNotTurnOnTheSdksOwnTraces(
        AIAgentFrameworkClientType clientType)
    {
        // With this content mode the SDK's traces hold message text.
        Set("ANTHROPIC_OPEN_TELEMETRY", "true");
        Set("ANTHROPIC_OPEN_TELEMETRY_TRACES_CONTENT_MODE", "content");
        var sdkActivities = new ConcurrentQueue<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name.Contains("Anthropic", StringComparison.OrdinalIgnoreCase),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity => sdkActivities.Enqueue(activity.OperationName)
        };
        ActivitySource.AddActivityListener(listener);
        using var server = new AnthropicStubServer(AnthropicStubReply.Text("hello back"));

        await SendAsync(clientType, server);

        server.Requests.Should().ContainSingle();
        sdkActivities.Should().BeEmpty();
    }

    public void Dispose()
    {
        foreach (var (name, value) in _original)
            Environment.SetEnvironmentVariable(name, value);
        _timeout.Dispose();
    }

    private void Set(string name, string value)
    {
        _original.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    private async Task SendAsync(AIAgentFrameworkClientType clientType, AnthropicStubServer server)
    {
        using var factory = AnthropicLoopback.CreateFactory(clientType, server);
        var chat = await factory.GetChatClientAsync(clientType, AnthropicLoopback.Model, _timeout.Token);
        await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], null, _timeout.Token);
    }
}
