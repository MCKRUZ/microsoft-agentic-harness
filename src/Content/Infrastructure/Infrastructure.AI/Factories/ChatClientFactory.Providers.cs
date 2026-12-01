using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Anthropic;
using Anthropic.Core;
using Application.AI.Common.Exceptions;
using Azure.AI.Agents.Persistent;
using Azure.AI.Inference;
using Domain.Common.Config;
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

public sealed partial class ChatClientFactory
{
    /// <summary>
    /// The output limit for a Claude request that does not set one. Claude requires a limit, and the SDK's own
    /// default of 1024 cuts ordinary agent replies short without an error.
    /// </summary>
    private const int DefaultAnthropicMaxOutputTokens = 4096;

    private const string ApiKeySetting = "AppConfig:AI:AgentFramework:ApiKey";

    private const string EndpointSetting = "AppConfig:AI:AgentFramework:Endpoint";

    private const string UnusableClaudeKeyMessage =
        $"The Claude API key contains an unsupported character. Check {ApiKeySetting}.";

    private const string UnusableFoundryClaudeAddressMessage =
        "The Azure Foundry address for Claude must be a full https address (http is allowed only for this " +
        "machine), without a user name, password, query string or fragment. " +
        $"Check {EndpointSetting}.";

    private const string ClaudeCustomHeadersMessage =
        $"Claude calls are blocked because {ClaudeCustomHeaders.Setting} was set when this app checked it. The " +
        "Claude SDK can add its headers to every request until the app stops, and one can be another login. " +
        "Remove it from this app's environment if it is still there, then restart the app.";

    private readonly ConcurrentDictionary<string, byte> _warnedAnthropicSettings = new();

    private Task<IChatClient> GetAzureOpenAIChatClientAsync(
        string deploymentName, bool disableProviderRetry, CancellationToken cancellationToken)
    {
        var client = _serviceProvider.GetKeyedService<OpenAIClient>(
                disableProviderRetry
                    ? AgentFrameworkHelper.AzureOpenAINoRetryClientKey
                    : AgentFrameworkHelper.AzureOpenAIClientKey)
            ?? throw new AiProviderNotConfiguredException(
                "Azure OpenAI is not configured. Set AppConfig:AI:AgentFramework:Endpoint and ApiKey, " +
                "and ensure ClientType matches your deployment.");

        return Task.FromResult(client.GetChatClient(deploymentName).AsIChatClient());
    }

    /// <summary>
    /// Resolves the shared SDK client for a provider, or the keyed variant whose own retry policy
    /// is disabled, when the caller is supplying its own retry layer.
    /// </summary>
    private T? ResolveSdkClient<T>(bool disableProviderRetry) where T : class
        => disableProviderRetry
            ? _serviceProvider.GetKeyedService<T>(AgentFrameworkHelper.NoProviderRetryClientKey)
            : _serviceProvider.GetService<T>();

    /// <summary>
    /// Builds the client cache key. The retry-disabled variant is a distinct client and must not
    /// share an entry with the retrying one, or whichever was created first would serve both.
    /// </summary>
    private static string CacheKey(string prefix, string id, bool disableProviderRetry)
        => disableProviderRetry ? $"{prefix}_noretry_{id}" : $"{prefix}_{id}";

    /// <summary>
    /// Returns the cached <see cref="IChatClient"/> for <paramref name="cacheKey"/>, or builds one
    /// via <paramref name="factory"/> under the shared cache lock (double-checked: once before
    /// acquiring the lock, once after) and stores it with the given sliding expiration.
    /// </summary>
    /// <remarks>
    /// Every cached provider in this file shares this single-flight construction pattern, so a
    /// future fix to eviction or exception-safety behavior lands once instead of needing to be
    /// hand-copied across each provider's near-identical block — this repo's own CLAUDE.md
    /// documents exactly that "fix landed once, sibling copy missed it" failure shape as a
    /// recurring defect.
    /// </remarks>
    private async Task<IChatClient> GetOrCreateCachedClientAsync(
        string cacheKey,
        TimeSpan slidingExpiration,
        Func<CancellationToken, Task<IChatClient>> factory,
        CancellationToken cancellationToken)
    {
        if (_clientCache.TryGetValue(cacheKey, out IChatClient? cached) && cached is not null)
            return cached;

        await _cacheLock.WaitAsync(cancellationToken);
        try
        {
            if (_clientCache.TryGetValue(cacheKey, out cached) && cached is not null)
                return cached;

            var chatClient = await factory(cancellationToken);

            _clientCache.Set(cacheKey, chatClient, new MemoryCacheEntryOptions
            {
                SlidingExpiration = slidingExpiration,
                Size = 1
            });

            return chatClient;
        }
        finally
        {
            _cacheLock.Release();
        }
    }

    /// <summary>
    /// Normalizes an Azure AI Inference endpoint URI. For Azure AI Foundry multi-model resources
    /// (<c>*.services.ai.azure.com</c>) with no path, appends <c>/models</c> so the chat completions
    /// path resolves correctly (<c>{endpoint}/chat/completions</c>).
    /// All other endpoints are returned unchanged.
    /// </summary>
    public static Uri NormalizeAzureAIInferenceEndpoint(Uri endpoint)
    {
        if (!endpoint.Host.EndsWith(".services.ai.azure.com", StringComparison.OrdinalIgnoreCase))
            return endpoint;

        var path = endpoint.AbsolutePath.TrimEnd('/');
        if (!string.IsNullOrEmpty(path) && path != "/")
            return endpoint;

        return new UriBuilder(endpoint) { Path = "/models" }.Uri;
    }

    /// <summary>
    /// Creates an <see cref="IChatClient"/> for Azure AI Foundry model deployments (Claude, Mistral, etc.)
    /// using <see cref="ChatCompletionsClient"/> from the Azure.AI.Inference SDK. This client sends
    /// <c>api-key</c> in the request header, which is required by Azure AI Foundry. Using
    /// <see cref="OpenAI.OpenAIClient"/> here would send <c>Authorization: Bearer</c> and result in a 401.
    /// </summary>
    private Task<IChatClient> GetAzureAIInferenceChatClientAsync(
        string deploymentName, bool disableProviderRetry, CancellationToken cancellationToken)
    {
        var cacheKey = CacheKey("inference", deploymentName, disableProviderRetry);

        return GetOrCreateCachedClientAsync(cacheKey, TimeSpan.FromHours(1), _ =>
        {
            var config = _appConfig.CurrentValue.AI.AgentFramework;
            if (string.IsNullOrWhiteSpace(config.Endpoint) || string.IsNullOrWhiteSpace(config.ApiKey))
            {
                throw new AiProviderNotConfiguredException(
                    "Azure AI Inference is not configured. " +
                    "Set AppConfig:AI:AgentFramework:Endpoint and ApiKey.");
            }

            if (!Uri.TryCreate(config.Endpoint, UriKind.Absolute, out var endpointUri))
            {
                throw new AiProviderNotConfiguredException(
                    $"Invalid Azure AI Inference endpoint: it must be a full address. Check {EndpointSetting}.");
            }

            endpointUri = NormalizeAzureAIInferenceEndpoint(endpointUri);

            _logger?.LogInformation(
                "Creating Azure AI Inference client for deployment {Deployment} at {Endpoint}",
                deploymentName, endpointUri);

            var client = new ChatCompletionsClient(
                endpointUri,
                new Azure.AzureKeyCredential(config.ApiKey),
                AgentFrameworkHelper.GetAzureAIInferenceClientOptions(disableProviderRetry));

            return Task.FromResult<IChatClient>(client.AsIChatClient(deploymentName));
        }, cancellationToken);
    }

    /// <summary>
    /// Creates an <see cref="IChatClient"/> for the Azure AI Foundry Responses API called directly
    /// against the bare resource endpoint, bypassing <c>AIProjectClient</c>'s Project-scoped
    /// routing (issue #382: Project-scoped routing measured ~15x higher per-call latency for the
    /// identical model/tenant/credential).
    /// </summary>
    private Task<IChatClient> GetFoundryDirectResponsesChatClientAsync(
        string deploymentName, bool disableProviderRetry, CancellationToken cancellationToken)
    {
        var key = disableProviderRetry
            ? AgentFrameworkHelper.FoundryDirectResponsesNoRetryClientKey
            : AgentFrameworkHelper.FoundryDirectResponsesClientKey;

        var client = _serviceProvider.GetKeyedService<ResponsesClient>(key)
            ?? throw new AiProviderNotConfiguredException(
                "FoundryDirectResponses is not configured. Set AppConfig:AI:AIFoundry:ResourceEndpoint " +
                "and AppConfig:AI:AIFoundry:Entra.");

        return Task.FromResult(client.AsIChatClient(deploymentName));
    }

    private Task<IChatClient> GetOpenAIChatClientAsync(
        string deploymentName, bool disableProviderRetry, CancellationToken cancellationToken)
    {
        var client = ResolveSdkClient<OpenAIClient>(disableProviderRetry)
            ?? throw new AiProviderNotConfiguredException(
                "OpenAI is not configured. Set AppConfig:AI:AgentFramework:ApiKey.");
        var chat = client.GetChatClient(deploymentName).AsIChatClient();

        // Checks the client being used, because an app can replace it. Only this type uses the cache marker and
        // then removes it.
        return Task.FromResult(
            client is PromptCachingOpenAIClient ? chat : new CacheMarkerRemovingChatClient(chat));
    }

    /// <summary>
    /// Resolves a persistent agent by ID, extracts its model, and returns an Azure OpenAI
    /// <see cref="IChatClient"/> for that model. The agent's instructions and tools are
    /// applied by the <see cref="Application.AI.Common.Factories.AgentFactory"/> pipeline, not by the chat client.
    /// </summary>
    private Task<IChatClient> GetPersistentAgentChatClientAsync(
        string agentId, bool disableProviderRetry, CancellationToken cancellationToken)
    {
        if (_adminClient is null)
        {
            throw new AiProviderNotConfiguredException(
                "PersistentAgents is not configured. " +
                "Set AppConfig:AI:AIFoundry:ProjectEndpoint and ensure credentials are valid.");
        }

        // Resolves to an Azure OpenAI client, which does retry internally — so the two variants
        // are genuinely different clients and need separate cache entries.
        var cacheKey = CacheKey("persistent_agent", agentId, disableProviderRetry);

        return GetOrCreateCachedClientAsync(cacheKey, TimeSpan.FromMinutes(30), async ct =>
        {
            _logger?.LogInformation("Resolving persistent agent {AgentId} from AI Foundry", agentId);

            var agentResponse = await _adminClient.GetAgentAsync(agentId, ct);
            var agent = agentResponse.Value;

            _logger?.LogInformation(
                "Persistent agent {AgentId} resolved: model={Model}, name={Name}",
                agentId, agent.Model, agent.Name);

            // Use the agent's model via Azure OpenAI — AI Foundry agents run on AOAI
            return await GetAzureOpenAIChatClientAsync(agent.Model, disableProviderRetry, ct);
        }, cancellationToken);
    }

    /// <summary>
    /// Creates an <see cref="IChatClient"/> for Claude models deployed via Azure AI Foundry.
    /// Claude does not support the OpenAI-compatible <c>/models/chat/completions</c> endpoint —
    /// instead this method targets the native Anthropic Messages API at <c>/anthropic/v1/messages</c>
    /// under the configured Foundry resource endpoint.
    /// </summary>
    /// <remarks>
    /// Foundry takes the key as <c>x-api-key</c>, not Azure APIM's <c>api-key</c>, but the SDK sends its own
    /// key setting as a Bearer token, so the key goes in as a header.
    /// Both of the SDK's credentials are set to null because leaving either unset makes the SDK read it from
    /// the environment, and a key meant for Anthropic would be sent to Azure.
    /// A missing address or key fails here. One that is set but cannot be used fails on each call instead, for
    /// the reason given on <see cref="UnusableChatClient"/>. Only a checked address is logged, because a
    /// refused one can contain a password.
    /// </remarks>
    private IChatClient GetAnthropicChatClient(string modelId, bool disableProviderRetry)
    {
        var config = _appConfig.CurrentValue.AI.AgentFramework;

        if (string.IsNullOrWhiteSpace(config.Endpoint) || string.IsNullOrWhiteSpace(config.ApiKey))
        {
            throw new AiProviderNotConfiguredException(
                "Anthropic client is not configured. " +
                "Set AppConfig:AI:AgentFramework:Endpoint and ApiKey.");
        }

        if (!TryGetFoundryClaudeAddress(config.Endpoint, out var address))
            return new UnusableChatClient(UnusableFoundryClaudeAddressMessage);

        _logger?.LogInformation(
            "Creating Anthropic client for model {Model} via Azure Foundry at {Endpoint}",
            modelId, address);

        if (!TryGetUsableClaudeKey(config.ApiKey, out var key))
            return new UnusableChatClient(UnusableClaudeKeyMessage);

        var options = CreateAnthropicOptions(address, disableProviderRetry) with
        {
            ApiKey = null,
            AuthToken = null,
            ExtraHeaders = new Dictionary<string, string> { ["x-api-key"] = key }
        };

        return new AnthropicHarnessChatClient(
            CreateAnthropicSdkClient(options, modelId), _warnedAnthropicSettings, _logger);
    }

    /// <summary>
    /// Creates an <see cref="IChatClient"/> for Claude models via <c>api.anthropic.com</c>
    /// directly — no Azure AI Foundry relay (issue #592). Unlike <see cref="GetAnthropicChatClient"/>,
    /// this client IS cached, matching the other providers in this file; the non-cached Foundry
    /// path is a pre-existing wart this method deliberately does not copy.
    /// </summary>
    private Task<IChatClient> GetAnthropicDirectChatClientAsync(
        string modelId, bool disableProviderRetry, CancellationToken cancellationToken)
    {
        var cacheKey = CacheKey("anthropic_direct", modelId, disableProviderRetry);

        return GetOrCreateCachedClientAsync(cacheKey, TimeSpan.FromHours(1), _ =>
        {
            var config = _appConfig.CurrentValue.AI.AgentFramework;
            if (string.IsNullOrWhiteSpace(config.ApiKey))
            {
                throw new AiProviderNotConfiguredException(
                    "AnthropicDirect client is not configured. Set AppConfig:AI:AgentFramework:ApiKey.");
            }

            _logger?.LogInformation(
                "Creating AnthropicDirect client for model {Model} against api.anthropic.com", modelId);

            if (!TryGetUsableClaudeKey(config.ApiKey, out var key))
                return Task.FromResult<IChatClient>(new UnusableChatClient(UnusableClaudeKeyMessage));

            // Setting the key is also what stops the SDK from looking for a credential in the environment.
            var options = CreateAnthropicOptions(AnthropicDirectBaseUrl, disableProviderRetry) with
            {
                ApiKey = key
            };

            // Caching goes inside: it marks the end of the single system prompt the outer client builds.
            return Task.FromResult<IChatClient>(new AnthropicHarnessChatClient(
                new AnthropicPromptCachingChatClient(CreateAnthropicSdkClient(options, modelId), _appConfig),
                _warnedAnthropicSettings,
                _logger));
        }, cancellationToken);
    }

    /// <summary>
    /// Trims the key, and returns false if it contains a character neither Claude client type should send.
    /// </summary>
    /// <remarks>
    /// Keys loaded from a file often end in a line break. Left to the SDK, a key .NET cannot parse as a Bearer
    /// value appears in full in the error, which callers log. The SDK does not check the <c>x-api-key</c>
    /// header, and a line break in it can leave the call waiting for a reply until it times out. Both client
    /// types use the stricter Bearer rule.
    /// </remarks>
    private static bool TryGetUsableClaudeKey(string apiKey, out string key)
    {
        key = apiKey.Trim();

        return key.All(c => c is > ' ' and <= '~') && AuthenticationHeaderValue.TryParse($"Bearer {key}", out _);
    }

    /// <summary>
    /// Builds the address Claude is called at under a Foundry endpoint, and returns false if the endpoint is
    /// malformed or not safe to send the key and prompt to.
    /// </summary>
    /// <remarks>
    /// Plain http can be read on the way, so it is allowed only when it stays on this machine. User info, a
    /// query string and a fragment have no use here and can contain a password.
    /// The result is built from the parsed address that was checked, not from the setting's text, so a part that
    /// was refused cannot come back. That also drops an <c>@</c> with nothing before it.
    /// </remarks>
    private static bool TryGetFoundryClaudeAddress(string endpoint, out string address)
    {
        address = string.Empty;

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
            return false;

        var isEncryptedOrLocal =
            uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && IsThisMachine(uri));

        if (!isEncryptedOrLocal || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            return false;

        address = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)
            .TrimEnd('/') + "/anthropic";

        // .NET accepts some hosts, then rewrites them into ones it cannot read again.
        return Uri.TryCreate(address, UriKind.Absolute, out _);
    }

    /// <summary>
    /// <see cref="Uri.IsLoopback"/> also accepts old-style addresses such as <c>[::127.0.0.1]</c>, which are sent
    /// out over the network, so an IP address must pass <see cref="IPAddress.IsLoopback"/> too.
    /// </summary>
    private static bool IsThisMachine(Uri uri) =>
        uri.IsLoopback && (!IPAddress.TryParse(uri.DnsSafeHost, out var ip) || IPAddress.IsLoopback(ip));

    /// <summary>
    /// The SDK settings both Claude client types share. The caller adds the credential.
    /// </summary>
    /// <remarks>
    /// Every value is explicit because the SDK's own choice is wrong here, or comes from the environment:
    /// <list type="bullet">
    ///   <item>The SDK's own connection follows redirects, which carry the <c>x-api-key</c> header and can
    ///   carry the prompt to another address, so it is replaced with one that does not. The replacement keeps
    ///   the SDK's other choices, except that plain http, which is allowed only on this machine, never uses a
    ///   proxy that could read it. It has no time limit of its own, because .NET's default of 100 seconds would
    ///   end a call before the SDK's timeout does. It also accepts gzip replies.</item>
    ///   <item>An unset base address comes from <c>ANTHROPIC_BASE_URL</c>.</item>
    ///   <item>An unset timeout depends on the output limit: as little as 30 seconds without streaming, however
    ///   long the model thinks.</item>
    ///   <item>Unset telemetry writes the SDK's own traces, and an environment variable can add message text
    ///   to them.</item>
    /// </list>
    /// Before a retry, the SDK waits as long as the server asks. <see cref="ClaudeRetryWaitLimitHandler"/> limits
    /// that wait. It is left out when the SDK's retries are off, because a fallback chain has its own retry rules.
    /// </remarks>
    private ClientOptions CreateAnthropicOptions(string baseUrl, bool disableProviderRetry)
    {
        HttpMessageHandler handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = new Uri(baseUrl).Scheme == Uri.UriSchemeHttps,
            AutomaticDecompression = DecompressionMethods.GZip
        };

        if (!disableProviderRetry)
            handler = new ClaudeRetryWaitLimitHandler(handler, _logger);

        return new ClientOptions
        {
            BaseUrl = baseUrl,
            MaxRetries = disableProviderRetry ? 0 : ClientOptions.DefaultMaxRetries,
            Timeout = ClientOptions.DefaultTimeout,
            OpenTelemetry = false,
            HttpClient = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            }
        };
    }

    /// <summary>
    /// Creates the SDK client for both Claude client types, or an <see cref="UnusableChatClient"/> when
    /// <see cref="ClaudeCustomHeaders"/> blocks Claude calls. Every SDK client must be created here, so that none
    /// skips that check.
    /// </summary>
    private static IChatClient CreateAnthropicSdkClient(ClientOptions options, string modelId) =>
        ClaudeCustomHeaders.BlockCalls
            ? new UnusableChatClient(ClaudeCustomHeadersMessage)
            : new AnthropicClient(options).AsIChatClient(modelId, DefaultAnthropicMaxOutputTokens);
}
