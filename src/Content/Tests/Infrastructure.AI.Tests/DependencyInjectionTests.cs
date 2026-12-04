using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Agent;
using Application.AI.Common.Interfaces.Bundles;
using Application.AI.Common.Interfaces.Escalation;
using Application.AI.Common.Interfaces.Plugins;
using Application.AI.Common.Interfaces.Resilience;
using Domain.Common.Config;
using Domain.Common.Config.AI.MCP;
using Domain.Common.Config.AI.Resilience;
using FluentAssertions;
using Infrastructure.AI.Escalation;
using Infrastructure.AI.KnowledgeGraph;
using Infrastructure.AI.MCP;
using Infrastructure.AI.Plugins;
using Infrastructure.AI.RAG;
using Infrastructure.AI.Resilience;
using Infrastructure.AI.Tests.Planner.StepExecutors;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests;

public sealed class DependencyInjectionTests
{
    private static ServiceCollection CreateBaseServices(AppConfig? appConfig = null)
    {
        var config = IsolatedAppConfig.Isolate(appConfig ?? new AppConfig());
        var services = new ServiceCollection();

        // Register dependencies that Infrastructure.AI expects
        services.AddLogging(b => b.AddConsole());
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IOptionsMonitor<AppConfig>>(
            new OptionsMonitorStub(config));
        // Infrastructure.AI consumers (MCP connection manager, plugin loader) read the
        // AppConfig:AI section bound as IOptionsMonitor<AIConfig>. The real composition root
        // registers both monitors; mirror that here so hosted-service enumeration can resolve.
        services.AddSingleton<IOptionsMonitor<Domain.Common.Config.AI.AIConfig>>(
            new AIConfigMonitorStub(config.AI));
        // SkillMetadataParser / AgentMetadataParser depend on IMcpSecurityScanner (#331). The real
        // composition root registers it via AddGovernanceDependencies / AddGovernanceNoOpDependencies,
        // called separately from AddInfrastructureAIDependencies — mirror that here.
        services.AddSingleton(TestMcpSecurityScanner.AlwaysSafe());
        // FileSystemToolResultStore (registered below, constructed eagerly by the hosted-service
        // enumeration several tests below perform) depends on ICompositeResponseSanitizer — a
        // security-review finding on this PR moved the injection/exfiltration scan to write time,
        // the same way secret redaction already ran there. Its real implementation is registered by
        // Infrastructure.AI.Governance's own DI module, called separately in the real composition
        // root — mirror that here, same as IMcpSecurityScanner above.
        services.AddSingleton(PermissiveAdmission.PermissiveSanitizer());
        // FileSystemToolResultStore also depends on IMemoryCache (#574's page-fetch cache) —
        // the real composition root registers this via Application.AI.Common's own DI module,
        // called separately from AddInfrastructureAIDependencies — mirror that here too.
        services.AddMemoryCache();
        services.AddSingleton<ISender>(new Mock<ISender>().Object);
        services.AddKnowledgeGraphDependencies(config);
        // PluginToolBoundaryStartupValidator (#524 redesign) depends on IMcpToolProvider, to
        // proactively resolve pending plugin-boundary entries right after boot. The real composition
        // root registers it via Infrastructure.AI.MCP's own DI module, called separately from
        // AddInfrastructureAIDependencies — mirror that here so hosted-service enumeration can resolve.
        // BundleRunExecutor's own constructor enforces "IMcpToolProvider and IBundleMcpServerRegistrar
        // register together, never one without the other" — both mocked here, not just the one this
        // PR added, or that pre-existing guard throws for every hosted-service enumeration test.
        services.AddSingleton(Mock.Of<IMcpToolProvider>());
        services.AddSingleton(Mock.Of<IBundleMcpServerRegistrar>());
        // PluginToolBoundaryStartupValidator's firstPartyToolNames set (/simplify: reuses
        // FirstPartyToolLookup instead of re-scanning `services` independently) resolves it eagerly
        // during hosted-service construction. The real composition root registers it via
        // Application.AI.Common's own DI module, called separately from AddInfrastructureAIDependencies
        // — mirror that here so hosted-service enumeration can resolve. Sealed class, so a real instance
        // rather than a Mock.Of<T>; the empty key set is fine since these tests don't exercise its content.
        services.AddSingleton(sp => new Application.AI.Common.Services.Tools.FirstPartyToolLookup(
            sp, new HashSet<string>()));

        return services;
    }

    [Fact]
    public void AddInfrastructureAIDependencies_RegistersTheDiscoveryOverlapValidator_AfterThePluginLoader()
    {
        // #824: the validator is only a control if the host actually runs it, and only complete if it runs
        // after PluginStartupLoader (plugins append skill directories to the live configuration there).
        // Hosted services start in registration order, so this asserts the order the host will use.
        var services = CreateBaseServices();
        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());
        using var provider = services.BuildServiceProvider();

        var hosted = provider.GetServices<IHostedService>().Select(s => s.GetType()).ToList();

        hosted.Should().Contain(typeof(Infrastructure.AI.Tools.FileSystemDiscoveryOverlapStartupValidator));
        hosted.IndexOf(typeof(Infrastructure.AI.Tools.FileSystemDiscoveryOverlapStartupValidator))
            .Should().BeGreaterThan(hosted.IndexOf(typeof(PluginStartupLoader)),
                "plugin skill directories are appended by the loader, so the check must run after it");
    }

    [Fact]
    public async Task AddInfrastructureAIDependencies_ShippedStyleConfig_TheDiscoveryOverlapValidatorPasses()
    {
        // A control that fails on the default configuration gets turned off. Resolve the real validator from
        // the real registration with the isolated default config and start it.
        var services = CreateBaseServices();
        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());
        using var provider = services.BuildServiceProvider();

        var validator = provider.GetServices<IHostedService>()
            .OfType<Infrastructure.AI.Tools.FileSystemDiscoveryOverlapStartupValidator>()
            .Single();

        await validator.Invoking(v => v.StartAsync(CancellationToken.None)).Should().NotThrowAsync();
    }

    [Fact]
    public async Task AddInfrastructureAIDependencies_AllowedPathOverlappingTheBundleStagingRoot_TheValidatorRefusesToStart()
    {
        // Skill content is read from the bundle staging root at run time, so the file-system tool must not be
        // able to write there either. This resolves the real validator from the real registration, which is
        // what proves the staging root is part of the root set the host actually passes in.
        var shared = Path.Combine(Path.GetTempPath(), "infra-ai-tests-staging-" + Guid.NewGuid().ToString("N"));
        var config = IsolatedAppConfig.Create();
        config.Infrastructure.FileSystem.AllowedBasePaths = [shared];
        config.AI.BundleExecution.TempRoot = shared;

        try
        {
            // The same instance feeds both the registration (allowed paths) and the live options monitor the
            // validator reads the staging root from, as in a real host.
            var services = CreateBaseServices(config);
            services.AddInfrastructureAIDependencies(config);
            using var provider = services.BuildServiceProvider();

            var validator = provider.GetServices<IHostedService>()
                .OfType<Infrastructure.AI.Tools.FileSystemDiscoveryOverlapStartupValidator>()
                .Single();

            await validator.Invoking(v => v.StartAsync(CancellationToken.None))
                .Should().ThrowAsync<InvalidOperationException>();
        }
        finally
        {
            if (Directory.Exists(shared))
                Directory.Delete(shared, recursive: true);
        }
    }

    [Fact]
    public void AddInfrastructureAIDependencies_RegistersIOwnerOnlyDirectoryCreator()
    {
        // #671/#672/#673: the seam Application.Core, Application.Common, and
        // Infrastructure.AI.RAG all depend on to route directory creation through
        // OwnerOnlyDirectoryHelper — must actually resolve, not just compile against the
        // interface (see this repo's own history of controls that were wired but never
        // bound into the real DI graph).
        var services = CreateBaseServices();
        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());
        using var provider = services.BuildServiceProvider();

        var creator = provider.GetService<Application.Common.Interfaces.Common.IOwnerOnlyDirectoryCreator>();

        creator.Should().NotBeNull();
    }

    [Fact]
    public async Task AddInfrastructureAIDependencies_RegistersTheGovernedProposerAndAConfinedEvidenceReader()
    {
        // #843: the proposer is registered over the fail-fast default, and the tool it reads evidence with
        // resolves from keyed DI, is the read-only one, and is confined to the configured evidence root.
        var root = Path.Combine(Path.GetTempPath(), $"evidence-di-{Guid.NewGuid():N}", "evidence");
        var outside = Path.Combine(Path.GetDirectoryName(root)!, "outside.txt");
        try
        {
            var appConfig = IsolatedAppConfig.Create();
            appConfig.AI.SkillTraining.EvidenceRoot = root;
            var services = CreateBaseServices(appConfig);
            services.AddInfrastructureAIDependencies(appConfig);
            using var provider = services.BuildServiceProvider();

            provider.GetRequiredService<Application.AI.Common.Services.SkillTraining.SkillTrainingEvidenceRoot>()
                .Path.Should().Be(Path.GetFullPath(root));
            var proposer = services.Last(d => d.ServiceType == typeof(Application.AI.Common.Interfaces.SkillTraining.IPatchProposer));
            proposer.ImplementationType.Should().Be<Infrastructure.AI.SkillTraining.AgenticPatchProposer>();
            proposer.Lifetime.Should().Be(ServiceLifetime.Scoped, "it dispatches through the scoped IMediator, so a singleton would capture one request's scope");

            var tool = provider.GetRequiredKeyedService<Application.AI.Common.Interfaces.Tools.ITool>("evidence_reader");
            tool.Should().BeOfType<Infrastructure.AI.Tools.EvidenceReaderTool>();
            tool.IsReadOnly.Should().BeTrue();

            var inside = Path.Combine(root, "step", "note.md");
            Directory.CreateDirectory(Path.GetDirectoryName(inside)!);
            await File.WriteAllTextAsync(inside, "evidence");
            await File.WriteAllTextAsync(outside, "private");
            using var step = Application.AI.Common.Services.Tools.EvidenceReadScope.Begin(Path.GetDirectoryName(inside)!);
            (await tool.ExecuteAsync("read", new Dictionary<string, object?> { ["path"] = inside })).Success.Should().BeTrue();
            (await tool.ExecuteAsync("read", new Dictionary<string, object?> { ["path"] = outside })).Success.Should().BeFalse();
        }
        finally
        {
            var parent = Path.GetDirectoryName(root)!;
            if (Directory.Exists(parent))
                Directory.Delete(parent, recursive: true);
        }
    }

    [Fact]
    public async Task AddInfrastructureAIDependencies_TheEvidenceToolReadsAMetaHarnessRunDirectoryAndNoSiblingRun()
    {
        // #847: the MetaHarness proposer reads its run's traces through the evidence tool. The tool may reach
        // the trace root, and each session is narrowed to its own run directory inside it.
        var dir = Path.Combine(Path.GetTempPath(), $"metaharness-di-{Guid.NewGuid():N}");
        try
        {
            var traceRoot = Path.Combine(dir, "traces");
            var mine = Path.Combine(traceRoot, "optimizations", "run-a");
            var sibling = Path.Combine(traceRoot, "optimizations", "run-b");
            Directory.CreateDirectory(mine);
            Directory.CreateDirectory(sibling);
            await File.WriteAllTextAsync(Path.Combine(mine, "traces.jsonl"), "my traces");
            await File.WriteAllTextAsync(Path.Combine(sibling, "traces.jsonl"), "another run's traces");

            var appConfig = IsolatedAppConfig.Create();
            appConfig.MetaHarness.TraceDirectoryRoot = traceRoot;
            var services = CreateBaseServices(appConfig);
            services.AddInfrastructureAIDependencies(appConfig);
            using var provider = services.BuildServiceProvider();
            var tool = provider.GetRequiredKeyedService<Application.AI.Common.Interfaces.Tools.ITool>("evidence_reader");

            using var scope = Application.AI.Common.Services.Tools.EvidenceReadScope.Begin(mine);
            var own = await tool.ExecuteAsync("read", new Dictionary<string, object?> { ["path"] = Path.Combine(mine, "traces.jsonl") });
            var other = await tool.ExecuteAsync("read", new Dictionary<string, object?> { ["path"] = Path.Combine(sibling, "traces.jsonl") });

            own.Success.Should().BeTrue();
            own.Output.Should().Be("my traces");
            other.Success.Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task AddInfrastructureAIDependencies_ReplacesTheInMemoryCheckpointStoreWithTheDurableOne()
    {
        // #853: resume only survives a restart if the store is the database one.
        var dir = Path.Combine(Path.GetTempPath(), $"checkpoint-di-{Guid.NewGuid():N}");
        try
        {
            var appConfig = IsolatedAppConfig.Create();
            appConfig.AI.SkillTraining.CheckpointDatabasePath = Path.Combine(dir, "ck.db");
            var services = CreateBaseServices(appConfig);
            services.AddSingleton<Application.AI.Common.Interfaces.SkillTraining.ISkillTrainingCheckpointStore,
                Application.AI.Common.Services.SkillTraining.InMemorySkillTrainingCheckpointStore>();

            services.AddInfrastructureAIDependencies(appConfig);

            var registration = services.Where(d => d.ServiceType == typeof(Application.AI.Common.Interfaces.SkillTraining.ISkillTrainingCheckpointStore))
                .Should().ContainSingle().Subject;
            registration.ImplementationType.Should().Be<Infrastructure.AI.SkillTraining.EfSkillTrainingCheckpointStore>();
            registration.Lifetime.Should().Be(ServiceLifetime.Singleton);

            using var provider = services.BuildServiceProvider();
            var store = provider.GetRequiredService<Application.AI.Common.Interfaces.SkillTraining.ISkillTrainingCheckpointStore>();
            await store.SaveAsync(new Domain.AI.SkillTraining.SkillTrainingCheckpoint
            {
                RunId = "r", SkillId = "s", Step = 1, Epoch = 1, SkillContent = "x", SkillHash = "h", Score = 0.5,
                Action = Domain.AI.SkillTraining.GateAction.Accept, CreatedAt = DateTimeOffset.UtcNow
            }, CancellationToken.None);
            File.Exists(Path.Combine(dir, "ck.db")).Should().BeTrue("the checkpoint went to the configured database file");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AddInfrastructureAIDependencies_LeavesACheckpointStoreTheConsumerRegisteredThemselves()
    {
        var services = CreateBaseServices();
        services.AddSingleton<Application.AI.Common.Interfaces.SkillTraining.ISkillTrainingCheckpointStore,
            Application.AI.Common.Services.SkillTraining.InMemorySkillTrainingCheckpointStore>();
        services.AddSingleton<Application.AI.Common.Interfaces.SkillTraining.ISkillTrainingCheckpointStore, ConsumerCheckpointStore>();

        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());

        services.Where(d => d.ServiceType == typeof(Application.AI.Common.Interfaces.SkillTraining.ISkillTrainingCheckpointStore))
            .Select(d => d.ImplementationType).Should().Contain(typeof(ConsumerCheckpointStore))
            .And.NotContain(typeof(Infrastructure.AI.SkillTraining.EfSkillTrainingCheckpointStore));
    }

    private sealed class ConsumerCheckpointStore : Application.AI.Common.Interfaces.SkillTraining.ISkillTrainingCheckpointStore
    {
        public Task SaveAsync(Domain.AI.SkillTraining.SkillTrainingCheckpoint checkpoint, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<Domain.AI.SkillTraining.SkillTrainingCheckpoint?> GetAsync(string runId, int step, CancellationToken cancellationToken) => Task.FromResult<Domain.AI.SkillTraining.SkillTrainingCheckpoint?>(null);
        public Task<Domain.AI.SkillTraining.SkillTrainingCheckpoint?> GetBestAsync(string runId, CancellationToken cancellationToken) => Task.FromResult<Domain.AI.SkillTraining.SkillTrainingCheckpoint?>(null);
        public Task<IReadOnlyList<Domain.AI.SkillTraining.SkillTrainingCheckpoint>> ListAsync(string runId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Domain.AI.SkillTraining.SkillTrainingCheckpoint>>([]);
        public Task<IAsyncDisposable?> TryBeginRunAsync(string runId, CancellationToken cancellationToken) => Task.FromResult<IAsyncDisposable?>(null);
    }

    [Fact]
    public void AddInfrastructureAIDependencies_ReplacesTheFailFastPatchProposerDefault()
    {
        var services = CreateBaseServices();
        services.AddSingleton<Application.AI.Common.Interfaces.SkillTraining.IPatchProposer,
            Application.AI.Common.Services.SkillTraining.NotConfiguredPatchProposer>();

        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());

        services.Where(d => d.ServiceType == typeof(Application.AI.Common.Interfaces.SkillTraining.IPatchProposer))
            .Should().ContainSingle().Which.ImplementationType.Should().Be<Infrastructure.AI.SkillTraining.AgenticPatchProposer>();
    }

    [Fact]
    public void AddInfrastructureAIDependencies_LeavesAPatchProposerTheConsumerRegisteredThemselves()
    {
        var services = CreateBaseServices();
        services.AddSingleton<Application.AI.Common.Interfaces.SkillTraining.IPatchProposer, ConsumerPatchProposer>();

        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());

        services.Where(d => d.ServiceType == typeof(Application.AI.Common.Interfaces.SkillTraining.IPatchProposer))
            .Should().ContainSingle().Which.ImplementationType.Should().Be<ConsumerPatchProposer>();
    }

    private sealed class ConsumerPatchProposer : Application.AI.Common.Interfaces.SkillTraining.IPatchProposer
    {
        public Task<Domain.AI.SkillTraining.Patch> ProposeAsync(
            Domain.AI.SkillTraining.ReflectionInput input, CancellationToken cancellationToken) =>
            Task.FromResult(new Domain.AI.SkillTraining.Patch { Edits = [] });
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddInfrastructureAIDependencies_UnusableAllowedRoot_IsRefusedBeforeItIsCreated(bool isLogsFolder)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has device paths.");
        var directory = Path.Combine(
            Path.GetTempPath(), "infra-ai-tests-unusable-root-" + Guid.NewGuid().ToString("N"));
        var config = IsolatedAppConfig.Create();
        if (isLogsFolder)
            config.Logging.LogsBasePath = @"\\.\" + directory;
        else
            config.Infrastructure.FileSystem.AllowedBasePaths = [@"\\.\" + directory];

        try
        {
            var failure = Record.Exception(
                () => CreateBaseServices().AddInfrastructureAIDependencies(config));

            (failure?.GetType(), Directory.Exists(directory)).Should().Be(
                (typeof(InvalidOperationException), false), "a root must be checked before it is created");
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory);
        }
    }

    [Fact]
    public void AddInfrastructureAIDependencies_LogsBasePathCollidesWithAnAllowedBasePath_StillEndsUpOwnerOnly()
    {
        // /code-review finding (#671/#672/#673): if a misconfiguration makes LogsBasePath resolve to
        // the same path as an AllowedBasePaths entry, this asserts the shared path still ends up
        // owner-only regardless of which loop reaches it first. LogsBasePath is created via the
        // owner-only path BEFORE the plain sandbox loop specifically so the security-sensitive path is
        // never even momentarily world-readable — OwnerOnlyDirectoryHelper.Create now retroactively
        // reasserts owner-only mode on an already-existing path too (#670), so the opposite order would
        // also end up correct, just with that brief window.
        var config = IsolatedAppConfig.Create();
        var sharedPath = Path.Combine(
            Path.GetTempPath(), "infra-ai-tests-shared-logs-" + Guid.NewGuid().ToString("N"));
        config.Logging.LogsBasePath = sharedPath;
        config.Infrastructure.FileSystem.AllowedBasePaths = [sharedPath];

        try
        {
            var services = CreateBaseServices();
            services.AddInfrastructureAIDependencies(config);
            using var provider = services.BuildServiceProvider();

            Directory.Exists(sharedPath).Should().BeTrue();

            if (!OperatingSystem.IsWindows())
            {
                File.GetUnixFileMode(sharedPath).Should().Be(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    "the security-sensitive path must win the collision, not silently inherit the " +
                    "sandbox loop's loose default");
            }
        }
        finally
        {
            if (Directory.Exists(sharedPath))
                Directory.Delete(sharedPath, recursive: true);
        }
    }

    [Fact]
    public void AddRagDependencies_ComposedWithInfrastructureAIDependencies_KuzuGraphBackendResolves()
    {
        // /code-review (grader) finding on #671/#672/#673: KuzuGraphBackend's factory in
        // Infrastructure.AI.RAG now requires IOwnerOnlyDirectoryCreator, which only
        // AddInfrastructureAIDependencies registers — Infrastructure.AI.RAG has no project reference
        // back to Infrastructure.AI and cannot register it itself. This works in production only
        // because the one real composition root (Presentation.Common's
        // AddGlobalProjectDependencies) happens to call both AddRagDependencies and
        // AddInfrastructureAIDependencies into the same collection — an untested coincidence, not an
        // enforced contract, and exactly the "control shipped, nothing verifies it's bound" pattern
        // this codebase has hit repeatedly. This resolves the keyed "kuzu" backend through the real
        // factory, proving the cross-project wiring holds rather than just compiling.
        var config = IsolatedAppConfig.Create();
        config.AI.Rag.GraphDatabase.Enabled = true;
        config.AI.Rag.GraphDatabase.Provider = "kuzu";

        var services = CreateBaseServices();
        services.AddInfrastructureAIDependencies(config);
        services.AddRagDependencies(config);
        using var provider = services.BuildServiceProvider();

        var backend = provider.GetRequiredKeyedService<Application.AI.Common.Interfaces.KnowledgeGraph.IGraphDatabaseBackend>("kuzu");

        backend.Should().NotBeNull().And.BeOfType<Infrastructure.AI.RAG.GraphRag.KuzuGraphBackend>();
    }

    [Fact]
    public void AddInfrastructureAIDependencies_RegistersIChatClientFactory()
    {
        var services = CreateBaseServices();
        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());
        using var provider = services.BuildServiceProvider();

        var factory = provider.GetService<IChatClientFactory>();

        factory.Should().NotBeNull();
    }

    [Fact]
    public void AddInfrastructureAIDependencies_RegistersIToolPermissionService()
    {
        var services = CreateBaseServices();
        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());
        using var provider = services.BuildServiceProvider();

        var permissionService = provider.GetService<IToolPermissionService>();

        permissionService.Should().NotBeNull();
    }

    [Fact]
    public void AddInfrastructureAIDependencies_RegistersISkillMetadataRegistry()
    {
        var services = CreateBaseServices();
        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());
        using var provider = services.BuildServiceProvider();

        var registry = provider.GetService<ISkillMetadataRegistry>();

        registry.Should().NotBeNull();
    }

    /// <summary>
    /// Proves FoundryDirectResponses (issue #382) is wired through the real composition root, not
    /// just a hand-rolled test ServiceCollection — the standing lesson that a registration is
    /// untested unless a test resolves it from the real composition root.
    /// </summary>
    [Fact]
    public void AddInfrastructureAIDependencies_FoundryDirectResponsesConfigured_IsAvailableThroughRealCompositionRoot()
    {
        var config = IsolatedAppConfig.Isolate(new Domain.Common.Config.AppConfig
        {
            AI = new Domain.Common.Config.AI.AIConfig
            {
                AIFoundry = new Domain.Common.Config.AI.AIFoundry.AIFoundryConfig
                {
                    ResourceEndpoint = "https://myresource.services.ai.azure.com"
                }
            }
        });
        var services = CreateBaseServices(config);
        services.AddInfrastructureAIDependencies(config);
        using var provider = services.BuildServiceProvider();

        var factory = provider.GetRequiredService<IChatClientFactory>();

        factory.IsAvailable(Domain.Common.Config.AI.AIAgentFrameworkClientType.FoundryDirectResponses)
            .Should().BeTrue();
    }

    [Fact]
    public void AddInfrastructureAIDependencies_FoundryDirectResponsesMalformedResourceEndpoint_ThrowsAtRegistration()
    {
        var config = IsolatedAppConfig.Isolate(new Domain.Common.Config.AppConfig
        {
            AI = new Domain.Common.Config.AI.AIConfig
            {
                AIFoundry = new Domain.Common.Config.AI.AIFoundry.AIFoundryConfig
                {
                    ResourceEndpoint = "not-a-valid-uri"
                }
            }
        });
        var services = CreateBaseServices(config);

        var act = () => services.AddInfrastructureAIDependencies(config);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*AppConfig:AI:AIFoundry:ResourceEndpoint*");
    }

    [Fact]
    public void AddInfrastructureAIDependencies_FoundryDirectResponsesNonHttpsResourceEndpoint_ThrowsAtRegistration()
    {
        // The Entra token goes out with every request; the SDK refuses a non-TLS endpoint, but only on the
        // first call. A bad value must stop the host at startup, not a conversation.
        var config = IsolatedAppConfig.Isolate(new Domain.Common.Config.AppConfig
        {
            AI = new Domain.Common.Config.AI.AIConfig
            {
                AIFoundry = new Domain.Common.Config.AI.AIFoundry.AIFoundryConfig
                {
                    ResourceEndpoint = "http://myresource.services.ai.azure.com"
                }
            }
        });
        var services = CreateBaseServices(config);

        var act = () => services.AddInfrastructureAIDependencies(config);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*ResourceEndpoint*must use https*");
    }

    [Fact]
    public void AddInfrastructureAIDependencies_PlannerDatabaseDirectory_IsOwnerOnly()
    {
        // #660, following #640/#527's precedent: the directory is created directly inside DI
        // registration (RegisterPlannerDbContext), not deferred to a store class's own constructor --
        // so the real composition root, not a hand-built directory call, is what must be exercised
        // here. The conversations DB directory is deliberately NOT included: #660 considered it and
        // reverted after review, since that path is documented elsewhere as shared across hosts that
        // may not run under the same account -- see DependencyInjection.Conversations.cs's remarks.
        using var tempDir = new TempDirectory();
        var plannerDbPath = Path.Combine(tempDir.Path, "planner", "planner.db");

        // IsolatedAppConfig.Isolate overwrites Planner.DatabasePath with its own temp slot (and
        // eagerly creates that slot with plain permissions before registration ever runs) -- so the
        // path this test actually wants to assert on must be set AFTER Isolate returns, not passed
        // into the object it isolates (caught by CI's correctness-review gate).
        //
        // CreateBaseServices() is called with NO argument here -- unlike most other tests in this
        // file -- because it calls Isolate internally too, and Isolate re-clobbers
        // Planner.DatabasePath with a THIRD random value every time it runs. Reusing `config` across
        // both calls (the pattern other tests use safely, since they only configure fields Isolate
        // never touches) silently discarded plannerDbPath a second time here (caught by CI's grader
        // gate; confirmed by temporarily reintroducing the bug and watching this test fail).
        var config = IsolatedAppConfig.Isolate(new Domain.Common.Config.AppConfig());
        config.AI.Planner.DatabasePath = plannerDbPath;
        var services = CreateBaseServices();

        services.AddInfrastructureAIDependencies(config);

        // Platform-independent half of the assertion: proves the real composition root actually
        // created the directory this test's config named, not some other path. The permission check
        // below is Windows-inert by design, so without this a config-plumbing bug (like the one this
        // test itself had) could pass silently on the dev machine.
        Directory.Exists(Path.GetDirectoryName(plannerDbPath)).Should().BeTrue();
        Path.GetDirectoryName(plannerDbPath)!.ShouldBeOwnerOnlyDirectory();
    }

    [Fact]
    public void RegisterAIClients_UnconfiguredConfig_DoesNotRegisterAnyClients()
    {
        var config = IsolatedAppConfig.Create(); // ApiKey is null => IsConfigured = false
        var services = CreateBaseServices(config);
        services.AddInfrastructureAIDependencies(config);
        using var provider = services.BuildServiceProvider();

        // With unconfigured AgentFramework, neither the Azure OpenAI client nor OpenAIClient should be registered
        var factory = provider.GetRequiredService<IChatClientFactory>();
        factory.IsAvailable(Domain.Common.Config.AI.AIAgentFrameworkClientType.AzureOpenAI).Should().BeFalse();
        factory.IsAvailable(Domain.Common.Config.AI.AIAgentFrameworkClientType.OpenAI).Should().BeFalse();
    }

    private static Domain.Common.Config.AppConfig ConfiguredFor(
        Domain.Common.Config.AI.AIAgentFrameworkClientType clientType)
    {
        var config = IsolatedAppConfig.Create();
        config.AI.AgentFramework.ClientType = clientType;
        config.AI.AgentFramework.Endpoint = "https://myresource.openai.azure.com";
        config.AI.AgentFramework.ApiKey = "fake-key";
        return config;
    }

    [Fact]
    public async Task RegisterAIClients_AzureOpenAI_IsAvailable_AndBuildsBothChatClientVariants()
    {
        var config = ConfiguredFor(Domain.Common.Config.AI.AIAgentFrameworkClientType.AzureOpenAI);
        var services = CreateBaseServices(config);
        services.AddInfrastructureAIDependencies(config);
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IChatClientFactory>();

        factory.IsAvailable(Domain.Common.Config.AI.AIAgentFrameworkClientType.AzureOpenAI).Should().BeTrue();
        (await factory.GetChatClientAsync(
            Domain.Common.Config.AI.AIAgentFrameworkClientType.AzureOpenAI, "my-deployment")).Should().NotBeNull();
        (await factory.GetChatClientWithoutProviderRetryAsync(
            Domain.Common.Config.AI.AIAgentFrameworkClientType.AzureOpenAI, "my-deployment")).Should().NotBeNull();
    }

    [Fact]
    public void RegisterAIClients_AzureOpenAI_DoesNotAnswerForThePlainOpenAIProvider()
    {
        // Both providers are an OpenAIClient now. If the Azure one were registered by type it would make
        // the plain OpenAI provider look configured, and be handed an Azure key and endpoint.
        var config = ConfiguredFor(Domain.Common.Config.AI.AIAgentFrameworkClientType.AzureOpenAI);
        var services = CreateBaseServices(config);
        services.AddInfrastructureAIDependencies(config);
        using var provider = services.BuildServiceProvider();

        provider.GetService<OpenAI.OpenAIClient>().Should().BeNull();
        provider.GetRequiredService<IChatClientFactory>()
            .IsAvailable(Domain.Common.Config.AI.AIAgentFrameworkClientType.OpenAI).Should().BeFalse();
    }

    [Fact]
    public void RegisterAIClients_PlainOpenAI_DoesNotAnswerForAzureOpenAI()
    {
        var config = ConfiguredFor(Domain.Common.Config.AI.AIAgentFrameworkClientType.OpenAI);
        var services = CreateBaseServices(config);
        services.AddInfrastructureAIDependencies(config);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IChatClientFactory>()
            .IsAvailable(Domain.Common.Config.AI.AIAgentFrameworkClientType.AzureOpenAI).Should().BeFalse();
    }

    [Fact]
    public void RegisterAIClients_AzureOpenAI_ChatProviderServesEmbeddings()
    {
        var config = ConfiguredFor(Domain.Common.Config.AI.AIAgentFrameworkClientType.AzureOpenAI);
        var services = CreateBaseServices(config);
        services.AddInfrastructureAIDependencies(config);
        using var provider = services.BuildServiceProvider();

        var embeddings = provider.GetRequiredService<
            Microsoft.Extensions.AI.IEmbeddingGenerator<string, Microsoft.Extensions.AI.Embedding<float>>>();

        embeddings.GetType().Name.Should().NotBe(
            "UnconfiguredEmbeddingGenerator", "the Azure chat provider reuses its client for embeddings");
    }

    [Fact]
    public void AddInfrastructureAIDependencies_RegistersIEscalationService()
    {
        var services = CreateBaseServices();
        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());
        using var provider = services.BuildServiceProvider();

        var svc = provider.GetService<IEscalationService>();

        svc.Should().NotBeNull().And.BeOfType<DefaultEscalationService>();
    }

    [Fact]
    public void AddInfrastructureAIDependencies_RegistersIEscalationAuditStore()
    {
        var services = CreateBaseServices();
        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());
        using var provider = services.BuildServiceProvider();

        var store = provider.GetService<IEscalationAuditStore>();

        store.Should().NotBeNull().And.BeOfType<JsonlEscalationAuditStore>();
    }

    [Fact]
    public void AddInfrastructureAIDependencies_RegistersIEscalationNotifier()
    {
        var services = CreateBaseServices();
        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());
        using var provider = services.BuildServiceProvider();

        var notifier = provider.GetService<IEscalationNotifier>();

        notifier.Should().NotBeNull().And.BeOfType<CompositeEscalationNotifier>();
    }

    [Fact]
    public void AddInfrastructureAIDependencies_RegistersNotificationChannels()
    {
        var services = CreateBaseServices();
        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());
        using var provider = services.BuildServiceProvider();

        var channels = provider.GetServices<IEscalationNotificationChannel>().ToList();

        channels.Should().Contain(c => c is NoOpSlackNotifier);
        channels.Should().Contain(c => c is NoOpTeamsNotifier);
    }

    [Fact]
    public void AddInfrastructureAIDependencies_RegistersIProviderHealthMonitor()
    {
        var services = CreateBaseServices();
        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());
        using var provider = services.BuildServiceProvider();

        var monitor = provider.GetService<IProviderHealthMonitor>();

        monitor.Should().NotBeNull().And.BeOfType<PollyProviderHealthMonitor>();
    }

    [Fact]
    public void AddInfrastructureAIDependencies_RegistersIProviderErrorClassifier()
    {
        // Resolved from the real composition root: the classifier is what makes retry, the
        // circuit breaker, and provider fallback fire at all, so an unregistered one would
        // leave the whole resilience pipeline unbuildable rather than merely degraded.
        var services = CreateBaseServices();
        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());
        using var provider = services.BuildServiceProvider();

        var classifier = provider.GetService<IProviderErrorClassifier>();

        classifier.Should().NotBeNull().And.BeOfType<DefaultProviderErrorClassifier>();
    }

    [Fact]
    public void AddInfrastructureAIDependencies_RegistersIResilientChatClientProvider()
    {
        var services = CreateBaseServices();
        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());
        using var provider = services.BuildServiceProvider();

        var resilientProvider = provider.GetService<IResilientChatClientProvider>();

        resilientProvider.Should().NotBeNull().And.BeOfType<ResilientChatClientProvider>();
    }

    [Fact]
    public void AddInfrastructureAIDependencies_ResilienceEnabled_RegistersLlmRetryQueueHostedService()
    {
        var config = IsolatedAppConfig.Isolate(new AppConfig { AI = { Resilience = new ResilienceConfig { Enabled = true } } });
        var services = CreateBaseServices(config);
        services.AddSingleton(TimeProvider.System);
        services.AddInfrastructureAIDependencies(config);
        using var provider = services.BuildServiceProvider();

        var hostedServices = provider.GetServices<IHostedService>().ToList();

        hostedServices.Should().Contain(s => s is LlmRetryQueue);
    }

    [Fact]
    public void AddInfrastructureAIDependencies_ResilienceDisabled_DoesNotRegisterLlmRetryQueueHostedService()
    {
        var config = IsolatedAppConfig.Isolate(new AppConfig { AI = { Resilience = new ResilienceConfig { Enabled = false } } });
        var services = CreateBaseServices(config);
        services.AddInfrastructureAIDependencies(config);
        using var provider = services.BuildServiceProvider();

        var hostedServices = provider.GetServices<IHostedService>().ToList();

        hostedServices.Should().NotContain(s => s is LlmRetryQueue);
    }

    [Fact]
    public void AddInfrastructureAIDependencies_RegistersPluginToolBoundaryStartupValidatorHostedService()
    {
        // #524: this is the ONLY thing standing between the startup validator and becoming a
        // ninth instance of the "control nothing invokes" family (CLAUDE.md Common Mistakes) — a
        // hosted service that is never registered runs never, however correct its own logic is.
        var services = CreateBaseServices();
        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());
        using var provider = services.BuildServiceProvider();

        var hostedServices = provider.GetServices<IHostedService>().ToList();

        hostedServices.Should().Contain(s => s is PluginToolBoundaryStartupValidator);
    }

    [Fact]
    public void AddInfrastructureAIDependencies_RegistersIPluginToolBoundaryTracker()
    {
        var services = CreateBaseServices();
        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());
        using var provider = services.BuildServiceProvider();

        var tracker = provider.GetService<IPluginToolBoundaryTracker>();

        tracker.Should().NotBeNull();
    }

    [Fact]
    public void AddInfrastructureAIDependencies_CompositeNotifier_DoesNotContainItself()
    {
        var services = CreateBaseServices();
        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());
        using var provider = services.BuildServiceProvider();

        var channels = provider.GetServices<IEscalationNotificationChannel>().ToList();

        channels.Should().NotContain(c => c.GetType() == typeof(CompositeEscalationNotifier));
    }

    [Fact]
    public void RegisterGenerationStatsClient_OpenRouterPath_LeavesTypedClientTimeoutInfinite()
    {
        // The OpenRouter generation-stats client is a typed HttpClient created via the factory, so
        // it inherits the harness resilience pipeline (per-attempt + total timeout). A finite
        // HttpClient.Timeout would race that pipeline and could truncate the retry budget
        // mid-attempt; the registration must leave the client timeout infinite so the pipeline
        // owns the budget — consistent with the default (non-typed) clients.
        var config = IsolatedAppConfig.Create();
        config.AI.AgentFramework.ClientType = Domain.Common.Config.AI.AIAgentFrameworkClientType.OpenAI;
        config.AI.AgentFramework.EnablePromptCaching = true;
        config.AI.AgentFramework.Endpoint = "https://openrouter.ai/api/v1";
        config.AI.AgentFramework.ApiKey = "test-key";

        var services = CreateBaseServices(config);
        services.AddInfrastructureAIDependencies(config);
        using var provider = services.BuildServiceProvider();

        var factory = provider.GetRequiredService<IHttpClientFactory>();
        var client = factory.CreateClient(nameof(IGenerationStatsClient));

        client.Timeout.Should().Be(
            Timeout.InfiniteTimeSpan,
            "the resilience pipeline owns the timeout; the typed client must not set a finite one that races it");
    }

    // -- IBundleOwnedMcpServerRegistry cross-registration (#374) --

    /// <summary>
    /// Pins the invariant the interface extraction under #374 depends on: this registry is registered
    /// via <c>TryAddSingleton</c> from BOTH <c>AddInfrastructureAIDependencies</c> (here) and
    /// <c>AddMcpClientDependencies</c> (Infrastructure.AI.MCP), deliberately redundantly, so the wiring
    /// survives either extension method being dropped from a future composition root by mistake. This
    /// composes BOTH real extension methods against one container — mutation-tested by removing both
    /// registration lines and confirming resolution fails, so the pass here is not vacuous — and resolves
    /// the SAME staging service + connection manager the production host wires, proving the graph
    /// actually constructs rather than merely that a type is registered.
    /// </summary>
    /// <remarks>
    /// The <c>BeSameAs</c> assertion below is a weaker guarantee than it looks: .NET's container resolves
    /// a service type to one deterministic descriptor for the container's lifetime, so two resolutions of
    /// the SAME service type always agree even if a future edit adds a redundant duplicate registration —
    /// there is no "sometimes returns a different instance" failure mode to catch that way. What actually
    /// protected the pre-#374 design (and what a regression back to registering the bare concrete type
    /// from only one site would break) is that every production consumer now depends on the INTERFACE,
    /// not the concrete type — so there is no second, independently-resolvable key for a future edit to
    /// accidentally diverge onto. <c>BundleMcpServerIsolationTests</c> guards that surface directly.
    /// </remarks>
    [Fact]
    public async Task AddInfrastructureAIDependencies_AndAddMcpClientDependencies_ShareOneRegistryInstance()
    {
        var services = CreateBaseServices();
        // AddMcpClientDependencies' own additional prerequisites — mirrors
        // Infrastructure.AI.MCP.Tests.DependencyInjectionTests.BuildProvider (that project's TestSsrf
        // helper is internal to a different test assembly, so the equivalent factory is built inline).
        services.AddSingleton(new Infrastructure.AI.Egress.AntiSsrfHandlerFactory(new OptionsMonitorStub(new AppConfig())));
        services.AddSingleton(new Mock<Application.AI.Common.Interfaces.Tools.IToolBehaviorRegistry>().Object);
        services.AddSingleton(new Mock<IAmbientRequestScope>().Object);
        services.AddSingleton(new Mock<Application.AI.Common.Interfaces.Egress.IEgressAuditWriter>().Object);

        services.AddInfrastructureAIDependencies(IsolatedAppConfig.Create());
        services.AddMcpClientDependencies();
        // McpConnectionManager is IAsyncDisposable-only; the container refuses synchronous disposal.
        await using var provider = services.BuildServiceProvider();

        var registry = provider.GetRequiredService<IBundleOwnedMcpServerRegistry>();

        // Round-trip through both real consumers this registry exists to keep in sync: staging (writes)
        // and the connection manager (reads the fallback). If either resolved a DIFFERENT instance, a
        // server staged here would be invisible to a connect attempt against the same name.
        registry.TryAdd("bundle-x:probe", new McpServerDefinition { Enabled = true, Type = McpServerType.Http, Url = "https://example.com" })
            .Should().BeTrue();

        var stagingService = provider.GetRequiredService<Application.AI.Common.Interfaces.Bundles.IBundleStagingService>();
        var connectionManager = provider.GetRequiredService<Infrastructure.AI.MCP.Services.McpConnectionManager>();
        stagingService.Should().NotBeNull();
        connectionManager.Should().NotBeNull();

        // Resolving the registry itself twice more, through both extension methods' own service key,
        // must hand back the identical instance — this is the actual regression #374's DI split risks.
        var second = provider.GetRequiredService<IBundleOwnedMcpServerRegistry>();
        registry.Should().BeSameAs(second);
    }

    /// <summary>
    /// Minimal IOptionsMonitor stub that returns a fixed value.
    /// </summary>
    private sealed class OptionsMonitorStub : IOptionsMonitor<AppConfig>
    {
        public OptionsMonitorStub(AppConfig value) => CurrentValue = value;
        public AppConfig CurrentValue { get; }
        public AppConfig Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<AppConfig, string?> listener) => null;
    }

    /// <summary>
    /// Minimal IOptionsMonitor stub for the AppConfig:AI section bound as AIConfig.
    /// </summary>
    private sealed class AIConfigMonitorStub : IOptionsMonitor<Domain.Common.Config.AI.AIConfig>
    {
        public AIConfigMonitorStub(Domain.Common.Config.AI.AIConfig value) => CurrentValue = value;
        public Domain.Common.Config.AI.AIConfig CurrentValue { get; }
        public Domain.Common.Config.AI.AIConfig Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<Domain.Common.Config.AI.AIConfig, string?> listener) => null;
    }
}
