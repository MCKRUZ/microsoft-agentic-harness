using Application.AI.Common.Interfaces.Compliance;
using Application.AI.Common.Services.Compliance;
using Microsoft.Extensions.DependencyInjection;

namespace Application.AI.Common.Extensions;

/// <summary>Registers a store as one section of every personal-data export (#902).</summary>
public static class PersonalDataExporterServiceCollectionExtensions
{
    /// <summary>
    /// Makes whatever is registered as <typeparamref name="TService"/> part of every personal-data export, when it can
    /// return one person's data.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Call it beside the store's own registration and its <c>AddPersonalDataEraser</c> call. It forwards to the service as
    /// resolved, never to a concrete type, so the export always reads the instance the host actually uses. A store that
    /// does not implement <see cref="IPersonalDataExporter"/> (a deployer's replacement, or a null object) registers
    /// nothing here; when it can hold personal data its erasure registration names it in the export's manifest instead.
    /// </para>
    /// <para>
    /// Scoped, so it can forward to a scoped store as well as a singleton one. The container disposes whatever a scoped
    /// factory returns when the scope closes, even an instance a singleton registration owns. The registration therefore
    /// returns a <c>ForwardedPersonalDataExporter</c>, a holder that is not disposable, which leaves disposing the
    /// store to the store's own registration. <c>PersonalDataRegistrations.DistinctExporters</c> replaces the holder
    /// with the store before anything compares stores. <c>EveryExportableStoreReachesTheExportTests</c> proves in the real
    /// composition that every store implementing <see cref="IPersonalDataExporter"/> the host resolves is one the export
    /// receives.
    /// </para>
    /// <para>
    /// A store can also be registered as <see cref="IPersonalDataExporter"/> directly. A scoped factory written for that
    /// must not return an instance another registration owns, such as a singleton it resolved, or the first scope to close
    /// disposes it for every other request. Use this method to forward to one.
    /// </para>
    /// </remarks>
    /// <typeparam name="TService">The service the store is registered as.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddPersonalDataExporter<TService>(this IServiceCollection services)
        where TService : class
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped(sp => sp.GetService<TService>() is IPersonalDataExporter exporter
            ? new ForwardedPersonalDataExporter(exporter)
            : (IPersonalDataExporter)null!);
        return services;
    }
}
