using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Agent;
using Application.AI.Common.Interfaces.Bundles;
using Application.AI.Common.Interfaces.KnowledgeGraph;
using Application.AI.Common.Services.Bundles;
using Application.Core.CQRS.Agents.RunConversation;
using Domain.AI.Agents;
using Domain.AI.Bundles;
using Domain.Common.Config;
using FluentAssertions;
using Infrastructure.AI.Bundles;
using Infrastructure.AI.KnowledgeGraph.Scoping;
using MediatR;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests.Bundles;

/// <summary>
/// Tests for <see cref="BundleRunExecutor"/> — the shared engine both the background dispatcher and the stream
/// endpoint call. These cover the engine's own decisions (not-found, already-claimed, claim-then-drive); the
/// end-to-end ambient-arming/pinning/failure-scrubbing behaviour is proven through the dispatcher in
/// <see cref="BundleRunBackgroundServiceTests"/>, which now runs through this same executor.
/// </summary>
public sealed class BundleRunExecutorTests : IDisposable
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 7, 11, 12, 0, 0, TimeSpan.Zero));
    private readonly List<string> _tempDirs = [];

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private AppConfig Config()
    {
        var cfg = new AppConfig();
        cfg.AI.BundleExecution.HandleTtl = Ttl;
        cfg.AI.BundleExecution.RunRecordTtl = Ttl;
        return cfg;
    }

    private (BundleRunExecutor Executor, InMemoryBundleRunJobStore JobStore, InMemoryBundleHandleStore HandleStore)
        BuildSut(IMediator mediator, IMcpToolProvider? mcpToolProvider = null, IBundleMcpServerRegistrar? mcpRegistrar = null)
    {
        var monitor = new StaticOptionsMonitor<AppConfig>(Config());
        var jobStore = new InMemoryBundleRunJobStore(monitor, _time);
        var handleStore = new InMemoryBundleHandleStore(monitor, _time, NullLogger<InMemoryBundleHandleStore>.Instance);

        var services = new ServiceCollection();
        services.AddSingleton(mediator);
        services.AddScoped<IKnowledgeScopeWriter>(_ => new KnowledgeScopeAccessor(Mock.Of<IAgentExecutionContext>(), monitor));
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var executor = new BundleRunExecutor(
            jobStore, handleStore, scopeFactory, _time, NullLogger<BundleRunExecutor>.Instance,
            mcpToolProvider, mcpRegistrar);
        return (executor, jobStore, handleStore);
    }

    /// <summary>Admits a record with no capacity cap — these tests exercise the executor, not admission.</summary>
    private static void Store(InMemoryBundleRunJobStore store, BundleRunRecord record) =>
        store.TryCreate(record, int.MaxValue);

    private StagedBundle StageOnDisk(string bundleId, IReadOnlyList<string>? mcpServerNames = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "bundle-executor-tests", bundleId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "AGENT.md"), "# agent");
        _tempDirs.Add(dir);
        return new StagedBundle
        {
            BundleId = bundleId,
            StagedRootDirectory = dir,
            Agent = new AgentDefinition { Id = "agent-" + bundleId, Name = "Agent " + bundleId },
            McpServerNames = mcpServerNames ?? []
        };
    }

    private BundleRunRecord QueuedRecord(string jobId, string handle, string agentId, bool streaming = false) => new()
    {
        JobId = jobId,
        Handle = handle,
        OwnerId = "owner-1",
        AgentName = agentId,
        UserMessages = ["hello"],
        MaxTurns = 3,
        Envelope = new CapabilityEnvelope(),
        Status = BundleRunStatus.Queued,
        Streaming = streaming,
        CreatedAt = _time.GetUtcNow()
    };

    private static Mock<IMediator> MediatorReturning(ConversationResult result)
    {
        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<RunConversationCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);
        return mediator;
    }

    private static ConversationResult Ok() => new()
    {
        Success = true,
        Turns = [new TurnSummary { TurnNumber = 1, UserMessage = "hi", AgentResponse = "hello" }],
        FinalResponse = "hello",
        TotalToolInvocations = 1
    };

    // -- Conversation continuity (#235) --

    [Fact]
    public async Task ExecuteAsync_RunWithConversationId_ContinuesThatConversationAsItsOwner()
    {
        // Two things have to be right together. The conversation id must become the run's conversation
        // — not the job id — so the transcript, the lifetime token budget and the turn lease all key off
        // the same thing across runs. And the owner must ride along, because that is what switches the
        // shared loop into durable mode at all.
        RunConversationCommand? dispatched = null;
        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<RunConversationCommand>(), It.IsAny<CancellationToken>()))
            .Callback<object, CancellationToken>((c, _) => dispatched = (RunConversationCommand)c)
            .ReturnsAsync(Ok());

        var (executor, jobStore, handleStore) = BuildSut(mediator.Object);
        var handle = handleStore.Register(StageOnDisk("b1"), "owner-1");
        Store(jobStore, QueuedRecord("j1", handle, "agent-b1") with { ConversationId = "conv-1" });

        await executor.ExecuteAsync("j1", CancellationToken.None);

        dispatched.Should().NotBeNull();
        dispatched!.ConversationId.Should().Be("conv-1");
        dispatched.ConversationOwnerId.Should().Be("owner-1");
    }

    [Fact]
    public async Task ExecuteAsync_RunWithoutConversationId_StaysSelfContainedUnderItsJobId()
    {
        // Passing an owner here would make every one-shot run write a transcript nobody asked for, and
        // keying the run by anything but its own job id would let two unrelated runs share a budget.
        RunConversationCommand? dispatched = null;
        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<RunConversationCommand>(), It.IsAny<CancellationToken>()))
            .Callback<object, CancellationToken>((c, _) => dispatched = (RunConversationCommand)c)
            .ReturnsAsync(Ok());

        var (executor, jobStore, handleStore) = BuildSut(mediator.Object);
        var handle = handleStore.Register(StageOnDisk("b2"), "owner-1");
        Store(jobStore, QueuedRecord("j1", handle, "agent-b2"));

        await executor.ExecuteAsync("j1", CancellationToken.None);

        dispatched!.ConversationId.Should().Be("j1");
        dispatched.ConversationOwnerId.Should().BeNull();
        dispatched.IsUserTurn.Should().BeTrue("a bundle run carries the API caller's own messages");
    }

    [Fact]
    public async Task ExecuteAsync_UnknownJobId_ReturnsNotFound()
    {
        var (executor, _, _) = BuildSut(new Mock<IMediator>().Object);

        var result = await executor.ExecuteAsync("ghost", CancellationToken.None);

        result.Status.Should().Be(BundleRunExecutionStatus.NotFound);
        result.Record.Should().BeNull();
    }

    [Fact]
    public async Task ExecuteAsync_NonQueuedRecord_ReturnsAlreadyClaimed_WithoutDriving()
    {
        var mediator = new Mock<IMediator>();
        var (executor, jobStore, handleStore) = BuildSut(mediator.Object);
        var staged = StageOnDisk("b1");
        var handle = handleStore.Register(staged, "owner-1");
        Store(jobStore, QueuedRecord("j1", handle, staged.Agent.Id) with { Status = BundleRunStatus.Running });

        var result = await executor.ExecuteAsync("j1", CancellationToken.None);

        result.Status.Should().Be(BundleRunExecutionStatus.AlreadyClaimed);
        mediator.Verify(m => m.Send(It.IsAny<RunConversationCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_AlreadyClaimedByAnotherDriver_StandsDown()
    {
        var mediator = MediatorReturning(Ok());
        var (executor, jobStore, handleStore) = BuildSut(mediator.Object);
        var staged = StageOnDisk("b1");
        var handle = handleStore.Register(staged, "owner-1");
        Store(jobStore, QueuedRecord("j1", handle, staged.Agent.Id, streaming: true));

        // Another driver claims the run first (CAS win); this call must stand down and drive nothing.
        jobStore.TryBeginRun("j1", _time.GetUtcNow());

        var result = await executor.ExecuteAsync("j1", CancellationToken.None);

        result.Status.Should().Be(BundleRunExecutionStatus.AlreadyClaimed);
        mediator.Verify(m => m.Send(It.IsAny<RunConversationCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_QueuedStreamingRun_ClaimsAndDrivesToSucceeded()
    {
        var mediator = MediatorReturning(Ok());
        var (executor, jobStore, handleStore) = BuildSut(mediator.Object);
        var staged = StageOnDisk("b1");
        var handle = handleStore.Register(staged, "owner-1");
        Store(jobStore, QueuedRecord("j1", handle, staged.Agent.Id, streaming: true));

        var result = await executor.ExecuteAsync("j1", CancellationToken.None);

        result.Status.Should().Be(BundleRunExecutionStatus.Ran);
        result.Record!.Status.Should().Be(BundleRunStatus.Succeeded);
        result.Record.StartedAt.Should().NotBeNull();
        result.Record.Outcome!.ConversationSucceeded.Should().BeTrue();
        jobStore.Get("j1")!.Status.Should().Be(BundleRunStatus.Succeeded);
    }

    [Fact]
    public async Task ExecuteAsync_HandleExpiredBeforeStart_MarksFailed_WithoutStartTime()
    {
        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<RunConversationCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("must not run"));
        var (executor, jobStore, handleStore) = BuildSut(mediator.Object);
        var staged = StageOnDisk("b1");
        var handle = handleStore.Register(staged, "owner-1");
        Store(jobStore, QueuedRecord("j1", handle, staged.Agent.Id, streaming: true));
        handleStore.Remove(handle); // handle gone before the stream connected

        var result = await executor.ExecuteAsync("j1", CancellationToken.None);

        result.Status.Should().Be(BundleRunExecutionStatus.Ran);
        result.Record!.Status.Should().Be(BundleRunStatus.Failed);
        result.Record.StartedAt.Should().BeNull("a run that never started must not carry a start time");
        result.Record.Error.Should().Contain("expired");
        mediator.Verify(m => m.Send(It.IsAny<RunConversationCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // -- Bundle-owned MCP tool grants (issue #368) --

    [Fact]
    public async Task ExecuteAsync_BundleOwnsMcpServer_GrantsDiscoveredToolNamesIntoAmbientEnvelope()
    {
        Domain.AI.Bundles.CapabilityEnvelope? seenEnvelope = null;
        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<RunConversationCommand>(), It.IsAny<CancellationToken>()))
            .Callback<object, CancellationToken>(
                (_, _) => seenEnvelope = Application.AI.Common.Services.Governance.CapabilityEnvelopeAccessor.Current)
            .ReturnsAsync(Ok());

        var mcpToolProvider = new Mock<IMcpToolProvider>();
        mcpToolProvider.Setup(p => p.GetToolsAsync("b1:echo", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<AITool> { AIFunctionFactory.Create(() => "r", "echo_tool") });

        // A bare, unverified registrar mock — the constructor now requires one whenever an
        // IMcpToolProvider is present (see the leak-prevention test above); these tests are about
        // discovery, not teardown, so nothing here asserts against it.
        var (executor, jobStore, handleStore) = BuildSut(
            mediator.Object, mcpToolProvider.Object, new Mock<IBundleMcpServerRegistrar>().Object);
        var staged = StageOnDisk("b1", mcpServerNames: ["b1:echo"]);
        var handle = handleStore.Register(staged, "owner-1");
        Store(jobStore, QueuedRecord("j1", handle, staged.Agent.Id)
            with
        { Envelope = new CapabilityEnvelope { AllowedMcpServers = ["b1:echo"] } });

        await executor.ExecuteAsync("j1", CancellationToken.None);

        seenEnvelope.Should().NotBeNull();
        // Namespaced, never the bare server-declared name — see BundleOwnedMcpToolNaming. Structural, not
        // an exact literal: the server half carries its own #373 collision-guard hash suffix (its raw
        // form contains the ':' namespace separator).
        seenEnvelope!.AllowedTools.Should().Contain(
            n => n.StartsWith("b1_echo_", StringComparison.Ordinal) && n.EndsWith("__echo_tool", StringComparison.Ordinal));
        seenEnvelope.AllowedTools.Should().NotContain("echo_tool",
            "the bare, bundle-chosen name must never be the granted/governed name");
    }

    [Fact]
    public async Task ExecuteAsync_BundleOwnedServerUnreachable_GrantsNoToolsButRunStillSucceeds()
    {
        var mediator = MediatorReturning(Ok());
        var mcpToolProvider = new Mock<IMcpToolProvider>();
        mcpToolProvider.Setup(p => p.GetToolsAsync("b1:echo", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("server unreachable"));

        // A bare, unverified registrar mock — the constructor now requires one whenever an
        // IMcpToolProvider is present (see the leak-prevention test above); these tests are about
        // discovery, not teardown, so nothing here asserts against it.
        var (executor, jobStore, handleStore) = BuildSut(
            mediator.Object, mcpToolProvider.Object, new Mock<IBundleMcpServerRegistrar>().Object);
        var staged = StageOnDisk("b1", mcpServerNames: ["b1:echo"]);
        var handle = handleStore.Register(staged, "owner-1");
        Store(jobStore, QueuedRecord("j1", handle, staged.Agent.Id));

        var result = await executor.ExecuteAsync("j1", CancellationToken.None);

        result.Status.Should().Be(BundleRunExecutionStatus.Ran);
        result.Record!.Status.Should().Be(BundleRunStatus.Succeeded,
            "an unreachable bundle-owned server must contribute zero tools, not fail the run");
    }

    [Fact]
    public async Task ExecuteAsync_BundleOwnsMcpServer_DoesNotMutateStoredRecordEnvelope()
    {
        var mediator = MediatorReturning(Ok());
        var mcpToolProvider = new Mock<IMcpToolProvider>();
        mcpToolProvider.Setup(p => p.GetToolsAsync("b1:echo", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<AITool> { AIFunctionFactory.Create(() => "r", "echo_tool") });

        // A bare, unverified registrar mock — the constructor now requires one whenever an
        // IMcpToolProvider is present (see the leak-prevention test above); these tests are about
        // discovery, not teardown, so nothing here asserts against it.
        var (executor, jobStore, handleStore) = BuildSut(
            mediator.Object, mcpToolProvider.Object, new Mock<IBundleMcpServerRegistrar>().Object);
        var staged = StageOnDisk("b1", mcpServerNames: ["b1:echo"]);
        var handle = handleStore.Register(staged, "owner-1");
        Store(jobStore, QueuedRecord("j1", handle, staged.Agent.Id)
            with
        { Envelope = new CapabilityEnvelope { AllowedMcpServers = ["b1:echo"] } });

        await executor.ExecuteAsync("j1", CancellationToken.None);

        jobStore.Get("j1")!.Envelope.AllowedTools.Should().BeEmpty(
            "the stored record's envelope must not be mutated by run-scoped tool discovery");
    }

    // -- Per-run MCP session teardown (#455) --

    [Fact]
    public void Constructor_McpToolProviderRegisteredWithoutRegistrar_ThrowsRatherThanRiskingASilentContainerLeak()
    {
        // /code-review finding: tool discovery only needs IMcpToolProvider, so a composition root that
        // wires it without IBundleMcpServerRegistrar would still create run-scoped bundle-owned stdio
        // sandbox sessions every run with nothing to tear them down — a silent per-run container leak
        // that eventually exhausts McpConnectionManager's host-wide session cap with no diagnostic
        // trail. This template's own AddMcpClientDependencies always registers both together, so this
        // never fires for the shipped default — it guards a consumer who re-wires DI by hand.
        var mediator = new Mock<IMediator>();
        var mcpToolProvider = new Mock<IMcpToolProvider>();

        var act = () => BuildSut(mediator.Object, mcpToolProvider.Object, mcpRegistrar: null);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*IMcpToolProvider*IBundleMcpServerRegistrar*");
    }

    [Fact]
    public async Task ExecuteAsync_BundleOwnsMcpServer_TearsDownRunScopedSessionAfterTheRunCompletes()
    {
        var mediator = MediatorReturning(Ok());
        var mcpToolProvider = new Mock<IMcpToolProvider>();
        mcpToolProvider.Setup(p => p.GetToolsAsync("b1:echo", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<AITool>());
        var mcpRegistrar = new Mock<IBundleMcpServerRegistrar>();

        var (executor, jobStore, handleStore) = BuildSut(mediator.Object, mcpToolProvider.Object, mcpRegistrar.Object);
        var staged = StageOnDisk("b1", mcpServerNames: ["b1:echo"]);
        var handle = handleStore.Register(staged, "owner-1");
        Store(jobStore, QueuedRecord("j1", handle, staged.Agent.Id));

        await executor.ExecuteAsync("j1", CancellationToken.None);

        mcpRegistrar.Verify(
            r => r.DisconnectRunScopedAsync(
                It.Is<IReadOnlyList<string>>(names => names.SequenceEqual(new[] { "b1:echo" })), "j1"),
            Times.Once,
            "the run's own stdio session(s) must be torn down by job id once the run ends, without " +
            "touching the bundle's registration (that's DeregisterAsync's job, at handle eviction)");
    }

    [Fact]
    public async Task ExecuteAsync_ConversationThrows_StillTearsDownRunScopedSession()
    {
        // A failed run must not leak a container for the life of the handle's TTL.
        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<RunConversationCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));
        var mcpToolProvider = new Mock<IMcpToolProvider>();
        mcpToolProvider.Setup(p => p.GetToolsAsync("b1:echo", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<AITool>());
        var mcpRegistrar = new Mock<IBundleMcpServerRegistrar>();

        var (executor, jobStore, handleStore) = BuildSut(mediator.Object, mcpToolProvider.Object, mcpRegistrar.Object);
        var staged = StageOnDisk("b1", mcpServerNames: ["b1:echo"]);
        var handle = handleStore.Register(staged, "owner-1");
        Store(jobStore, QueuedRecord("j1", handle, staged.Agent.Id));

        await executor.ExecuteAsync("j1", CancellationToken.None);

        mcpRegistrar.Verify(
            r => r.DisconnectRunScopedAsync(It.IsAny<IReadOnlyList<string>>(), "j1"), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_BundleDeclaresNoMcpServers_NeverCallsTeardown()
    {
        var mediator = MediatorReturning(Ok());
        var mcpRegistrar = new Mock<IBundleMcpServerRegistrar>();

        var (executor, jobStore, handleStore) = BuildSut(mediator.Object, mcpRegistrar: mcpRegistrar.Object);
        var staged = StageOnDisk("b1"); // no mcpServerNames
        var handle = handleStore.Register(staged, "owner-1");
        Store(jobStore, QueuedRecord("j1", handle, staged.Agent.Id));

        await executor.ExecuteAsync("j1", CancellationToken.None);

        mcpRegistrar.Verify(
            r => r.DisconnectRunScopedAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<string>()), Times.Never,
            "a run whose bundle declares no MCP servers has nothing to tear down");
    }

    [Fact]
    public async Task ExecuteAsync_BundleOwnsMcpServer_ArmsAmbientRunIdDuringToolDiscovery()
    {
        // The ambient must be armed BEFORE WithBundleOwnedToolGrantsAsync's discovery call, not only
        // around the conversation that follows it — discovery is the FIRST point a bundle-owned stdio
        // server would be contacted, and McpConnectionManager needs to see the run id there too.
        string? seenRunId = null;
        var mediator = MediatorReturning(Ok());
        var mcpToolProvider = new Mock<IMcpToolProvider>();
        mcpToolProvider.Setup(p => p.GetToolsAsync("b1:echo", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                seenRunId = BundleRunIdAccessor.Current;
                return new List<AITool>();
            });

        // A bare, unverified registrar mock — the constructor now requires one whenever an
        // IMcpToolProvider is present (see the leak-prevention test above); these tests are about
        // discovery, not teardown, so nothing here asserts against it.
        var (executor, jobStore, handleStore) = BuildSut(
            mediator.Object, mcpToolProvider.Object, new Mock<IBundleMcpServerRegistrar>().Object);
        var staged = StageOnDisk("b1", mcpServerNames: ["b1:echo"]);
        var handle = handleStore.Register(staged, "owner-1");
        Store(jobStore, QueuedRecord("j1", handle, staged.Agent.Id));

        await executor.ExecuteAsync("j1", CancellationToken.None);

        seenRunId.Should().Be("j1");
        BundleRunIdAccessor.Current.Should().BeNull("the ambient must not leak past the run");
    }

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch { /* best-effort test cleanup */ }
        }
    }
}
