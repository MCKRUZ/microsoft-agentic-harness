using Application.AI.Common.Interfaces.Compliance;
using Domain.Common.Compliance;

namespace Application.AI.Common.Services.Compliance;

/// <summary>
/// Replaces each forwarding registration's holder with its store and collapses the registrations a host makes twice, so
/// the erasure receipt and the export each read one store once (#1004).
/// </summary>
/// <remarks>
/// <para>
/// This is the one place a holder is replaced with its store. <c>AddPersonalDataEraser</c> and
/// <c>AddPersonalDataExporter</c> return a <see cref="ForwardedPersonalDataEraser"/> or
/// <see cref="ForwardedPersonalDataExporter"/> so that a closing scope does not dispose a store it does not own. Each
/// registration builds its own holder, so holders are replaced before instances are compared. The callers also depend on
/// the store itself: they compare stores by reference, read their types, and ask whether one is an
/// <see cref="IPersonalDataScrubber"/>. Given a holder, they would skip the scrub without an error. Anything that reads
/// every registered eraser or exporter must therefore get them from here.
/// </para>
/// <para>
/// A substrate composed twice registers every forwarding registration twice, and each resolves to the same store instance.
/// Read twice, that store would appear twice: two sections of the same records in a person's copy, two receipt lines with
/// the second reading "erased 0". One instance is one store, so instances are compared by reference, never by
/// <see cref="object.Equals(object)"/>, which a store's own type could override to make two stores look like one.
/// </para>
/// <para>
/// A <see cref="NonErasableStore"/> is the exception: <c>AddPersonalDataEraser</c> builds a new stand-in on every
/// resolution, so two registrations of one store that cannot erase are two instances. A stand-in carries only its store's
/// type name and the stage it holds. Erasure collapses stand-ins when both match: one replacement type standing in at two
/// stages (behind a run store and a plan store) stays two, so the stage after each is still held back. The export has no
/// stages, so it collapses them by name, and such a type is one line of the copy's manifest.
/// </para>
/// </remarks>
internal static class PersonalDataRegistrations
{
    /// <summary>
    /// The erasers, each store once: a forwarded registration that resolved to nothing is dropped, a holder is replaced
    /// with its store, the same instance registered twice is kept once, and stand-ins for one store that cannot erase are
    /// kept once.
    /// </summary>
    /// <param name="erasers">The erasers as the container resolved them, in registration order.</param>
    /// <param name="keepEachStage">
    /// Whether stand-ins with one name at different stages stay apart: erasure needs each stage held back, an export,
    /// which has no stages, lists the store once.
    /// </param>
    /// <returns>The distinct erasers, in the order each first appeared.</returns>
    public static IReadOnlyList<IPersonalDataEraser> DistinctErasers(
        IEnumerable<IPersonalDataEraser?> erasers, bool keepEachStage = true) =>
        erasers.OfType<IPersonalDataEraser>()
            .Select(e => e is ForwardedPersonalDataEraser forwarded ? forwarded.Store : e)
            .DistinctBy(e => e is NonErasableStore standIn
                    ? (standIn.ErasureStoreName, keepEachStage ? standIn.ErasureStage : ErasureStage.BeforeConversations)
                    : (object)e,
                StandInOrInstance.Instance)
            .ToList();

    /// <summary>
    /// The exporters, each store once: a forwarded registration that resolved to nothing is dropped, a holder is replaced
    /// with its store, and the same instance registered twice is kept once.
    /// </summary>
    /// <param name="exporters">The exporters as the container resolved them, in registration order.</param>
    /// <returns>The distinct exporters, in the order each first appeared.</returns>
    public static IReadOnlyList<IPersonalDataExporter> DistinctExporters(IEnumerable<IPersonalDataExporter?> exporters) =>
        exporters.OfType<IPersonalDataExporter>()
            .Select(e => e is ForwardedPersonalDataExporter forwarded ? forwarded.Store : e)
            .Distinct<IPersonalDataExporter>(ReferenceEqualityComparer.Instance)
            .ToList();

    /// <summary>Compares a stand-in's store name and stage by value and anything else by reference.</summary>
    private sealed class StandInOrInstance : IEqualityComparer<object>
    {
        public static readonly StandInOrInstance Instance = new();

        public new bool Equals(object? x, object? y) =>
            x is ValueTuple<string, ErasureStage> ? object.Equals(x, y) : ReferenceEquals(x, y);

        public int GetHashCode(object obj) =>
            obj is ValueTuple<string, ErasureStage> ? obj.GetHashCode() : ReferenceEqualityComparer.Instance.GetHashCode(obj);
    }
}
