using Application.Common.Logging;
using Domain.Common.Config;
using System.IO.Pipes;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Application.Common.Tests.Logging;

/// <summary>
/// Integration tests for <see cref="NamedPipeLoggerProvider"/> covering
/// lifecycle management, logger creation, message queuing, and dispose behavior.
/// </summary>
public sealed class NamedPipeLoggerProviderTests
{
    internal static IOptionsMonitor<LoggingConfig> CreateConfig(string pipeName = "test-pipe")
    {
        var mock = new Mock<IOptionsMonitor<LoggingConfig>>();
        mock.Setup(m => m.CurrentValue).Returns(new LoggingConfig { PipeName = pipeName });
        return mock.Object;
    }

    [Fact]
    public void Log_AfterTheProviderIsDisposed_IsDroppedWithoutThrowing()
    {
        // The host logs "Hosting stopped" at Debug after its logger providers are disposed. A logger that throws then
        // fails the host's shutdown, which surfaced as a test-class cleanup failure in CI (#945).
        var provider = new NamedPipeLoggerProvider(CreateConfig($"disposed-{Guid.NewGuid():N}"));
        var logger = provider.CreateLogger("TestCategory");
        provider.Dispose();

        var act = () => logger.LogInformation("written after dispose");

        act.Should().NotThrow();
    }

    [Fact]
    public void CreateLogger_ReturnsNonNullLogger()
    {
        using var provider = new NamedPipeLoggerProvider(CreateConfig());

        var logger = provider.CreateLogger("TestCategory");

        logger.Should().NotBeNull();
    }

    [Fact]
    public void CreateLogger_SameCategory_ReturnsSameInstance()
    {
        using var provider = new NamedPipeLoggerProvider(CreateConfig());

        var logger1 = provider.CreateLogger("TestCategory");
        var logger2 = provider.CreateLogger("TestCategory");

        logger1.Should().BeSameAs(logger2);
    }

    [Fact]
    public void CreateLogger_DifferentCategories_ReturnsDifferentInstances()
    {
        using var provider = new NamedPipeLoggerProvider(CreateConfig());

        var logger1 = provider.CreateLogger("Category.A");
        var logger2 = provider.CreateLogger("Category.B");

        logger1.Should().NotBeSameAs(logger2);
    }

    [Fact]
    public void Dispose_DoesNotThrow()
    {
        var provider = new NamedPipeLoggerProvider(CreateConfig());

        var act = () => provider.Dispose();

        act.Should().NotThrow();
    }

    [Fact]
    public void Dispose_CalledMultipleTimes_DoesNotThrow()
    {
        var provider = new NamedPipeLoggerProvider(CreateConfig());

        var act = () =>
        {
            provider.Dispose();
            provider.Dispose();
        };

        act.Should().NotThrow();
    }

    [Fact]
    public void CreateLogger_WithScopeProvider_DoesNotThrow()
    {
        var scopeProvider = new Mock<IExternalScopeProvider>();
        using var provider = new NamedPipeLoggerProvider(CreateConfig(), scopeProvider.Object);

        var logger = provider.CreateLogger("ScopedCategory");

        logger.Should().NotBeNull();
    }

    [Fact]
    public void WriteMessage_NonBlocking_DoesNotThrow()
    {
        using var provider = new NamedPipeLoggerProvider(CreateConfig());

        // WriteMessage is internal but we can test via logger.Log
        var logger = provider.CreateLogger("TestCategory");
        var act = () => logger.LogInformation("Test message");

        act.Should().NotThrow();
    }

    [Fact]
    public void CreateLogger_AfterDispose_StillReturnsInstance()
    {
        // Logger provider doesn't throw on CreateLogger after dispose;
        // the loggers just silently fail to write
        var provider = new NamedPipeLoggerProvider(CreateConfig());
        provider.Dispose();

        var act = () => provider.CreateLogger("PostDispose");

        act.Should().NotThrow();
    }

    [Fact]
    public void Dispose_WorkerOutlivesTheJoinWritingToAStalledClient_WorkerExitsCleanlyAndReleasesThePipe()
    {
        // A log viewer that connects and stops reading blocks the worker inside a write that cancellation cannot
        // interrupt, so Dispose's bounded join times out. When the viewer goes away the worker resumes after
        // Dispose has returned. If Dispose freed the worker's token source and queue, the worker's next touch of
        // them throws on a dedicated thread and kills the whole test process. The worker must instead finish and
        // release the pipe.
        var pipeName = $"stalled-{Guid.NewGuid():N}";
        var provider = new NamedPipeLoggerProvider(CreateConfig(pipeName));
        var client = new NamedPipeClientStream(".", pipeName, PipeDirection.In);
        try
        {
            client.Connect(5000);

            // Far more than any pipe or Unix-socket buffer, so the worker blocks mid-write on every platform.
            var logger = provider.CreateLogger("Stall");
            var oneLine = new string('x', 64 * 1024);
            for (var i = 0; i < 64; i++)
                logger.LogWarning("{Line}", oneLine);
            Thread.Sleep(500);
        }
        finally
        {
            // Order matters: Dispose while the worker is still blocked, then release it by dropping the client.
            provider.Dispose();
            client.Dispose();
        }

        CanServe(pipeName, TimeSpan.FromSeconds(10)).Should().BeTrue(
            "the worker should exit and dispose its pipe once its blocked write fails");
    }

    private static bool CanServe(string pipeName, TimeSpan within)
    {
        var deadline = DateTime.UtcNow + within;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var probe = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1);
                return true;
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
        }

        return false;
    }
}
