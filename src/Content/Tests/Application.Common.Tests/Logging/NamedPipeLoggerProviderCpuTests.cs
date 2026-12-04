using System.Diagnostics;
using Application.Common.Logging;
using Domain.Common.Config;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Application.Common.Tests.Logging;

/// <summary>
/// Serialises tests that measure this process's CPU time, so a sibling test running in parallel cannot inflate the
/// measurement.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessCpuMeasurementCollection
{
    /// <summary>The collection name.</summary>
    public const string Name = "Process CPU measurement";
}

/// <summary>
/// Pins that a <see cref="NamedPipeLoggerProvider"/> whose pipe name is already served waits between attempts to
/// claim it instead of retrying in a tight loop.
/// </summary>
/// <remarks>
/// The pipe allows one server instance. Two harness hosts on one machine (or many test hosts in one test process)
/// share the default pipe name, so every provider after the first fails to create the pipe. Retrying that failure
/// with no pause burns a whole CPU core per extra provider for the life of the process, and enough of them starve
/// the scheduler so that a provider's worker cannot exit within <c>Dispose</c>'s bounded join.
/// </remarks>
[Collection(ProcessCpuMeasurementCollection.Name)]
public sealed class NamedPipeLoggerProviderCpuTests
{
    [Fact]
    public void Constructor_PipeNameAlreadyServed_WaitsInsteadOfSpinning()
    {
        var pipeName = $"busy-{Guid.NewGuid():N}";
        using var first = new NamedPipeLoggerProvider(CreateConfig(pipeName));
        Thread.Sleep(200);
        using var second = new NamedPipeLoggerProvider(CreateConfig(pipeName));
        Thread.Sleep(200);

        var process = Process.GetCurrentProcess();
        var before = process.TotalProcessorTime;
        Thread.Sleep(1000);
        process.Refresh();
        var used = process.TotalProcessorTime - before;

        used.Should().BeLessThan(TimeSpan.FromMilliseconds(400),
            "a provider that cannot claim its pipe should wait, not spin a core");
    }

    private static IOptionsMonitor<LoggingConfig> CreateConfig(string pipeName)
    {
        var mock = new Mock<IOptionsMonitor<LoggingConfig>>();
        mock.Setup(m => m.CurrentValue).Returns(new LoggingConfig { PipeName = pipeName });
        return mock.Object;
    }
}
