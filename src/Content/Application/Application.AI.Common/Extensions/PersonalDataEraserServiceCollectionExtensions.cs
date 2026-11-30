using System.Reflection;
using Application.AI.Common.Interfaces.Compliance;
using Application.AI.Common.Services.Compliance;
using Domain.Common.Compliance;
using Microsoft.Extensions.DependencyInjection;

namespace Application.AI.Common.Extensions;

/// <summary>Registers a store as one step of right-to-erasure, or as a store its receipt must list (#900).</summary>
public static class PersonalDataEraserServiceCollectionExtensions
{
    /// <summary>
    /// Makes whatever is registered as <typeparamref name="TService"/> part of every erasure request.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Call it beside the store's own registration. It forwards to the service as resolved, never to a concrete type, so
    /// erasure always reaches the instance the host actually uses. Three outcomes:
    /// </para>
    /// <list type="bullet">
    /// <item><description>The store implements <see cref="IPersonalDataEraser"/>: it is erased.</description></item>
    /// <item><description>
    /// It carries <c>[PersonalDataStore]</c> but cannot erase (a deployer's replacement): a <see cref="NonErasableStore"/>
    /// stands in, so the receipt is <c>Partial</c> and names it rather than claiming the person is gone.
    /// </description></item>
    /// <item><description>It keeps nothing (a null object, with no descriptor): nothing is registered for it.</description></item>
    /// </list>
    /// <para>
    /// Scoped, so it can forward to a scoped store as well as a singleton one. The container disposes whatever a scoped
    /// factory returns when the scope closes, even an instance a singleton registration owns. The registration therefore
    /// returns a <c>ForwardedPersonalDataEraser</c>, a holder that is not disposable, which leaves disposing the
    /// store to the store's own registration. <c>PersonalDataRegistrations.DistinctErasers</c> replaces the holder
    /// with the store before anything compares stores. <c>EveryErasableStoreReachesTheCoordinatorTests</c> proves in the
    /// real composition that every store implementing <see cref="IPersonalDataEraser"/> the host resolves is one the
    /// coordinator receives.
    /// </para>
    /// <para>
    /// A store can also be registered as <see cref="IPersonalDataEraser"/> directly. A scoped factory written for that must
    /// not return an instance another registration owns, such as a singleton it resolved, or the first scope to close
    /// disposes it for every other request. Use this method to forward to one.
    /// </para>
    /// </remarks>
    /// <typeparam name="TService">The service the store is registered as.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="stageIfNotErasable">
    /// The stage a <see cref="NonErasableStore"/> stand-in takes. Only matters for a store that leads to others, the
    /// conversation and plan stores, whose stand-in must occupy <see cref="ErasureStage.Conversations"/> or
    /// <see cref="ErasureStage.PlannedTasks"/> so the stage after holds back what they lead to.
    /// </param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddPersonalDataEraser<TService>(
        this IServiceCollection services, ErasureStage stageIfNotErasable = ErasureStage.BeforeConversations)
        where TService : class
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped(sp => sp.GetService<TService>() switch
        {
            IPersonalDataEraser eraser => new ForwardedPersonalDataEraser(eraser),
            { } store when store.GetType().GetCustomAttribute<PersonalDataStoreAttribute>() is not null =>
                new NonErasableStore(store.GetType().Name, stageIfNotErasable),
            _ => (IPersonalDataEraser)null!,
        });
        return services;
    }

    /// <summary>
    /// Lists whatever is registered as <typeparamref name="TService"/> on every erasure receipt when it keeps personal data
    /// it cannot search for one person: logs, traces, the response cache, the audit trails.
    /// </summary>
    /// <remarks>
    /// Call it beside the store's own registration. The receipt line is read from the resolved instance's
    /// <c>[PersonalDataStore]</c> descriptor, so a store switched off (a null object) is not listed, and the line says how
    /// long the store keeps what it holds. <c>EveryRetainedStoreIsOnTheReceiptTests</c> proves in the real composition that
    /// every such store the host resolves is listed. A decorator registered over one of these services must carry the
    /// descriptor of what it wraps: one without it reads as switched off, and the line drops from the receipt.
    /// </remarks>
    /// <typeparam name="TService">The service the store is registered as.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="storeName">The store as the person reading the receipt would name it, for example <c>application logs</c>.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddRetainedPersonalData<TService>(this IServiceCollection services, string storeName)
        where TService : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(storeName);
        services.AddScoped(sp => new RetainedPersonalData(storeName, sp.GetService<TService>()));
        return services;
    }
}
