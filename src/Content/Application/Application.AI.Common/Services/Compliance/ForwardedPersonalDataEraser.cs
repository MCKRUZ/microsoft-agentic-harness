using Application.AI.Common.Interfaces.Compliance;
using Domain.Common.Compliance;

namespace Application.AI.Common.Services.Compliance;

/// <summary>
/// Holds the store an <c>AddPersonalDataEraser</c> registration forwards to, so the scope that resolves the registration
/// does not take ownership of that store.
/// </summary>
/// <remarks>
/// <para>
/// The container disposes whatever a scoped factory returns when the scope closes, even an instance a singleton
/// registration owns. Returning the store itself would let the first scope to close dispose it for the whole process.
/// This holder is what the scope owns instead. It must never implement <see cref="IDisposable"/> or
/// <see cref="IAsyncDisposable"/>; disposing the store is left to the store's own registration.
/// </para>
/// <para>
/// <see cref="PersonalDataRegistrations.DistinctErasers"/> replaces it with <see cref="Store"/>, because its callers
/// compare stores by reference and ask whether one is also an <see cref="IPersonalDataScrubber"/>, which this holder is
/// not. Code that resolves <see cref="IPersonalDataEraser"/> itself gets the store's own answers.
/// </para>
/// </remarks>
/// <param name="store">The store as the container resolved it.</param>
internal sealed class ForwardedPersonalDataEraser(IPersonalDataEraser store) : IPersonalDataEraser
{
    /// <summary>The store itself, which this holder does not own.</summary>
    public IPersonalDataEraser Store { get; } = store;

    /// <inheritdoc />
    public string ErasureStoreName => Store.ErasureStoreName;

    /// <inheritdoc />
    public ErasureStage ErasureStage => Store.ErasureStage;

    /// <inheritdoc />
    public ErasureReach ErasureReach => Store.ErasureReach;

    /// <inheritdoc />
    public Task<int> EraseSubjectAsync(ErasureSubject subject, CancellationToken cancellationToken) =>
        Store.EraseSubjectAsync(subject, cancellationToken);
}
