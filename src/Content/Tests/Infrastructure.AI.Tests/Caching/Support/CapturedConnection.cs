using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Application.AI.Common.Factories;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Agents;
using Application.AI.Common.Interfaces.Skills;
using Application.AI.Common.Interfaces.Tools;
using Application.AI.Common.Services;
using Application.AI.Common.Services.Skills;
using Application.AI.Common.Services.Tools;
using Azure.AI.Agents.Persistent;
using Azure.AI.Projects;
using Azure.Core.Pipeline;
using Domain.AI.Agents;
using Domain.AI.Skills;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using Infrastructure.AI.Factories;
using Infrastructure.AI.Helpers;
using Infrastructure.AI.Tests.Egress.Support;
using Infrastructure.AI.Tests.Helpers;
using Infrastructure.AI.Tests.Planner.StepExecutors;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Tests.Common;
using Xunit;

namespace Infrastructure.AI.Tests.Caching.Support;

/// <summary>
/// A real <see cref="ChatClientFactory"/> for one client type, with the app's own registrations, whose requests
/// are captured here and never reach a provider.
/// </summary>
/// <remarks>
/// Requests go to a loopback server where possible. Connections that need https and a token use a fake
/// handler. Every model call is answered with a 400, which nothing retries, because only the request matters.
/// Prompt caching is always on once a connection is created. The constructor sets whether it was already on when
/// the app registered its clients.
/// </remarks>
internal sealed class CapturedConnection : IDisposable
{
    public const string Stable = "STABLE TEXT";
    public const string Turn = "TURN TEXT";
    public const string Model = "stub-model";

    private const string FakeResource = "https://resource.invalid";
    private const string FakeProject = FakeResource + "/api/projects/probe";

    private readonly ConcurrentQueue<string> _bodies = new();
    private readonly LocalHttpListener _server;
    private readonly HttpClient _http;
    private readonly ServiceProvider _services;
    private readonly ServiceProvider _agentServices;
    private readonly IOptionsMonitor<AppConfig> _config;
    private readonly AIAgentFrameworkClientType _clientType;

    /// <param name="clientType">The connection to build.</param>
    /// <param name="cachingAtStartup">Whether caching was on when the app registered its clients.</param>
    /// <param name="replaceClients">
    /// Changes the app's registrations, as an app that brings its own client would. Receives the local server's
    /// address, which is the only one a replacement may use.
    /// </param>
    public CapturedConnection(
        AIAgentFrameworkClientType clientType,
        bool cachingAtStartup = true,
        Action<IServiceCollection, string>? replaceClients = null)
    {
        _clientType = clientType;
        _server = new LocalHttpListener(CaptureAsync);
        _http = new HttpClient(new CaptureHandler(_bodies));
        var url = _server.BaseUrl.TrimEnd('/');

        // Separate from the live settings below, as in the app, where a reload never changes the startup copy.
        var services = new ServiceCollection();
        services.AddInfrastructureAIDependencies(
            IsolatedAppConfig.Isolate(CreateConfig(clientType, url, cachingAtStartup)));
        services.AddKeyedSingleton(
            AgentFrameworkHelper.FoundryDirectResponsesClientKey, CreateResponsesClient(retry: true));
        services.AddKeyedSingleton(
            AgentFrameworkHelper.FoundryDirectResponsesNoRetryClientKey, CreateResponsesClient(retry: false));
        if (clientType == AIAgentFrameworkClientType.PersistentAgents)
        {
            // These agents run on Azure OpenAI.
            services.AddKeyedSingleton(
                AgentFrameworkHelper.AzureOpenAIClientKey,
                AgentFrameworkHelper.CreateAzureOpenAIV1Client(new Uri(url), "fake-key"));
            services.AddKeyedSingleton(
                AgentFrameworkHelper.AzureOpenAINoRetryClientKey,
                AgentFrameworkHelper.CreateAzureOpenAIV1Client(new Uri(url), "fake-key", disableProviderRetry: true));
        }
        replaceClients?.Invoke(services, url);
        _services = services.BuildServiceProvider();

        // Foundry is set only here, so that registration cannot create clients with a real Azure credential.
        var live = CreateConfig(clientType, url, caching: true);
        live.AI.AIFoundry.ProjectEndpoint = FakeProject;
        live.AI.AIFoundry.ResourceEndpoint = FakeResource;
        Framework = live.AI.AgentFramework;
        _config = Mock.Of<IOptionsMonitor<AppConfig>>(o => o.CurrentValue == live);

        Factory = new ChatClientFactory(_config, _services, CreateAdminClient()) { AnthropicDirectBaseUrl = url };
        _agentServices = new ServiceCollection()
            .AddSingleton<IFoundryAgentProvider>(CreateFoundryAgentProvider())
            .BuildServiceProvider();
    }

    /// <summary>The live settings. Changing one works like reloading the app's configuration.</summary>
    public AgentFrameworkConfig Framework { get; }

    public ChatClientFactory Factory { get; }

    /// <summary>The body of every request that had one, oldest first.</summary>
    public IReadOnlyList<string> Bodies => [.. _bodies];

    /// <summary>
    /// Builds a real agent whose instructions are <see cref="Stable"/>, then runs one turn that adds
    /// <see cref="Turn"/> after them.
    /// </summary>
    /// <returns>The error the 400 reply causes, or whatever stopped the request from being sent.</returns>
    public async Task<Exception?> RunAgentTurnAsync(bool streaming)
    {
        var contexts = new AgentExecutionContextFactory(
            NullLogger<AgentExecutionContextFactory>.Instance, _config, _agentServices, NullLoggerFactory.Instance,
            new ToolChainBuilder(
                NullLogger<ToolChainBuilder>.Instance, _agentServices, Mock.Of<IToolConverter>()),
            new SkillPrerequisiteResolver(), new UnsandboxedSkillFileReader(),
            PermissiveAdmission.PermissiveSanitizer(),
            Mock.Of<IAgentMetadataRegistry>(r => r.GetAll() == new List<AgentDefinition>()));
        var agents = new AgentFactory(
            NullLogger<AgentFactory>.Instance, _config,
            new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())),
            NullLoggerFactory.Instance, contexts, Mock.Of<ISkillMetadataRegistry>(), Factory, _agentServices,
            new InMemorySkillCompletionTracker());

        return await Record.ExceptionAsync(async () =>
        {
            var context = await contexts.MapToAgentContextAsync(
                new SkillDefinition { Id = "probe", Name = "probe", Description = "probe", Instructions = "SKILL" },
                new SkillAgentOptions { AgentInstructions = Stable });
            var agent = _clientType == AIAgentFrameworkClientType.PersistentAgents
                ? (await agents.CreatePersistentAgentAsync(context)).Agent
                : await agents.CreateAgentAsync(context);

            CallerTurnContextScope.Current = Turn;
            if (streaming)
                await foreach (var _ in agent.RunStreamingAsync("hi")) { }
            else
                await agent.RunAsync("hi");
        });
    }

    public void Dispose()
    {
        Factory.Dispose();
        _agentServices.Dispose();
        _services.Dispose();
        _http.Dispose();
        _server.Dispose();
    }

    private static AppConfig CreateConfig(AIAgentFrameworkClientType clientType, string url, bool caching) => new()
    {
        AI = new AIConfig
        {
            AgentFramework = new AgentFrameworkConfig
            {
                ApiKey = "fake-key",
                Endpoint = url,
                ClientType = clientType,
                DefaultDeployment = Model,
                EnablePromptCaching = caching
            }
        }
    };

    private async Task CaptureAsync(HttpListenerContext context)
    {
        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        _bodies.Enqueue(await reader.ReadToEndAsync());
        context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
    }

    private OpenAI.Responses.ResponsesClient CreateResponsesClient(bool retry) =>
        AgentFrameworkHelper.CreateFoundryDirectResponsesClient(
            new Uri(FakeResource), new StaticTokenCredential("fake-token"), disableProviderRetry: !retry,
            new HttpClientPipelineTransport(_http));

    private PersistentAgentsAdministrationClient CreateAdminClient() => new(
        FakeProject, new StaticTokenCredential("fake-token"),
        new PersistentAgentsAdministrationClientOptions { Transport = new HttpClientTransport(_http) });

    private FoundryAgentProvider CreateFoundryAgentProvider() => new(
        new AIProjectClient(
            new Uri(FakeProject), new StaticTokenCredential("fake-token"),
            new AIProjectClientOptions { Transport = new HttpClientPipelineTransport(_http) }),
        NullLoggerFactory.Instance,
        new ServiceCollection().BuildServiceProvider());

    /// <summary>Answers requests that save or read an agent, and refuses everything else.</summary>
    private sealed class CaptureHandler(ConcurrentQueue<string> bodies) : HttpMessageHandler
    {
        private const string Agent = $$$"""
            {"id":"agent-1","object":"assistant","created_at":1700000000,"name":"probe","description":null,
             "model":"{{{Model}}}","instructions":"","tools":[],"tool_resources":{},"temperature":1,"top_p":1,
             "response_format":"auto","metadata":{}}
            """;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
                bodies.Enqueue(await request.Content.ReadAsStringAsync(cancellationToken));

            return request.RequestUri!.AbsolutePath.Contains("/assistants", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(Agent, Encoding.UTF8, "application/json")
                }
                : new HttpResponseMessage(HttpStatusCode.BadRequest);
        }

        // Azure's agent client can send some requests synchronously.
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
            SendAsync(request, cancellationToken).GetAwaiter().GetResult();
    }
}
