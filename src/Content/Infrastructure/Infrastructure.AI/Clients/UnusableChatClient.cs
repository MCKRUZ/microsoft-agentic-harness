using System.Runtime.CompilerServices;
using Application.AI.Common.Exceptions;
using Microsoft.Extensions.AI;

namespace Infrastructure.AI.Clients;

/// <summary>
/// Stands in for a client whose settings cannot be used. Every call fails with <paramref name="message"/>
/// before anything is sent.
/// </summary>
/// <remarks>
/// Building this client succeeds, so a fallback chain keeps it until the process restarts, and only a call to it
/// fails. That moves the chain on to its next member. Only a build that throws is tried again.
/// </remarks>
/// <param name="message">
/// What is wrong and which setting to check. Callers log it, so it must not repeat a secret, or a setting's
/// value that could contain one.
/// </param>
internal sealed class UnusableChatClient(string message) : IChatClient
{
    /// <inheritdoc />
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        Task.FromException<ChatResponse>(CreateError());

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return await Task.FromException<ChatResponseUpdate>(CreateError());
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    /// <inheritdoc />
    public void Dispose()
    {
    }

    private AiProviderNotConfiguredException CreateError() => new(message);
}
