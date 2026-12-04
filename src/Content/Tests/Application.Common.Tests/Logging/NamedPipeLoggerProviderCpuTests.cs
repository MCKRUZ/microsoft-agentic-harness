using System.ComponentModel;
using System.Diagnostics;
using Application.Common.Logging;
using Domain.Common.Config;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Application.Common.Tests.Logging;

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
        // Measures only the threads that appear when the second provider starts, so leftover work from other tests
        // in the process cannot move the number. A spinning worker uses about a full second of CPU per second.
        var pipeName = $"busy-{Guid.NewGuid():N}";
        using var first = new NamedPipeLoggerProvider(CreateConfig(pipeName));
        Thread.Sleep(200);
        var threadsBefore = CpuByThread().Keys.ToHashSet();
        using var second = new NamedPipeLoggerProvider(CreateConfig(pipeName));
        Thread.Sleep(200);

        var start = CpuByThread().Where(t => !threadsBefore.Contains(t.Key)).ToDictionary();
        Thread.Sleep(1000);
        var end = CpuByThread();
        var busiest = start.Keys
            .Select(id => end.TryGetValue(id, out var cpu) ? cpu - start[id] : TimeSpan.Zero)
            .DefaultIfEmpty(TimeSpan.Zero)
            .Max();

        busiest.Should().BeLessThan(TimeSpan.FromMilliseconds(300),
            "a provider that cannot claim its pipe should wait, not spin a core");
    }

    private static Dictionary<int, TimeSpan> CpuByThread()
    {
        var cpu = new Dictionary<int, TimeSpan>();
        foreach (ProcessThread thread in Process.GetCurrentProcess().Threads)
        {
            try
            {
                cpu[thread.Id] = thread.TotalProcessorTime;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // The thread exited between the snapshot and the read.
            }
        }

        return cpu;
    }

    private static IOptionsMonitor<LoggingConfig> CreateConfig(string pipeName)
    {
        var mock = new Mock<IOptionsMonitor<LoggingConfig>>();
        mock.Setup(m => m.CurrentValue).Returns(new LoggingConfig { PipeName = pipeName });
        return mock.Object;
    }
}
