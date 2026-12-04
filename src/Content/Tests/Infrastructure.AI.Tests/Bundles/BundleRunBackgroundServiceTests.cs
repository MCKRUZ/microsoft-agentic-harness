using System.Collections.Concurrent;
using Application.AI.Common.Interfaces.Agent;
using Application.AI.Common.Interfaces.Bundles;
using Application.AI.Common.Interfaces.KnowledgeGraph;
using Application.AI.Common.Services.Bundles;
using Application.AI.Common.Services.Governance;
using Application.Core.CQRS.Agents.RunConversation;
using Domain.AI.Agents;
using Domain.AI.Bundles;
using Domain.AI.Governance;
using Domain.Common.Config;
using FluentAssertions;
using Infrastructure.AI.Bundles;
using Infrastructure.AI.KnowledgeGraph.Scoping;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests.Bundles;

/// <summary>
/// Tests for <see cref="BundleRunBackgroundService"/>: it drains the queue, re-arms the capability envelope
/// and ephemeral-agent overlay on its detached thread, drives the conversation, pins the staging directory
/// against the sweeper for the run's duration, and records the terminal outcome.
/// </summary>
public sealed class BundleRunBackgroundServiceTests : IDisposable
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 7, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly List<string> _tempDirs = [];

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private AppConfig Config(int? maxConcurrentDispatchedBundleRuns = null)
    {
        var cfg = new AppConfig();
        cfg.AI.BundleExecution.HandleTtl = Ttl;
        cfg.AI.BundleExecution.RunRecordTtl = Ttl;
        if (maxConcurrentDispatchedBundleRuns is { } degree)
            cfg.AI.BundleExecution.MaxConcurrentDispatchedBundleRuns = degree;
        return cfg;
    }

    private StagedBundle StageOnDisk(string bundleId, out string dir)
    {
        dir = Path.Combine(Path.GetTempPath(), "bundle-dispatch-tests", bundleId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "AGENT.md"), "# agent");
        _tempDirs.Add(dir);

        return new StagedBundle
        {
            BundleId = bundleId,
            StagedRootDirectory = dir,
            Agent = new AgentDefinition { Id = "agent-" + bundleId, Name = "Agent " + bundleId }
        };
    }

    private static ConversationResult SampleResult() => new()
    {
        Success = true,
        Turns = [new TurnSummary { TurnNumber = 1, UserMessage = "hi", AgentResponse = "hello" }],
        FinalResponse = "hello",
        TotalToolInvocations = 2
    };

    /// <summary>
    /// Builds the dispatcher wired to the real in-memory queue/stores and a scope factory whose IMediator is
    /// <paramref name="mediator"/>, so a test controls exactly what the conversation returns (or does).
    /// </summary>
    private (BundleRunBackgroundService Service,
             InMemoryBundleRunDispatchQueue Queue,
             InMemoryBundleRunJobStore JobStore,
             InMemoryBundleHandleStore HandleStore)
        BuildSut(IMediator mediator, int? maxConcurrentDispatchedBundleRuns = null, bool registerScopeWriter = true)
    {
        var monitor = new StaticOptionsMonitor<AppConfig>(Config(maxConcurrentDispatchedBundleRuns));
        var queue = new InMemoryBundleRunDispatchQueue();
        var jobStore = new InMemoryBundleRunJobStore(monitor, _time);
        var handleStore = new InMemoryBundleHandleStore(monitor, _time, NullLogger<InMemoryBundleHandleStore>.Instance);

        var services = new ServiceCollection();
        services.AddSingleton(mediator);
        if (registerScopeWriter)
            services.AddScoped<IKnowledgeScopeWriter>(_ => NewScopeAccessor());
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var executor = new BundleRunExecutor(
            jobStore, handleStore, scopeFactory, _time, NullLogger<BundleRunExecutor>.Instance);
        var service = new BundleRunBackgroundService(
            queue, executor, monitor, NullLogger<BundleRunBackgroundService>.Instance);

        return (service, queue, jobStore, handleStore);
    }

    private BundleRunRecord QueuedRecord(string jobId, string handle, string agentId, CapabilityEnvelope envelope) => new()
    {
        JobId = jobId,
        Handle = handle,
        OwnerId = "owner-1",
        AgentName = agentId,
        UserMessages = ["hello"],
        MaxTurns = 3,
        Envelope = envelope,
        Status = BundleRunStatus.Queued,
        CreatedAt = _time.GetUtcNow()
    };

    /// <summary>
    /// The real accessor, not a fake: its identity lives in an ambient async-local, so reading it from the
    /// conversation proves the identity actually reached the code the run executes, not merely that a
    /// setter was called.
    /// </summary>
    private KnowledgeScopeAccessor NewScopeAccessor() =>
        new(Mock.Of<IAgentExecutionContext>(), new StaticOptionsMonitor<AppConfig>(Config()));

    private static async Task WaitForAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(10);
        }
        throw new TimeoutException($"Predicate did not become true within {timeout.TotalMilliseconds}ms.");
    }

    [Fact]
    public async Task Dispatch_RunsConversationUnderArmedEnvelopeAndOverlay_MarksSucceeded()
    {
        CapabilityEnvelope? seenEnvelope = null;
        EphemeralAgentOverlay? seenOverlay = null;

        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<RunConversationCommand>(), It.IsAny<CancellationToken>()))
            .Returns((RunConversationCommand _, CancellationToken _) =>
            {
                // Captured INSIDE Send: proves both ambients are armed for the duration of the conversation.
                seenEnvelope = CapabilityEnvelopeAccessor.Current;
                seenOverlay = EphemeralAgentOverlayAccessor.Current;
                return Task.FromResult(SampleResult());
            });

        var (service, queue, jobStore, handleStore) = BuildSut(mediator.Object);
        var staged = StageOnDisk("b1", out _);
        var handle = handleStore.Register(staged, "owner-1");
        var envelope = new CapabilityEnvelope { AllowedTools = ["read_file"], AutonomyCeiling = AutonomyLevel.Autonomous };
        jobStore.TryCreate(QueuedRecord("j1", handle, staged.Agent.Id, envelope), int.MaxValue);
        await queue.EnqueueAsync("j1", CancellationToken.None);

        _ = service.StartAsync(CancellationToken.None);
        await WaitForAsync(() => jobStore.Get("j1")?.IsTerminal == true, TimeSpan.FromSeconds(2));
        await service.StopAsync(CancellationToken.None);

        seenEnvelope.Should().BeSameAs(envelope);
        seenOverlay.Should().NotBeNull();
        seenOverlay!.Agent.Id.Should().Be(staged.Agent.Id);

        var record = jobStore.Get("j1")!;
        record.Status.Should().Be(BundleRunStatus.Succeeded);
        record.StartedAt.Should().NotBeNull();
        record.CompletedAt.Should().NotBeNull();
        record.Outcome.Should().NotBeNull();
        record.Outcome!.ConversationSucceeded.Should().BeTrue();
        record.Outcome.FinalResponse.Should().Be("hello");
        record.Outcome.TotalToolInvocations.Should().Be(2);

        // The ambient must NOT leak past the run.
        CapabilityEnvelopeAccessor.Current.Should().BeNull();
        EphemeralAgentOverlayAccessor.Current.Should().BeNull();
    }

    [Fact]
    public async Task Dispatch_QueuedRun_RunsAsTheCallerWhoStartedIt_IncludingWorkItLeavesRunningInTheBackground()
    {
        // A queued run reaches this worker through a channel that carries only its job id, so nothing of
        // the request that started it is ambient here. Without restoring the caller, every knowledge write
        // the run makes is attributed to no user and the default tenant. The post-turn writers (skill
        // evidence, conversation memory) also run on a task the turn leaves behind, so the identity has to
        // reach that task too, even after the run itself has finished.
        var reader = NewScopeAccessor();
        (string? UserId, string? TenantId)? duringRun = null;
        var releaseBackground = new TaskCompletionSource();
        Task<(string? UserId, string? TenantId)>? background = null;

        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<RunConversationCommand>(), It.IsAny<CancellationToken>()))
            .Returns((RunConversationCommand _, CancellationToken _) =>
            {
                duringRun = (reader.UserId, reader.TenantId);
                background = Task.Run(async () =>
                {
                    await releaseBackground.Task;
                    return (reader.UserId, reader.TenantId);
                });
                return Task.FromResult(SampleResult());
            });

        var (service, queue, jobStore, handleStore) = BuildSut(mediator.Object);
        var staged = StageOnDisk("b-identity", out _);
        var handle = handleStore.Register(staged, "owner-1");
        jobStore.TryCreate(
            QueuedRecord("j1", handle, staged.Agent.Id, new CapabilityEnvelope()) with { TenantId = "tenant-a" },
            int.MaxValue);
        await queue.EnqueueAsync("j1", CancellationToken.None);

        _ = service.StartAsync(CancellationToken.None);
        await WaitForAsync(() => jobStore.Get("j1")?.IsTerminal == true, TimeSpan.FromSeconds(2));
        await service.StopAsync(CancellationToken.None);
        releaseBackground.SetResult();

        jobStore.Get("j1")!.Status.Should().Be(BundleRunStatus.Succeeded);
        duringRun.Should().Be(("owner-1", "tenant-a"));
        (await background!).Should().Be(("owner-1", "tenant-a"));
    }

    [Fact]
    public async Task Dispatch_TwoQueuedRunsFromDifferentCallers_EachRunsAsItsOwnCaller()
    {
        // One worker drains every caller's runs. Identity armed once for the worker, or left over from the
        // previous job, would run the second caller's conversation as the first caller.
        var reader = NewScopeAccessor();
        var seen = new ConcurrentDictionary<string, (string? UserId, string? TenantId)>();

        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<RunConversationCommand>(), It.IsAny<CancellationToken>()))
            .Returns((RunConversationCommand command, CancellationToken _) =>
            {
                seen[command.ConversationId!] = (reader.UserId, reader.TenantId);
                return Task.FromResult(SampleResult());
            });

        var (service, queue, jobStore, handleStore) = BuildSut(mediator.Object, maxConcurrentDispatchedBundleRuns: 1);
        var stagedA = StageOnDisk("b-caller-a", out _);
        var stagedB = StageOnDisk("b-caller-b", out _);
        var handleA = handleStore.Register(stagedA, "owner-a");
        var handleB = handleStore.Register(stagedB, "owner-b");
        jobStore.TryCreate(
            QueuedRecord("ja", handleA, stagedA.Agent.Id, new CapabilityEnvelope()) with { OwnerId = "owner-a", TenantId = "tenant-a" },
            int.MaxValue);
        jobStore.TryCreate(
            QueuedRecord("jb", handleB, stagedB.Agent.Id, new CapabilityEnvelope()) with { OwnerId = "owner-b", TenantId = "tenant-b" },
            int.MaxValue);
        await queue.EnqueueAsync("ja", CancellationToken.None);
        await queue.EnqueueAsync("jb", CancellationToken.None);

        _ = service.StartAsync(CancellationToken.None);
        await WaitForAsync(
            () => jobStore.Get("ja")?.IsTerminal == true && jobStore.Get("jb")?.IsTerminal == true,
            TimeSpan.FromSeconds(2));
        await service.StopAsync(CancellationToken.None);

        seen.Should().BeEquivalentTo(new Dictionary<string, (string?, string?)>
        {
            ["ja"] = ("owner-a", "tenant-a"),
            ["jb"] = ("owner-b", "tenant-b")
        });
    }

    [Fact]
    public async Task Dispatch_HostWithoutAScopeWriter_FailsTheRunWithoutRunningIt()
    {
        // A host that cannot say who a run is acting for must not run it: unscoped, it would act as no one,
        // which the knowledge stores read as the shared default tenant.
        var mediator = new Mock<IMediator>();
        var (service, queue, jobStore, handleStore) = BuildSut(mediator.Object, registerScopeWriter: false);
        var staged = StageOnDisk("b-no-writer", out _);
        var handle = handleStore.Register(staged, "owner-1");
        jobStore.TryCreate(QueuedRecord("j1", handle, staged.Agent.Id, new CapabilityEnvelope()), int.MaxValue);
        await queue.EnqueueAsync("j1", CancellationToken.None);

        _ = service.StartAsync(CancellationToken.None);
        await WaitForAsync(() => jobStore.Get("j1")?.IsTerminal == true, TimeSpan.FromSeconds(2));
        await service.StopAsync(CancellationToken.None);

        var record = jobStore.Get("j1")!;
        record.Status.Should().Be(BundleRunStatus.Failed);
        record.Error.Should().Be("This host cannot establish the run's identity.");
        record.StartedAt.Should().BeNull("a run that never started carries no start time");
        mediator.Verify(m => m.Send(It.IsAny<RunConversationCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Dispatch_PinsStagingDirectory_ForDurationOfRun()
    {
        var dirExistedDuringRun = false;
        var sweepDuringRun = -1;

        InMemoryBundleHandleStore? handleStoreRef = null;
        string? dirRef = null;

        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<RunConversationCommand>(), It.IsAny<CancellationToken>()))
            .Returns((RunConversationCommand _, CancellationToken _) =>
            {
                // While the run is executing, expire the clock and sweep: the pinned directory must survive.
                _time.Advance(Ttl + TimeSpan.FromMinutes(5));
                sweepDuringRun = handleStoreRef!.SweepExpired();
                dirExistedDuringRun = Directory.Exists(dirRef!);
                return Task.FromResult(SampleResult());
            });

        var (service, queue, jobStore, handleStore) = BuildSut(mediator.Object);
        handleStoreRef = handleStore;
        var staged = StageOnDisk("b1", out var dir);
        dirRef = dir;
        var handle = handleStore.Register(staged, "owner-1");
        jobStore.TryCreate(QueuedRecord("j1", handle, staged.Agent.Id, new CapabilityEnvelope()), int.MaxValue);
        await queue.EnqueueAsync("j1", CancellationToken.None);

        _ = service.StartAsync(CancellationToken.None);
        await WaitForAsync(() => jobStore.Get("j1")?.IsTerminal == true, TimeSpan.FromSeconds(2));
        await service.StopAsync(CancellationToken.None);

        sweepDuringRun.Should().Be(0, "a leased handle is pinned against the sweeper");
        dirExistedDuringRun.Should().BeTrue("the staging directory must survive while the run reads its skills");

        // Releasing the lease slides the TTL forward (a completed run is a use), so the handle survives the
        // immediate sweep; advance past the fresh TTL and it becomes reclaimable and its directory is deleted.
        handleStore.SweepExpired().Should().Be(0);
        Directory.Exists(dir).Should().BeTrue();
        _time.Advance(Ttl + TimeSpan.FromMinutes(1));
        handleStore.SweepExpired().Should().Be(1);
        Directory.Exists(dir).Should().BeFalse();
    }

    [Fact]
    public async Task Dispatch_HandleExpiredBeforePickup_MarksFailed()
    {
        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<RunConversationCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("should not run"));

        var (service, queue, jobStore, handleStore) = BuildSut(mediator.Object);
        var staged = StageOnDisk("b1", out _);
        var handle = handleStore.Register(staged, "owner-1");
        jobStore.TryCreate(QueuedRecord("j1", handle, staged.Agent.Id, new CapabilityEnvelope()), int.MaxValue);
        // Remove the handle before the run is dispatched.
        handleStore.Remove(handle);
        await queue.EnqueueAsync("j1", CancellationToken.None);

        _ = service.StartAsync(CancellationToken.None);
        await WaitForAsync(() => jobStore.Get("j1")?.IsTerminal == true, TimeSpan.FromSeconds(2));
        await service.StopAsync(CancellationToken.None);

        var record = jobStore.Get("j1")!;
        record.Status.Should().Be(BundleRunStatus.Failed);
        record.Error.Should().Contain("expired");
        record.StartedAt.Should().BeNull("a run that never started must not carry a start time");
        mediator.Verify(m => m.Send(It.IsAny<RunConversationCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Dispatch_ConversationThrows_MarksFailed_WithScrubbedReason()
    {
        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<RunConversationCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("secret internal detail"));

        var (service, queue, jobStore, handleStore) = BuildSut(mediator.Object);
        var staged = StageOnDisk("b1", out _);
        var handle = handleStore.Register(staged, "owner-1");
        jobStore.TryCreate(QueuedRecord("j1", handle, staged.Agent.Id, new CapabilityEnvelope()), int.MaxValue);
        await queue.EnqueueAsync("j1", CancellationToken.None);

        _ = service.StartAsync(CancellationToken.None);
        await WaitForAsync(() => jobStore.Get("j1")?.IsTerminal == true, TimeSpan.FromSeconds(2));
        await service.StopAsync(CancellationToken.None);

        var record = jobStore.Get("j1")!;
        record.Status.Should().Be(BundleRunStatus.Failed);
        record.Error.Should().Be("bundle_run.unhandled_exception");
        record.Error.Should().NotContain("secret internal detail");
    }

    // -- Bounded parallelism (#449) --

    [Fact]
    public async Task Dispatch_RunsExecuteConcurrentlyUpToTheConfiguredDegree()
    {
        // Awaiting each run before dequeuing the next would make host-wide throughput exactly one, so
        // any caller's long-running conversation would head-of-line every other caller's.
        var running = 0;
        var peak = 0;
        using var release = new SemaphoreSlim(0, 3);

        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<RunConversationCommand>(), It.IsAny<CancellationToken>()))
            .Returns(async (RunConversationCommand _, CancellationToken _) =>
            {
                var now = Interlocked.Increment(ref running);
                InterlockedMax(ref peak, now);
                await release.WaitAsync();
                Interlocked.Decrement(ref running);
                return SampleResult();
            });

        var (service, queue, jobStore, handleStore) = BuildSut(mediator.Object, maxConcurrentDispatchedBundleRuns: 3);
        var staged = StageOnDisk("b1", out _);
        var handle = handleStore.Register(staged, "owner-1");
        for (var i = 0; i < 3; i++)
        {
            jobStore.TryCreate(QueuedRecord($"job-{i}", handle, staged.Agent.Id, new CapabilityEnvelope()), int.MaxValue);
            await queue.EnqueueAsync($"job-{i}", CancellationToken.None);
        }

        using var cts = new CancellationTokenSource();
        await service.StartAsync(cts.Token);

        for (var attempt = 0; attempt < 200 && Volatile.Read(ref peak) < 3; attempt++)
            await Task.Delay(10);

        release.Release(3);
        await cts.CancelAsync();
        await service.StopAsync(CancellationToken.None);

        peak.Should().Be(3, "the dispatcher must run up to its configured degree at once");
    }

    [Fact]
    public async Task Dispatch_NoMoreRunsExecuteAtOnceThanTheConfiguredDegree()
    {
        // The other half of the same property. Unbounded dispatch would let one burst of queued runs
        // start every job simultaneously, which is what the degree exists to prevent.
        var running = 0;
        var peak = 0;
        using var release = new SemaphoreSlim(0, 6);

        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<RunConversationCommand>(), It.IsAny<CancellationToken>()))
            .Returns(async (RunConversationCommand _, CancellationToken _) =>
            {
                var now = Interlocked.Increment(ref running);
                InterlockedMax(ref peak, now);
                await release.WaitAsync();
                Interlocked.Decrement(ref running);
                return SampleResult();
            });

        var (service, queue, jobStore, handleStore) = BuildSut(mediator.Object, maxConcurrentDispatchedBundleRuns: 2);
        var staged = StageOnDisk("b1", out _);
        var handle = handleStore.Register(staged, "owner-1");
        for (var i = 0; i < 6; i++)
        {
            jobStore.TryCreate(QueuedRecord($"job-{i}", handle, staged.Agent.Id, new CapabilityEnvelope()), int.MaxValue);
            await queue.EnqueueAsync($"job-{i}", CancellationToken.None);
        }

        using var cts = new CancellationTokenSource();
        await service.StartAsync(cts.Token);

        // Waits for dispatch to saturate rather than sleeping a fixed interval, then gives the loop a
        // brief window to overshoot if it is going to. All six jobs are already queued before the
        // service starts, so an unbounded loop would have all six running by the end of that window —
        // the recorded peak is what catches it.
        for (var attempt = 0; attempt < 200 && Volatile.Read(ref peak) < 2; attempt++)
            await Task.Delay(10);

        await Task.Delay(50);

        peak.Should().Be(2, "dispatch must reach the configured degree and must never exceed it");
        Volatile.Read(ref running).Should().BeLessThanOrEqualTo(2);

        release.Release(6);
        await cts.CancelAsync();
        await service.StopAsync(CancellationToken.None);
    }

    private static void InterlockedMax(ref int target, int candidate)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < candidate
               && Interlocked.CompareExchange(ref target, candidate, seen) != seen)
        {
            // Another thread moved the peak while we were deciding; re-read and try again.
        }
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
