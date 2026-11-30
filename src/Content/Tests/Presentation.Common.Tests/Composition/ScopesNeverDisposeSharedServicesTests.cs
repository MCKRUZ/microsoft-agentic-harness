using System.Security.Cryptography;
using Application.AI.Common.Interfaces.Bundles;
using Application.AI.Common.Interfaces.Compliance;
using Application.AI.Common.Interfaces.Planner;
using Domain.AI.Agents;
using Domain.AI.Bundles;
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
/// The sweep asks the composition rather than a list of known stores, so it covers every registration helper and any
/// forwarding registration written by hand. The scope tests then prove the consequence through each operation that
/// resolves every store.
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

        // Only a factory can return an instance it did not create. One that two scopes both receive outlives each of
        // them, so when it is disposable, whichever scope closes first tears it down. The factory is called directly,
        // so neither scope here takes ownership of what it returns.
        var shared = new List<string>();
        var unresolved = new List<string>();
        var checkedCount = 0;
        foreach (var descriptor in services.Where(d => d.Lifetime != ServiceLifetime.Singleton))
        {
            if (Factory(descriptor) is not { } create)
                continue;

            object? fromFirst;
            object? fromSecond;
            try
            {
                fromFirst = create(first.ServiceProvider);
                fromSecond = create(second.ServiceProvider);
            }
            catch (Exception ex)
            {
                unresolved.Add($"{descriptor.ServiceType.Name} ({ex.GetType().Name}: {ex.Message})");
                continue;
            }

            checkedCount++;
            if (fromFirst is null || !ReferenceEquals(fromFirst, fromSecond))
                continue;

            // A shared instance behind an interface is a defect even when today's implementation is not disposable: a
            // deployer who replaces that store with one that is gets it disposed. A concrete type cannot be replaced
            // that way, so it counts only when it is disposable itself.
            if (fromFirst is IDisposable or IAsyncDisposable || descriptor.ServiceType.IsInterface)
                shared.Add($"{descriptor.Lifetime} {descriptor.ServiceType.Name} -> {fromFirst.GetType().Name}");
        }

        // Joined, because an assertion on the list itself reports only its first entry.
        string.Join(Environment.NewLine, shared).Should().BeEmpty(
            "the first scope to close would dispose a service the rest of the process still uses; return a holder that is not disposable");
        string.Join(Environment.NewLine, unresolved).Should().BeEmpty(
            "a factory that could not run was not checked; give this composition the setting it needs");
        checkedCount.Should().BeGreaterThanOrEqualTo(30,
            "a floor, so this cannot pass by checking nothing: the erasers and exporters alone are over twenty");
    }

    /// <summary>Every operation that resolves all the personal-data stores at once.</summary>
    public static TheoryData<Type> OperationsThatResolveEveryStore() =>
        [typeof(IConversationExpiry), typeof(IPersonalDataErasure), typeof(IPersonalDataExport)];

    [Theory]
    [MemberData(nameof(OperationsThatResolveEveryStore))]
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
        // a warning, so a forward registered under the wrong type would end conversation retention without a failure.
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
        var bundleDirectory = Path.Combine(_workingDir, "staged-bundle");
        Directory.CreateDirectory(bundleDirectory);
        var handle = store.Register(
            new StagedBundle
            {
                BundleId = "bundle",
                StagedRootDirectory = bundleDirectory,
                Agent = new AgentDefinition { Id = "agent", Name = "Agent" },
            },
            ownerId: "owner");

        await using (var scope = provider.CreateAsyncScope())
            scope.ServiceProvider.GetRequiredService(resolvedInTheScope);

        (Found: store.TryGet(handle) is not null, OnDisk: Directory.Exists(bundleDirectory))
            .Should().Be((true, true), "closing a scope must not dispose the store every other request uses");
    }

    private static Func<IServiceProvider, object?>? Factory(ServiceDescriptor descriptor) => descriptor switch
    {
        // An open-keyed registration has no one key to ask for; its factory takes whichever key was requested.
        { IsKeyedService: true, KeyedImplementationFactory: { } keyed } when descriptor.ServiceKey != KeyedService.AnyKey =>
            sp => keyed(sp, descriptor.ServiceKey),
        { IsKeyedService: false, ImplementationFactory: { } factory } => factory,
        _ => null,
    };

    // Every database a store opens on resolution lives in this test's own folder, as in the other composition tests.
    private ServiceCollection Compose() => CompositionRootTestHost.ComposeServices(new Dictionary<string, string?>
    {
        ["AppConfig:AI:Conversations:DatabasePath"] = Path.Combine(_workingDir, "conversations.db"),
        ["AppConfig:AI:Schedules:DatabasePath"] = Path.Combine(_workingDir, "schedules.db"),
        ["AppConfig:AI:Planner:DatabasePath"] = Path.Combine(_workingDir, "planner.db"),
        ["AppConfig:AI:PromptUsage:ConnectionString"] = $"Data Source={Path.Combine(_workingDir, "prompt-usage.db")}",
        ["AppConfig:AI:ContextManagement:ToolResultStorage:StoragePath"] = Path.Combine(_workingDir, "spills"),
    }).Services;
}
