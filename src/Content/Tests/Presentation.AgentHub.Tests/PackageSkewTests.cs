using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using FluentAssertions;
using Tests.Common;
using Xunit;

namespace Presentation.AgentHub.Tests;

/// <summary>
/// Every call one of this host's assemblies makes into another still exists in the version of that
/// assembly the host loads. Package skew surfaces as a <see cref="MissingMethodException"/> the first time
/// the call is made, and neither the compiler nor the container-validation sweep can see it.
/// </summary>
/// <remarks>
/// See <see cref="PackageSkewGuard"/> for how the scan works and what it cannot see, and
/// <see cref="KnownHostSkews"/> for the accepted exceptions and why each is accepted.
/// </remarks>
public sealed class PackageSkewTests
{
    [Fact]
    public void EveryCrossAssemblyReference_ResolvesAgainstTheVersionTheHostLoads()
    {
        var problems = PackageSkewGuard.Problems("Presentation.AgentHub", KnownHostSkews.Shared);

        problems.Should().BeEmpty(
            "a reference that does not resolve is a MissingMethodException waiting for the first caller; "
            + "fix the skew, or add a KnownHostSkews entry with the reason it is accepted");
    }

    [Fact]
    public void HostClosure_AFrameworkAssembly_BindsToTheNewerCopyTheHostShips()
    {
        // The runtime keeps one copy of each assembly. This host ships a System.Text.Json newer than the .NET 10
        // framework's, so the framework's own System.Net.Http.Json binds to the host's copy. A scan that bound it
        // to another copy would report every JSON call through HttpClient as missing; one that let the framework
        // copy win would miss a real skew against the copy that actually runs.
        var shipped = HostClosure.Load("Presentation.AgentHub");
        var json = shipped.SingleOrDefault(a => a.GetName().Name == "System.Text.Json");
        json.Should().NotBeNull(
            "this test needs a host that ships its own System.Text.Json; if AgentHub stops shipping one, pin the "
            + "rule with another library the host ships newer than the framework's");
        json!.GetName().Version!.Major.Should().BeGreaterThan(typeof(object).Assembly.GetName().Version!.Major);

        var context = AssemblyLoadContext.GetLoadContext(json)!;
        var httpJson = context.LoadFromAssemblyName(new AssemblyName("System.Net.Http.Json"));
        var create = httpJson.GetType(typeof(JsonContent).FullName!, throwOnError: true)!
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .First(m => m.Name == nameof(JsonContent.Create) && m.GetParameters().Any(p => p.ParameterType.Name == nameof(JsonSerializerOptions)));
        var options = create.GetParameters().Single(p => p.ParameterType.Name == nameof(JsonSerializerOptions)).ParameterType;

        options.Assembly.Should().BeSameAs(json,
            "the framework's System.Net.Http.Json must bind to the System.Text.Json the host ships, as at run time");
    }
}
