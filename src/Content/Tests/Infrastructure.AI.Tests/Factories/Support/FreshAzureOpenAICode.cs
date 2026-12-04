using System.ClientModel.Primitives;
using Infrastructure.AI.Helpers;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;

namespace Infrastructure.AI.Tests.Factories.Support;

/// <summary>New copies of <c>Infrastructure.AI</c> and the OpenAI SDK.</summary>
/// <remarks>
/// The SDK's default connection is shared by the whole process, and keeps the proxy it finds on its first call. A
/// test that used the usual copies could pass only because another test called first, or leave its own proxy
/// behind for every later test.
/// </remarks>
internal sealed class FreshAzureOpenAICode() : FreshCode(
    typeof(AgentFrameworkHelper).Assembly,
    typeof(OpenAIClient).Assembly,
    typeof(HttpClientPipelineTransport).Assembly,
    typeof(OpenAIClientExtensions).Assembly)
{
    /// <summary>The made-up key its clients send.</summary>
    public const string ApiKey = "made-up-azure-key";

    /// <summary>Builds this copy's real Azure OpenAI client, with the SDK's own retries off.</summary>
    /// <param name="endpoint">The resource endpoint.</param>
    public IChatClient CreateChatClient(Uri endpoint)
    {
        // Checks that the connection is a new copy too.
        _ = Find(typeof(HttpClientPipelineTransport));

        var client = Find(typeof(AgentFrameworkHelper))
            .GetMethod(
                nameof(AgentFrameworkHelper.CreateAzureOpenAIV1Client), [typeof(Uri), typeof(string), typeof(bool)])!
            .Invoke(null, [endpoint, ApiKey, true]);
        var chat = Find(typeof(OpenAIClient))
            .GetMethod(nameof(OpenAIClient.GetChatClient), [typeof(string)])!
            .Invoke(client, ["made-up-deployment"]);

        return (IChatClient)Find(typeof(OpenAIClientExtensions))
            .GetMethod(nameof(OpenAIClientExtensions.AsIChatClient), [Find(typeof(ChatClient))])!
            .Invoke(null, [chat])!;
    }
}
