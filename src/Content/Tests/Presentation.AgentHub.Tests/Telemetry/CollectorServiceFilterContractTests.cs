using System.Text.RegularExpressions;
using System.Xml.Linq;
using Domain.Common.Config.Observability;
using FluentAssertions;
using Tests.Common;
using Xunit;
using YamlDotNet.Serialization;

namespace Presentation.AgentHub.Tests.Telemetry;

/// <summary>
/// Pins the OTel collector's <c>filter/app_only</c> processor to the harness's real host names: every
/// host that emits telemetry must get through, and telemetry from other applications on the machine
/// must still be dropped.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why this exists.</strong> The filter once matched only <c>Presentation.AgentHub</c>, so the
/// console, EvalRunner, ExecutionApi and FoundryHost could export perfectly and still never reach Tempo
/// or Prometheus, with nothing anywhere reporting the drop.
/// </para>
/// <para>
/// <strong>Where the host list comes from.</strong> A <c>service.name</c> is the host's entry-assembly
/// name (<c>OpenTelemetryServiceCollectionExtensions.CreateResourceBuilder</c>). The expected set is read
/// from the repository rather than typed here, so adding a host fails this test instead of silently
/// losing that host's telemetry: every <c>Presentation.*</c> project whose <c>Program.cs</c> calls the
/// shared <c>GetServices</c> composition root (which wires the telemetry pipeline), plus every project
/// <see cref="ObservabilityConfig.WebTelemetryProjects"/> names by default as a telemetry host.
/// </para>
/// <para>
/// <strong>How the condition is evaluated.</strong> The collector evaluates an OTTL <c>IsMatch</c> with
/// Go's RE2 engine. This test lifts the pattern out of the OTTL string literal (undoing OTTL's
/// <c>\\</c> escaping; YAML single quotes leave backslashes untouched) and evaluates it with .NET's
/// engine, which agrees with RE2 on the literals, groups and alternation the filter uses. The engines
/// differ in one corner that cannot arise here: .NET's <c>$</c> also matches before a trailing newline,
/// and no host name ends in one. A pattern that relied on lookarounds or backreferences would need a
/// real collector run instead.
/// </para>
/// </remarks>
[Trait("Category", "Contract")]
public sealed class CollectorServiceFilterContractTests
{
    private static readonly string CollectorConfigPath =
        RepoRoot.Combine("scripts", "otel-collector", "config.yaml");

    private static readonly Regex DropConditionShape = new(
        """^not IsMatch\(resource\.attributes\["service\.name"\], "(?<pattern>(?:[^"\\]|\\.)*)"\)$""",
        RegexOptions.CultureInvariant);

    // Parsed and scanned once per run, not once per theory row.
    private static readonly Lazy<Dictionary<string, string>> AppOnlyPatterns = new(ReadAppOnlyPatterns);
    private static readonly Lazy<IReadOnlyList<string>> HarnessHosts = new(DiscoverHarnessServiceNames);

    public static TheoryData<string> HarnessServiceNames()
    {
        var data = new TheoryData<string>();
        foreach (var name in HarnessHosts.Value)
            data.Add(name);
        return data;
    }

    public static TheoryData<string> ForeignServiceNames() => new()
    {
        "claude-code",
        "unknown_service:dotnet",
        "testhost",
        "SomeOtherVendor.Presentation.AgentHub",
        "Presentation.AgentHub.Sidecar",
        "MyPresentation.ConsoleUI",
        // Another app built from the same template shares the prefix; the filter must list hosts, not match it.
        "Presentation.NotAHarnessHost",
    };

    [Fact]
    public void DiscoverHarnessServiceNames_RepositoryScan_IncludesConsoleAndAgentHub()
    {
        // Guards the discovery itself: an empty or broken scan would make the theory below vacuous.
        HarnessHosts.Value.Should().Contain(["Presentation.ConsoleUI", "Presentation.AgentHub"]);
    }

    [Fact]
    public void AppOnlyFilter_AllThreeSignals_UseTheSamePattern()
    {
        var patterns = AppOnlyPatterns.Value;

        patterns.Keys.Should().BeEquivalentTo(["traces", "metrics", "logs"]);
        patterns.Values.Distinct().Should().ContainSingle(
            "traces, metrics and logs from the same host must be kept or dropped together");
    }

    [Theory]
    [MemberData(nameof(HarnessServiceNames))]
    public void AppOnlyFilter_HarnessHostServiceName_IsKept(string serviceName)
    {
        IsKept(serviceName).Should().BeTrue(
            $"'{serviceName}' emits harness telemetry and must reach Tempo and Prometheus");
    }

    [Theory]
    [MemberData(nameof(ForeignServiceNames))]
    public void AppOnlyFilter_ForeignServiceName_IsDropped(string serviceName)
    {
        IsKept(serviceName).Should().BeFalse(
            $"'{serviceName}' is not a harness host; the filter exists to keep other apps out of the dashboards");
    }

    private static bool IsKept(string serviceName) =>
        Regex.IsMatch(serviceName, AppOnlyPatterns.Value["traces"], RegexOptions.CultureInvariant);

    /// <summary>Returns signal name → the regex its drop condition keeps (OTTL escaping removed).</summary>
    private static Dictionary<string, string> ReadAppOnlyPatterns()
    {
        var config = new DeserializerBuilder().Build()
            .Deserialize<Dictionary<string, object>>(File.ReadAllText(CollectorConfigPath));
        var processors = (Dictionary<object, object>)config["processors"];
        var filter = (Dictionary<object, object>)processors["filter/app_only"];

        return new Dictionary<string, string>
        {
            ["traces"] = SingleKeepPattern(filter, "traces", "span"),
            ["metrics"] = SingleKeepPattern(filter, "metrics", "metric"),
            ["logs"] = SingleKeepPattern(filter, "logs", "log_record"),
        };
    }

    private static string SingleKeepPattern(Dictionary<object, object> filter, string signal, string level)
    {
        var conditions = (List<object>)((Dictionary<object, object>)filter[signal])[level];
        conditions.Should().ContainSingle($"filter/app_only.{signal}.{level} should hold one drop condition");

        var match = DropConditionShape.Match((string)conditions[0]);
        match.Success.Should().BeTrue(
            $"filter/app_only.{signal}.{level} must be 'not IsMatch(resource.attributes[\"service.name\"], \"...\")'");

        return Regex.Replace(match.Groups["pattern"].Value, @"\\(.)", "$1");
    }

    private static IReadOnlyList<string> DiscoverHarnessServiceNames()
    {
        var presentationRoot = RepoRoot.Combine("src", "Content", "Presentation");
        var composedHosts = Directory.EnumerateDirectories(presentationRoot, "Presentation.*")
            .Where(CallsSharedCompositionRoot)
            .Select(EntryAssemblyName);

        return composedHosts
            .Concat(new ObservabilityConfig().WebTelemetryProjects)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
    }

    private static bool CallsSharedCompositionRoot(string projectDir)
    {
        var programCs = Path.Combine(projectDir, "Program.cs");
        return File.Exists(programCs)
            && SourceScan.StripCommentsAndStrings(File.ReadAllText(programCs))
                .Contains(".GetServices(", StringComparison.Ordinal);
    }

    private static string EntryAssemblyName(string projectDir)
    {
        var projectName = Path.GetFileName(projectDir);
        var csproj = Path.Combine(projectDir, projectName + ".csproj");
        var assemblyName = XDocument.Load(csproj).Descendants("AssemblyName").FirstOrDefault()?.Value;
        return string.IsNullOrWhiteSpace(assemblyName) ? projectName : assemblyName.Trim();
    }
}
