namespace Tests.Common;

/// <summary>
/// Keeps the hosts a test assembly boots from exporting telemetry.
/// </summary>
/// <remarks>
/// <para>
/// Every host defaults <c>Observability:Exporters:Otlp:Enabled</c> to <see langword="true"/>, so a host
/// a test boots (a <c>WebApplicationFactory</c>, or a <c>Program</c> that calls <c>GetServices</c>) would
/// send its spans and metrics to <c>http://localhost:4317</c>: into a developer's local dashboards when a
/// collector runs there, and into a refused connection when none does. On Windows a refused connection
/// costs about 2 seconds per address, so each host shutdown waited for it; 16 Execution API tests took
/// 18 s instead of 5 s on the machine where this was measured.
/// </para>
/// <para>
/// <strong>An environment variable, set from each assembly's own <c>[ModuleInitializer]</c></strong>, for
/// the reasons <see cref="TestStateRoot"/> gives: it is the one source every host reads ahead of
/// <c>appsettings.json</c>, and the consuming assembly's initializer is the only hook guaranteed to run
/// before that assembly boots a host.
/// </para>
/// <para>
/// It reaches only hosts that read environment variables, which every real host does. A test that
/// composes services from in-memory configuration or <c>new AppConfig()</c> does not see it, and sets the
/// key itself if it builds the telemetry providers. A test that wants export sets
/// <c>Exporters:Otlp:Enabled</c> explicitly, which wins.
/// </para>
/// </remarks>
public static class TestTelemetry
{
    /// <summary>The environment variable that binds to <c>AppConfig:Observability:Exporters:Otlp:Enabled</c>.</summary>
    public const string OtlpEnabledVariable = "AppConfig__Observability__Exporters__Otlp__Enabled";

    /// <summary>Turns OTLP export off for every host this process boots from now on.</summary>
    public static void DisableExport() => Environment.SetEnvironmentVariable(OtlpEnabledVariable, "false");
}
