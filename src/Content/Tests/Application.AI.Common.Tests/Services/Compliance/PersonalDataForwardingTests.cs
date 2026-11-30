using System.Text.Json;
using Application.AI.Common.Extensions;
using Application.AI.Common.Interfaces.Compliance;
using Application.AI.Common.Services.Compliance;
using Domain.Common.Compliance;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Application.AI.Common.Tests.Services.Compliance;

/// <summary>
/// <c>AddPersonalDataEraser</c> and <c>AddPersonalDataExporter</c> forward to a store without handing the scope that
/// store, and what reaches the coordinators is still the store itself.
/// </summary>
/// <remarks>
/// The composition tests check the stores a host has by default. These use a store of their own, so they hold for any
/// store a deployer registers through the helpers, including one that is disposable where the default is not.
/// </remarks>
public sealed class PersonalDataForwardingTests
{
    private interface IStore;

    private class Store : IStore, IPersonalDataEraser, IPersonalDataExporter, IPersonalDataScrubber
    {
        public int Disposals { get; protected set; }

        public string ErasureStoreName => "erased store";

        public ErasureStage ErasureStage => ErasureStage.PlannedTasks;

        public ErasureReach ErasureReach => ErasureReach.NamedConversations;

        public string ExportStoreName => "exported store";

        public string? SharedStoreKey => "shared database";

        public (object Subject, CancellationToken Token)? Received { get; private set; }

        public Task<int> EraseSubjectAsync(ErasureSubject subject, CancellationToken cancellationToken)
        {
            Received = (subject, cancellationToken);
            return Task.FromResult(7);
        }

        public Task<IReadOnlyList<JsonElement>> ExportSubjectAsync(ExportSubject subject, CancellationToken cancellationToken)
        {
            Received = (subject, cancellationToken);
            return Task.FromResult<IReadOnlyList<JsonElement>>([JsonSerializer.SerializeToElement("record")]);
        }

        public Task ScrubAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class DisposableStore : Store, IDisposable
    {
        public void Dispose() => Disposals++;
    }

    private sealed class AsyncDisposableStore : Store, IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.CompletedTask;
        }
    }

    public static TheoryData<Type> DisposableStores() => [typeof(DisposableStore), typeof(AsyncDisposableStore)];

    private static ServiceProvider Provide(Type storeType, ServiceLifetime lifetime = ServiceLifetime.Singleton)
    {
        // Registered before the store, as the conversation store's are: the helpers must not depend on the order.
        IServiceCollection services = new ServiceCollection();
        services.AddPersonalDataEraser<IStore>();
        services.AddPersonalDataExporter<IStore>();
        services.Add(new ServiceDescriptor(typeof(IStore), storeType, lifetime));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Theory]
    [MemberData(nameof(DisposableStores))]
    public async Task AddPersonalDataEraser_ScopeThatResolvedASingletonStoreCloses_StoreIsNotDisposed(Type storeType)
    {
        await using var provider = Provide(storeType);

        await using (var scope = provider.CreateAsyncScope())
            scope.ServiceProvider.GetServices<IPersonalDataEraser>().Should().ContainSingle();

        ((Store)provider.GetRequiredService<IStore>()).Disposals.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(DisposableStores))]
    public async Task AddPersonalDataExporter_ScopeThatResolvedASingletonStoreCloses_StoreIsNotDisposed(Type storeType)
    {
        await using var provider = Provide(storeType);

        await using (var scope = provider.CreateAsyncScope())
            scope.ServiceProvider.GetServices<IPersonalDataExporter>().Should().ContainSingle();

        ((Store)provider.GetRequiredService<IStore>()).Disposals.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(DisposableStores))]
    public async Task Forwarding_SingletonStore_IsDisposedOnceWithTheHost(Type storeType)
    {
        // The other direction: the store still belongs to the host, which must dispose it.
        Store store;
        await using (var provider = Provide(storeType))
        {
            store = (Store)provider.GetRequiredService<IStore>();
            await using var scope = provider.CreateAsyncScope();
            _ = scope.ServiceProvider.GetServices<IPersonalDataEraser>().ToList();
            _ = scope.ServiceProvider.GetServices<IPersonalDataExporter>().ToList();
        }

        store.Disposals.Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(DisposableStores))]
    public async Task Forwarding_ScopedStore_IsDisposedOnceWithItsOwnScope(Type storeType)
    {
        await using var provider = Provide(storeType, ServiceLifetime.Scoped);
        Store store;
        await using (var scope = provider.CreateAsyncScope())
        {
            store = (Store)scope.ServiceProvider.GetRequiredService<IStore>();
            _ = scope.ServiceProvider.GetServices<IPersonalDataEraser>().ToList();
            _ = scope.ServiceProvider.GetServices<IPersonalDataExporter>().ToList();
            store.Disposals.Should().Be(0);
        }

        store.Disposals.Should().Be(1);
    }

    [Fact]
    public void Distinct_ForwardedStore_YieldsTheStoreItself()
    {
        // The coordinators compare stores by reference and ask whether one is also an IPersonalDataScrubber. Given
        // anything but the store, the scrub would be skipped and the store would look like one nobody exported.
        using var provider = Provide(typeof(Store));
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IStore>();

        var erasers = PersonalDataRegistrations.DistinctErasers(scope.ServiceProvider.GetServices<IPersonalDataEraser>());
        var exporters = PersonalDataRegistrations.DistinctExporters(scope.ServiceProvider.GetServices<IPersonalDataExporter>());

        erasers.Should().ContainSingle().Which.Should().BeSameAs(store).And.BeAssignableTo<IPersonalDataScrubber>();
        exporters.Should().ContainSingle().Which.Should().BeSameAs(store);
    }

    [Fact]
    public void Distinct_StoreForwardedAndRegisteredDirectly_IsOneStore()
    {
        // Registering a store as IPersonalDataEraser directly is supported, so one store can arrive both ways.
        var store = new Store();
        var services = new ServiceCollection();
        services.AddSingleton<IStore>(store);
        services.AddPersonalDataEraser<IStore>();
        services.AddPersonalDataExporter<IStore>();
        services.AddSingleton<IPersonalDataEraser>(store);
        services.AddSingleton<IPersonalDataExporter>(store);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        PersonalDataRegistrations.DistinctErasers(scope.ServiceProvider.GetServices<IPersonalDataEraser>())
            .Should().ContainSingle().Which.Should().BeSameAs(store);
        PersonalDataRegistrations.DistinctExporters(scope.ServiceProvider.GetServices<IPersonalDataExporter>())
            .Should().ContainSingle().Which.Should().BeSameAs(store);
    }

    [Fact]
    public async Task ForwardedEraser_ResolvedDirectly_AnswersAsTheStore()
    {
        using var provider = Provide(typeof(Store));
        using var scope = provider.CreateScope();

        using var cancellation = new CancellationTokenSource();
        var subject = new ErasureSubject("owner", ["conversation"]);

        var eraser = scope.ServiceProvider.GetRequiredService<IPersonalDataEraser>();

        eraser.ErasureStoreName.Should().Be("erased store");
        eraser.ErasureStage.Should().Be(ErasureStage.PlannedTasks);
        eraser.ErasureReach.Should().Be(ErasureReach.NamedConversations);
        (await eraser.EraseSubjectAsync(subject, cancellation.Token)).Should().Be(7);
        ((Store)provider.GetRequiredService<IStore>()).Received.Should().Be(((object)subject, cancellation.Token));
    }

    [Fact]
    public async Task ForwardedExporter_ResolvedDirectly_AnswersAsTheStore()
    {
        using var provider = Provide(typeof(Store));
        using var scope = provider.CreateScope();

        using var cancellation = new CancellationTokenSource();
        var subject = new ExportSubject("owner", ["conversation"]);

        var exporter = scope.ServiceProvider.GetRequiredService<IPersonalDataExporter>();

        exporter.ExportStoreName.Should().Be("exported store");
        exporter.SharedStoreKey.Should().Be("shared database",
            "the interface has a default for this one, so a forward that leaves it out compiles and loses the store's answer");
        (await exporter.ExportSubjectAsync(subject, cancellation.Token)).Should().ContainSingle();
        ((Store)provider.GetRequiredService<IStore>()).Received.Should().Be(((object)subject, cancellation.Token));
    }

    [Theory]
    [InlineData(typeof(IPersonalDataEraser))]
    [InlineData(typeof(IPersonalDataExporter))]
    public void Forward_ImplementsEveryMember_IncludingOnesWithADefault(Type contract)
    {
        // Holds a default member added to either interface later to the same rule as SharedStoreKey.
        using var provider = Provide(typeof(Store));
        using var scope = provider.CreateScope();

        var forward = scope.ServiceProvider.GetRequiredService(contract).GetType();

        forward.GetInterfaceMap(contract).TargetMethods.Where(m => m.DeclaringType!.IsInterface)
            .Should().BeEmpty("a default left in place answers instead of the store");
    }
}
