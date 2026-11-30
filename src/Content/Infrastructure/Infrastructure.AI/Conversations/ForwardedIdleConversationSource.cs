using Application.AI.Common.Interfaces.Compliance;
using Application.AI.Common.Models.Conversations;

namespace Infrastructure.AI.Conversations;

/// <summary>
/// Holds the conversation store the <see cref="IIdleConversationSource"/> registration forwards to, so the scope that
/// resolves the registration does not take ownership of that store.
/// </summary>
/// <remarks>
/// The container disposes whatever a scoped factory returns when the scope closes, even an instance a singleton
/// registration owns. The conversation store is a singleton, so returning a disposable one directly would let the first
/// retention sweep to finish dispose it for the whole process. This holder is what the scope owns instead, so it must
/// never implement <see cref="IDisposable"/> or <see cref="IAsyncDisposable"/>. Its consumer only calls the members below
/// and never compares sources by reference, so nothing needs to unwrap it.
/// </remarks>
/// <param name="store">The conversation store as the container resolved it, which this holder does not own.</param>
internal sealed class ForwardedIdleConversationSource(IIdleConversationSource store) : IIdleConversationSource
{
    /// <inheritdoc />
    public Task<IReadOnlyList<IdleConversation>> ListIdleAsync(
        DateTimeOffset lastActivityBefore, int limit, CancellationToken cancellationToken) =>
        store.ListIdleAsync(lastActivityBefore, limit, cancellationToken);

    /// <inheritdoc />
    public Task<bool> IsIdleAsync(
        string conversationId, DateTimeOffset lastActivityBefore, CancellationToken cancellationToken) =>
        store.IsIdleAsync(conversationId, lastActivityBefore, cancellationToken);

    /// <inheritdoc />
    public Task<bool> DeleteIfIdleAsync(
        string conversationId, string ownerId, DateTimeOffset lastActivityBefore, CancellationToken cancellationToken) =>
        store.DeleteIfIdleAsync(conversationId, ownerId, lastActivityBefore, cancellationToken);
}
