using System.Security.Cryptography;
using Application.AI.Common.Interfaces.Bundles;
using Application.AI.Common.Interfaces.Compliance;
using Application.AI.Common.Interfaces.Planner;
using FluentAssertions;
using Infrastructure.AI.Attestation;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Presentation.Common.Tests.Composition;

/// <summary>
/// In the real composition, closing a scope never disposes a service that outlives it.
/// </summary>
/// <remarks>
/// <para>
/// The container disposes whatever a scoped or transient factory returns when the scope closes, including an instance
/// another registration owns. A scoped registration that forwards to a singleton store therefore hands that store to the
/// scope: the first retention sweep, erasure or export to finish disposed it for the whole process, and every later call
/// failed until a restart.
/// </para>
/// <para>
/// The sweep asks the shared composition rather than a list of known stores, so a new forward there is checked without
/// anyone listing it. It cannot see what a host registers for itself, what other settings would select, an open-keyed
/// factory, or a forward that returns nothing or whose target is scoped by default. The scope tests then prove the
/// consequence through each operation that resolves every store.
/// </para>
/// </remarks>
[Collection(SqliteConnectionPoolCollection.Name)]
public sealed class ScopesNeverDisposeSharedServicesTests : IDisposable
{
    private readonly string _workingDir =
        Path.Combine(Path.GetTempPath(), "composition-scopes-" + Guid.NewGuid().ToString("N"));

    /// <inheritdoc />
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_workingDir))
            Directory.Delete(_workingDir, recursive: true);
    }

    [Fact]
    public async Task ScopedAndTransientFactories_NeverReturnAnInstanceAnotherScopeAlsoReceives()
    {
        var services = Compose();

        // The sandbox services need attestation keys, which no default configuration supplies.
        services.AddOptions<AttestationKeyOptions>().Bind(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CurrentKeyVersion"] = "v1",
                ["HmacKeys:0:Version"] = "v1",
                ["HmacKeys:0:Key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            })
            .Build());
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var first = provider.CreateAsyncScope();
        await using var second = provider.CreateAsyncScope();

        var (compared, shared, unresolved) = Sweep(services, first.ServiceProvider, second.ServiceProvider);

        // Joined, because an assertion on the list itself reports only its first entry.
        string.Join(Environment.NewLine, shared).Should().BeEmpty(
            "the first scope to close would dispose a service the rest of the process still uses; return a holder that is not disposable");
        string.Join(Environment.NewLine, unresolved).Should().BeEmpty(
            "a factory that could not run was not checked; give this composition the setting it needs");
        compared.Should().BeGreaterThanOrEqualTo(30,
            "a floor, so this cannot pass by comparing nothing: the erasers and exporters alone are over twenty");
    }

    [Theory]
    [InlineData(typeof(IConversationExpiry))]
    [InlineData(typeof(IPersonalDataErasure))]
    [InlineData(typeof(IPersonalDataExport))]
    public async Task StagedBundle_AfterAScopeThatResolvedEveryStoreCloses_IsStillUsable(Type operation)
    {
        await AssertStagedBundleSurvivesAsync(operation);
    }

    [Fact]
    public async Task StagedBundle_AfterAScopeThatResolvedItsOwnStoreCloses_IsStillUsable()
    {
        // The control: resolved as itself, the singleton belongs to the host and no scope disposes it. It passes with
        // or without the defect, which shows the scope tests above detect ownership and not an unrelated loss.
        await AssertStagedBundleSurvivesAsync(typeof(IBundleHandleStore));
    }

    [Fact]
    public async Task IdleConversationSource_DefaultComposition_Resolves()
    {
        // A missing source is valid, because a replacement store may not list idle conversations. Expiry then only logs
        // a warning, so in a running host a forward registered under the wrong type would end retention without an error.
        await using var provider = Compose()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();

        scope.ServiceProvider.GetServices<IIdleConversationSource>().Should().ContainSingle().Which.Should().NotBeNull();
    }

    [Fact]
    public async Task PlanRunTraceSource_PlanStoreReplacedByADisposableSingleton_ScopeDoesNotDisposeIt()
    {
        // The built-in plan store is scoped, so the sweep above cannot see its forward. A replacement can be a singleton.
        var replacement = new Mock<IPlanStateStore>();
        var disposable = replacement.As<IDisposable>();
        var services = Compose();
        services.AddSingleton<IPlanStateStore>(_ => replacement.Object);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        await using (var scope = provider.CreateAsyncScope())
            scope.ServiceProvider.GetRequiredService<IPlanRunTraceSource>();

        disposable.Verify(d => d.Dispose(), Times.Never);
    }

    private async Task AssertStagedBundleSurvivesAsync(Type resolvedInTheScope)
    {
        await using var provider = Compose()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var store = provider.GetRequiredService<IBundleHandleStore>();
        BundleStoreSeeds.SeedStagedBundle(provider, _workingDir, "owner", "shared");

        await using (var scope = provider.CreateAsyncScope())
            scope.ServiceProvider.GetRequiredService(resolvedInTheScope);

        (Found: store.TryGet(BundleStoreSeeds.HandleOf("shared")) is not null,
         OnDisk: Directory.Exists(BundleStoreSeeds.FolderOf(_workingDir, "shared")))
            .Should().Be((true, true), "closing a scope must not dispose the store every other request uses");
    }

    // Only a factory can return an instance it did not create. One that two scopes both receive outlives each of them,
    // so when it is disposable, whichever scope closes first tears it down. The factory is called directly, so neither
    // scope here takes ownership of what it returns.
    private static (int Compared, IReadOnlyList<string> Shared, IReadOnlyList<string> Unresolved) Sweep(
        IServiceCollection services, IServiceProvider first, IServiceProvider second)
    {
        var compared = 0;
        var shared = new List<string>();
        var unresolved = new List<string>();
        foreach (var descriptor in services.Where(d => d.Lifetime != ServiceLifetime.Singleton))
        {
            if (Factory(descriptor) is not { } create)
                continue;

            try
            {
                var fromFirst = create(first);
                var fromSecond = create(second);
                if (fromFirst is null)
                    continue;

                compared++;
                if (ReferenceEquals(fromFirst, fromSecond) && IsDefectWhenShared(descriptor, fromFirst))
                    shared.Add($"{descriptor.Lifetime} {descriptor.ServiceType.Name} -> {fromFirst.GetType().Name}");
            }
            catch (Exception ex)
            {
                unresolved.Add($"{descriptor.ServiceType.Name} ({ex.GetType().Name}: {ex.Message})");
            }
        }

        return (compared, shared, unresolved);
    }

    // A shared instance behind an interface is a defect even when today's implementation is not disposable: a deployer
    // who replaces that store with one that is gets it disposed. A concrete type cannot be replaced that way, so it
    // counts only when it is disposable itself.
    private static bool IsDefectWhenShared(ServiceDescriptor descriptor, object instance) =>
        instance is IDisposable or IAsyncDisposable || descriptor.ServiceType.IsInterface;

    private static Func<IServiceProvider, object?>? Factory(ServiceDescriptor descriptor) => descriptor switch
    {
        // An open-keyed registration has no one key to ask for; its factory takes whichever key was requested.
        { IsKeyedService: true, KeyedImplementationFactory: { } keyed } when descriptor.ServiceKey != KeyedService.AnyKey =>
            sp => keyed(sp, descriptor.ServiceKey),
        { IsKeyedService: false, ImplementationFactory: { } factory } => factory,
        _ => null,
    };

    private ServiceCollection Compose() => CompositionRootTestHost.ComposeServices(new Dictionary<string, string?>
    {
        ["AppConfig:AI:ContextManagement:ToolResultStorage:StoragePath"] = Path.Combine(_workingDir, "spills"),
    }).Services;
}
