using System.ClientModel;
using System.ClientModel.Primitives;
using Infrastructure.AI.Caching;
using Infrastructure.AI.Factories;
using Infrastructure.AI.Helpers;
using OpenAI;

namespace Infrastructure.AI.Clients;

/// <summary>
/// An <see cref="OpenAIClient"/> that asks Claude to cache an agent's fixed instructions, for Claude through an
/// OpenAI-compatible gateway such as OpenRouter. Harmless with providers that ignore <c>cache_control</c>.
/// </summary>
/// <remarks>
/// <para>
/// The app registers this type when <c>EnablePromptCaching</c> is on at startup. An app that replaces the
/// registered <see cref="OpenAIClient"/> and wants caching must use it too. This is the only way to add
/// <c>PromptCachingPipelinePolicy</c>, and it adds it exactly once.
/// </para>
/// <para>
/// <see cref="ChatClientFactory"/> checks for this type, not a setting, to find out whether the client it is
/// about to use has the policy. A setting would be wrong if the app replaced the client.
/// </para>
/// </remarks>
/// <param name="credential">The API key.</param>
/// <param name="endpoint">The address of an OpenAI-compatible gateway, or blank for OpenAI itself.</param>
/// <param name="disableProviderRetry">
/// When true the SDK makes no retries of its own, leaving retry to the caller.
/// </param>
public sealed class PromptCachingOpenAIClient(
    ApiKeyCredential credential, string? endpoint = null, bool disableProviderRetry = false)
    : OpenAIClient(credential, CreateOptions(endpoint, disableProviderRetry))
{
    private static OpenAIClientOptions CreateOptions(string? endpoint, bool disableProviderRetry)
    {
        var options = AgentFrameworkHelper.GetOpenAIClientOptions(
            endpoint, disableProviderRetry: disableProviderRetry);
        options.AddPolicy(new PromptCachingPipelinePolicy(), PipelinePosition.PerCall);
        return options;
    }
}
