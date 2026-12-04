using System.Runtime.CompilerServices;
using Tests.Common;

namespace Presentation.ExecutionApi.Tests;

/// <summary>
/// Keeps the hosts this assembly boots from exporting telemetry to a real collector.
/// </summary>
/// <remarks>
/// The reasoning lives in <see cref="TestTelemetry"/>; the initializer has to be here because a module
/// initializer only runs when its own module loads, and this assembly boots hosts.
/// </remarks>
internal static class NoTelemetryExport
{
    [ModuleInitializer]
    internal static void Disable() => TestTelemetry.DisableExport();
}
