using System.Text.Json;
using Application.AI.Common.Interfaces.Compliance;
using Domain.Common.Compliance;

namespace Application.AI.Common.Services.Compliance;

/// <summary>
/// Holds the store an <c>AddPersonalDataExporter</c> registration forwards to, so the scope that resolves the registration
/// does not take ownership of that store.
/// </summary>
/// <remarks>
/// <para>
/// It exists for the reason <see cref="ForwardedPersonalDataEraser"/> gives, and likewise must never be disposable.
/// <see cref="PersonalDataRegistrations.DistinctExporters"/> replaces it with <see cref="Store"/>, because the export
/// compares exporters with erasers by reference to tell which stores it already covers.
/// </para>
/// <para>
/// Every member is forwarded, including <see cref="SharedStoreKey"/>. The interface gives that one a default, so leaving
/// it out would compile and answer <see langword="null"/> in place of the store's key.
/// </para>
/// </remarks>
/// <param name="store">The store as the container resolved it.</param>
internal sealed class ForwardedPersonalDataExporter(IPersonalDataExporter store) : IPersonalDataExporter
{
    /// <summary>The store itself, which this holder does not own.</summary>
    public IPersonalDataExporter Store { get; } = store;

    /// <inheritdoc />
    public string ExportStoreName => Store.ExportStoreName;

    /// <inheritdoc />
    public string? SharedStoreKey => Store.SharedStoreKey;

    /// <inheritdoc />
    public Task<IReadOnlyList<JsonElement>> ExportSubjectAsync(ExportSubject subject, CancellationToken cancellationToken) =>
        Store.ExportSubjectAsync(subject, cancellationToken);
}
