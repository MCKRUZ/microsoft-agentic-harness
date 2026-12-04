using Anthropic.Core;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Models;
using Azure.AI.Agents.Persistent;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using Infrastructure.AI.Clients;
using Infrastructure.AI.Helpers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenAI;
using OpenAI.Responses;

namespace Infrastructure.AI.Factories;

/// <summary>
/// Creates <see cref="IChatClient"/> instances from Azure OpenAI, OpenAI, or AI Foundry persistent agents.
/// Resolves SDK clients from DI and caches persistent agent lookups with thread-safe access.
/// </summary>
/// <remarks>
/// <para>
/// For <see cref="AIAgentFrameworkClientType.PersistentAgents"/>, the factory uses the
/// <see cref="PersistentAgentsAdministrationClient"/> for agent CRUD (create, get, list) and
/// delegates conversation execution to the underlying Azure OpenAI chat client using the
/// agent's model deployment. This approach works because AI Foundry persistent agents run
/// on Azure OpenAI under the hood — the agent's instructions and tools are configured via
/// the <see cref="Domain.AI.Agents.AgentExecutionContext"/> pipeline rather than server-side state.
/// </para>
/// <para>
/// The <see cref="PersistentAgentsAdministrationClient"/> dependency is optional — it is only
/// registered in DI when <c>AppConfig.AI.AIFoundry.IsConfigured</c> is true.
/// </para>
/// </remarks>
public sealed partial class ChatClientFactory : IChatClientFactory, IDisposable
{
    private readonly IOptionsMonitor<AppConfig> _appConfig;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<ChatClientFactory>? _logger;
    private readonly PersistentAgentsAdministrationClient? _adminClient;
    private readonly MemoryCache _clientCache;
    private readonly SemaphoreSlim _cacheLock = new(1, 1);

    /// <summary>
    /// Where <see cref="AIAgentFrameworkClientType.AnthropicDirect"/> clients send requests. Configuration
    /// cannot change it, so it cannot send the key elsewhere; only tests do, to use a loopback server.
    /// </summary>
    internal string AnthropicDirectBaseUrl { get; init; } = EnvironmentUrl.Production;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChatClientFactory"/> class.
    /// </summary>
    public ChatClientFactory(
        IOptionsMonitor<AppConfig> appConfig,
        IServiceProvider serviceProvider,
        PersistentAgentsAdministrationClient? adminClient = null)
    {
        _appConfig = appConfig;
        _serviceProvider = serviceProvider;
        _adminClient = adminClient;
        _logger = serviceProvider.GetService<ILogger<ChatClientFactory>>();
        _clientCache = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = 100,
            CompactionPercentage = 0.25
        });

        LogProviderConfigurationStatus();
    }

    private void LogProviderConfigurationStatus()
    {
        var status = GetProviderStatus();

        if (status.IsConfigured)
        {
            _logger?.LogInformation(
                "AI provider '{ClientType}' is available (Deployment={Deployment}).",
                status.ClientType, status.DefaultDeployment);
            return;
        }

        _logger?.LogWarning(
            "AI provider '{ClientType}' is NOT available. Missing or unusable: [{Missing}]. " +
            "Check each one. AppConfig settings can come from user-secrets, environment variables, or appsettings.{{Environment}}.json. " +
            "Agent requests that need it will fail until this is resolved.",
            status.ClientType,
            status.MissingSettings.Count == 0 ? "credentials" : string.Join(", ", status.MissingSettings));
    }

    /// <inheritdoc />
    public AiProviderStatus GetProviderStatus()
    {
        var framework = _appConfig.CurrentValue.AI.AgentFramework;
        var clientType = framework.ClientType;
        var configured = IsAvailable(clientType);
        IReadOnlyList<string> missing = configured ? [] : ComputeMissingSettings(clientType);

        // This check is deliberately not part of IsAvailable. A caller that chooses a model by availability must
        // get the error from a blocked Claude, not an answer from a different model.
        if (clientType is AIAgentFrameworkClientType.Anthropic or AIAgentFrameworkClientType.AnthropicDirect
            && ClaudeCustomHeaders.BlockCalls)
        {
            configured = false;
            missing = [.. missing, $"{ClaudeCustomHeaders.Setting} (remove it)"];
        }

        return new AiProviderStatus(
            ClientType: clientType,
            DefaultDeployment: framework.DefaultDeployment,
            IsConfigured: configured,
            MissingSettings: missing);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetMissingSettings(AIAgentFrameworkClientType clientType) =>
        IsAvailable(clientType) ? [] : ComputeMissingSettings(clientType);

    /// <summary>
    /// Names the configuration settings to fix before the given client type can be used, as config-key paths
    /// so the message is directly actionable. For Claude, that includes a setting real calls would refuse, and
    /// <see cref="IsAvailable"/> uses this same check. Other types can be available even when this names a
    /// setting, so check <see cref="IsAvailable"/> first.
    /// </summary>
    private IReadOnlyList<string> ComputeMissingSettings(AIAgentFrameworkClientType clientType)
    {
        // Both Foundry types authenticate via Entra (not an API key), each against its own
        // AppConfig:AI:AIFoundry setting — ProjectEndpoint for the Project-scoped agent path,
        // ResourceEndpoint for the direct-inference path (issue #382).
        var foundry = _appConfig.CurrentValue.AI.AIFoundry;
        (bool IsConfigured, string RequiredSetting)? foundryRequirement = clientType switch
        {
            AIAgentFrameworkClientType.FoundryResponses =>
                (foundry.IsConfigured, "AppConfig:AI:AIFoundry:ProjectEndpoint"),
            AIAgentFrameworkClientType.FoundryDirectResponses =>
                (foundry.IsDirectResponsesConfigured, "AppConfig:AI:AIFoundry:ResourceEndpoint"),
            _ => null
        };
        if (foundryRequirement is { } requirement)
            return requirement.IsConfigured ? [] : [requirement.RequiredSetting];

        var framework = _appConfig.CurrentValue.AI.AgentFramework;
        var missing = new List<string>();

        var isClaude = clientType is AIAgentFrameworkClientType.Anthropic or AIAgentFrameworkClientType.AnthropicDirect;
        if (string.IsNullOrWhiteSpace(framework.ApiKey)
            || (isClaude && !TryGetUsableClaudeKey(framework.ApiKey, out _)))
        {
            missing.Add(ApiKeySetting);
        }

        if (RequiresEndpoint(clientType)
            && (string.IsNullOrWhiteSpace(framework.Endpoint)
                || (isClaude && !TryGetFoundryClaudeAddress(framework.Endpoint, out _))))
        {
            missing.Add(EndpointSetting);
        }

        if (clientType == AIAgentFrameworkClientType.PersistentAgents && _adminClient is null)
            missing.Add("AppConfig:AI:AIFoundry:ProjectEndpoint");

        return missing;
    }

    /// <summary>
    /// Whether <paramref name="clientType"/> requires <c>AppConfig:AI:AgentFramework:Endpoint</c> to
    /// be set. Single source of truth for both <see cref="ComputeMissingSettings"/> and
    /// <see cref="IsAvailable"/>, so a new endpoint-optional client type is declared exempt in one
    /// place instead of needing the same fact re-derived independently in both methods.
    /// </summary>
    /// <remarks>
    /// <see cref="AIAgentFrameworkClientType.OpenAI"/> and
    /// <see cref="AIAgentFrameworkClientType.PersistentAgents"/> route through SDK clients whose
    /// base address is resolved elsewhere (DI registration, Azure Foundry admin credentials);
    /// <see cref="AIAgentFrameworkClientType.AnthropicDirect"/> always uses
    /// <c>https://api.anthropic.com</c> (issue #592). Every other type not covered by
    /// <see cref="ComputeMissingSettings"/>'s own Foundry-specific branch requires it.
    /// </remarks>
    private static bool RequiresEndpoint(AIAgentFrameworkClientType clientType) => clientType switch
    {
        AIAgentFrameworkClientType.OpenAI => false,
        AIAgentFrameworkClientType.PersistentAgents => false,
        AIAgentFrameworkClientType.AnthropicDirect => false,
        _ => true
    };

    /// <summary>
    /// Whether the configured <c>AppConfig:AI:AgentFramework:Endpoint</c> satisfies
    /// <paramref name="clientType"/>'s requirement — trivially true for a type
    /// <see cref="RequiresEndpoint"/> exempts, otherwise true only when Endpoint is set.
    /// </summary>
    private bool IsEndpointSatisfied(AIAgentFrameworkClientType clientType) =>
        !RequiresEndpoint(clientType) || !string.IsNullOrWhiteSpace(_appConfig.CurrentValue.AI.AgentFramework.Endpoint);

    /// <inheritdoc />
    public bool IsAvailable(AIAgentFrameworkClientType clientType)
    {
        return clientType switch
        {
            AIAgentFrameworkClientType.AzureOpenAI => _serviceProvider.GetKeyedService<OpenAIClient>(
                AgentFrameworkHelper.AzureOpenAIClientKey) != null,
            AIAgentFrameworkClientType.OpenAI => _serviceProvider.GetService<OpenAIClient>() != null,
            AIAgentFrameworkClientType.AzureAIInference => IsEndpointSatisfied(clientType)
                && _appConfig.CurrentValue.AI.AgentFramework.IsConfigured,
            AIAgentFrameworkClientType.PersistentAgents => _adminClient != null,
            AIAgentFrameworkClientType.Anthropic or AIAgentFrameworkClientType.AnthropicDirect =>
                ComputeMissingSettings(clientType).Count == 0,
            // FoundryResponses yields an AIAgent (built by AgentFactory via IFoundryAgentProvider),
            // not an IChatClient. Availability is reported here for consistency and health checks,
            // and is gated on the Foundry project endpoint being configured.
            AIAgentFrameworkClientType.FoundryResponses => _appConfig.CurrentValue.AI.AIFoundry.IsConfigured,
            AIAgentFrameworkClientType.FoundryDirectResponses =>
                _appConfig.CurrentValue.AI.AIFoundry.IsDirectResponsesConfigured
                && _serviceProvider.GetKeyedService<ResponsesClient>(
                    AgentFrameworkHelper.FoundryDirectResponsesClientKey) != null,
            AIAgentFrameworkClientType.Echo => true,
            _ => false
        };
    }

    /// <inheritdoc />
    public Task<IChatClient> GetChatClientAsync(
        AIAgentFrameworkClientType clientType,
        string deploymentOrAgentId,
        CancellationToken cancellationToken = default)
        => CreateChatClientAsync(clientType, deploymentOrAgentId, disableProviderRetry: false, cancellationToken);

    /// <inheritdoc />
    public Task<IChatClient> GetChatClientWithoutProviderRetryAsync(
        AIAgentFrameworkClientType clientType,
        string deploymentOrAgentId,
        CancellationToken cancellationToken = default)
        => CreateChatClientAsync(clientType, deploymentOrAgentId, disableProviderRetry: true, cancellationToken);

    /// <summary>
    /// Creates a chat client for the given provider, optionally suppressing the SDK's own retry
    /// policy.
    /// </summary>
    /// <remarks>
    /// Echo ignores <paramref name="disableProviderRetry"/> because it sends nothing to retry.
    /// PersistentAgents honours it by delegating to the Azure OpenAI path, which does.
    /// </remarks>
    private async Task<IChatClient> CreateChatClientAsync(
        AIAgentFrameworkClientType clientType,
        string deploymentOrAgentId,
        bool disableProviderRetry,
        CancellationToken cancellationToken)
    {
        var client = clientType switch
        {
            AIAgentFrameworkClientType.AzureOpenAI => await GetAzureOpenAIChatClientAsync(deploymentOrAgentId, disableProviderRetry, cancellationToken),
            AIAgentFrameworkClientType.OpenAI => await GetOpenAIChatClientAsync(deploymentOrAgentId, disableProviderRetry, cancellationToken),
            AIAgentFrameworkClientType.AzureAIInference => await GetAzureAIInferenceChatClientAsync(deploymentOrAgentId, disableProviderRetry, cancellationToken),
            AIAgentFrameworkClientType.PersistentAgents => await GetPersistentAgentChatClientAsync(deploymentOrAgentId, disableProviderRetry, cancellationToken),
            AIAgentFrameworkClientType.Anthropic => GetAnthropicChatClient(deploymentOrAgentId, disableProviderRetry),
            AIAgentFrameworkClientType.AnthropicDirect => await GetAnthropicDirectChatClientAsync(deploymentOrAgentId, disableProviderRetry, cancellationToken),
            AIAgentFrameworkClientType.FoundryResponses => throw new InvalidOperationException(
                "ClientType 'FoundryResponses' does not expose an IChatClient — it produces an AIAgent. " +
                "Build it through AgentFactory (which uses IFoundryAgentProvider), not IChatClientFactory.GetChatClientAsync."),
            AIAgentFrameworkClientType.FoundryDirectResponses => await GetFoundryDirectResponsesChatClientAsync(deploymentOrAgentId, disableProviderRetry, cancellationToken),
            AIAgentFrameworkClientType.Echo => new EchoChatClient(),
            _ => throw new ArgumentException($"Unsupported AI framework client type: {clientType}", nameof(clientType))
        };

        // These two remove the cache marker themselves, because they can use it first. Every other type, including
        // any new one, has it removed here.
        return clientType is AIAgentFrameworkClientType.AnthropicDirect or AIAgentFrameworkClientType.OpenAI
            ? client
            : new CacheMarkerRemovingChatClient(client);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Iterates <see cref="Enum.GetValues{TEnum}"/> rather than a hand-typed list of members —
    /// this repo's own CLAUDE.md records the mirrored-list failure shape (a new enum member added
    /// without updating every hand-maintained "all values" list) as a defect that has landed
    /// repeatedly. Enumerating the enum directly means a future member is included automatically.
    /// </remarks>
    public IReadOnlyDictionary<AIAgentFrameworkClientType, bool> GetAvailableProviders()
    {
        return Enum.GetValues<AIAgentFrameworkClientType>()
            .ToDictionary(clientType => clientType, IsAvailable);
    }

    /// <inheritdoc />
    public async Task<string> CreatePersistentAgentAsync(
        string model,
        string name,
        string? instructions = null,
        string? description = null,
        CancellationToken cancellationToken = default)
    {
        if (_adminClient is null)
        {
            throw new InvalidOperationException(
                "PersistentAgentsAdministrationClient is not configured. " +
                "Set AppConfig.AI.AIFoundry.ProjectEndpoint and ensure credentials are valid.");
        }

        _logger?.LogInformation("Creating persistent agent {AgentName} with model {Model}", name, model);

        var agentResponse = await _adminClient.CreateAgentAsync(
            model, name, description: description, instructions: CacheMarkerRemovingChatClient.RemoveMarker(instructions),
            cancellationToken: cancellationToken);

        var agentId = agentResponse.Value.Id;

        _logger?.LogInformation("Persistent agent created: {AgentId} ({AgentName})", agentId, name);

        return agentId;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _clientCache.Dispose();
        _cacheLock.Dispose();
    }
}
