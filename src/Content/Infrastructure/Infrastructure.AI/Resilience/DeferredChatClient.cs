using System.Runtime.CompilerServices;
using Application.AI.Common.Interfaces.Resilience;
using Microsoft.Extensions.AI;

namespace Infrastructure.AI.Resilience;

/// <summary>
/// Stands in for a fallback chain member whose client could not be created with the chain. Each call tries to
/// create it again until that works. After that, every call uses the created client.
/// </summary>
/// <remarks>
/// Creation happens inside the call, so an expected error goes through the member's own Polly pipelines and the
/// chain's normal rules, as an error from the provider would. An unexpected one is thrown as an
/// <see cref="UnexpectedProviderSetupException"/>, which stops the chain.
/// </remarks>
internal sealed class DeferredChatClient : IChatClient
{
    private readonly Func<Task<IChatClient>> _createClient;
    private readonly IProviderErrorClassifier _errorClassifier;
    private readonly SharedBuild<IChatClient> _sharedClient;

    // Makes storing a new client and disposing atomic, so a client that is created during Dispose is not leaked.
    private readonly Lock _lock = new();
    private volatile IChatClient? _client;
    private volatile bool _disposed;

    /// <summary>Creates a stand-in. It does not call <paramref name="createClient"/>.</summary>
    /// <param name="createClient">Creates the member's client.</param>
    /// <param name="errorClassifier">Decides which creation errors are unexpected.</param>
    public DeferredChatClient(Func<Task<IChatClient>> createClient, IProviderErrorClassifier errorClassifier)
    {
        _createClient = createClient;
        _errorClassifier = errorClassifier;
        _sharedClient = new SharedBuild<IChatClient>(CreateClientAsync);
    }

    /// <inheritdoc />
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var client = await GetClientAsync(cancellationToken);

        return await client.GetResponseAsync(messages, options, cancellationToken);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // The stream's Polly pipeline covers only the first step, so the client must be created in that step.
        var client = await GetClientAsync(cancellationToken);

        await foreach (var update in client.GetStreamingResponseAsync(messages, options, cancellationToken))
            yield return update;
    }

    /// <inheritdoc />
    /// <remarks>Never creates the client. Until it exists, only this object itself can be returned.</remarks>
    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this)
            ? this
            : _client?.GetService(serviceType, serviceKey);

    /// <inheritdoc />
    public void Dispose()
    {
        IChatClient? client;

        lock (_lock)
        {
            if (_disposed)
                return;

            _disposed = true;
            client = _client;
        }

        client?.Dispose();
    }

    private Task<IChatClient> GetClientAsync(CancellationToken cancellationToken)
    {
        // The shared build keeps a created client, so it cannot refuse calls made after Dispose.
        ObjectDisposedException.ThrowIf(_disposed, this);

        return _sharedClient.GetAsync(cancellationToken);
    }

    private async Task<IChatClient> CreateClientAsync()
    {
        // Dispose may have run since GetClientAsync checked.
        ObjectDisposedException.ThrowIf(_disposed, this);

        IChatClient client;
        try
        {
            client = await _createClient();
        }
        catch (Exception ex) when (UnexpectedProviderSetupException.IsUnexpected(_errorClassifier, ex))
        {
            throw new UnexpectedProviderSetupException(ex);
        }

        lock (_lock)
        {
            if (!_disposed)
            {
                _client = client;
                return client;
            }
        }

        client.Dispose();
        throw new ObjectDisposedException(GetType().FullName);
    }
}
