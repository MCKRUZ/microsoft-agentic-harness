using System.Reflection;
using Domain.Common.Config;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Presentation.Common.Configuration;
using Presentation.Common.Extensions;
using Xunit;

namespace Presentation.ConsoleUI.Tests.Composition;

/// <summary>
/// Pins that the console's menu and every example resolve from the console's real service graph. Before, the console
/// died at startup: <see cref="App"/> injects every example, the knowledge-graph memory example needs the scoped
/// <c>IKnowledgeMemory</c>, and <c>Program.Main</c> resolved <see cref="App"/> from the root provider, which
/// <c>ValidateScopes</c> refuses.
/// </summary>
/// <remarks>
/// <para>
/// <c>ValidateOnBuildSweepTests</c> did not catch this: <c>ValidateOnBuild</c> flags a singleton that captures a scoped
/// service, not a scoped service resolved from the root. Only resolving the way the host does shows it.
/// </para>
/// <para>
/// The graph is the one <c>Program.Main</c> builds, from the same two calls <c>GetServices</c> makes plus the
/// console's own registrations, with in-memory settings in place of <c>GetServices</c>'s real config files.
/// Building it replaces OpenTelemetry's process-wide propagators, so they are restored in <see cref="Dispose"/>.
/// </para>
/// </remarks>
[Collection(GlobalPropagatorCollection.Name)]
public sealed class ConsoleSessionResolvesTests : IDisposable
{
    private readonly OpenTelemetry.Context.Propagation.TextMapPropagator _originalPropagator =
        OpenTelemetry.Context.Propagation.Propagators.DefaultTextMapPropagator;

    private readonly System.Diagnostics.DistributedContextPropagator _originalActivityPropagator =
        System.Diagnostics.DistributedContextPropagator.Current;

    /// <summary>Restores the process-wide propagators the composition root replaced.</summary>
    public void Dispose()
    {
        OpenTelemetry.Sdk.SetDefaultTextMapPropagator(_originalPropagator);
        System.Diagnostics.DistributedContextPropagator.Current = _originalActivityPropagator;
    }

    [Fact]
    public async Task OpenSession_ResolvesTheApp()
    {
        await using var provider = BuildConsoleProvider(out _);

        var (scope, app) = await Program.OpenSessionAsync(provider);
        await using (scope)
        {
            app.Should().NotBeNull();
        }
    }

    [Fact]
    public async Task EveryExample_IsRegistered_AndResolvesInTheSession()
    {
        await using var provider = BuildConsoleProvider(out var services);
        var exampleTypes = ExampleTypes();
        var registered = services.Select(descriptor => descriptor.ServiceType).ToHashSet();

        exampleTypes.Should().NotBeEmpty();
        exampleTypes.Where(type => !registered.Contains(type)).Should().BeEmpty(
            "every example must be registered in Program.AddConsoleServices so the menu can run it");

        var (scope, _) = await Program.OpenSessionAsync(provider);
        await using (scope)
        {
            var failures = new List<string>();
            foreach (var type in exampleTypes)
            {
                try { scope.ServiceProvider.GetRequiredService(type); }
                catch (Exception ex) { failures.Add($"{type.Name}: {ex.Message}"); }
            }

            failures.Should().BeEmpty();
        }
    }

    private static List<Type> ExampleTypes() =>
        typeof(App).Assembly.GetTypes()
            .Where(type => type.Namespace == "Presentation.ConsoleUI.Examples"
                && type is { IsClass: true, IsAbstract: false, IsNested: false, IsPublic: true }
                && type.Name.EndsWith("Example", StringComparison.Ordinal))
            .ToList();

    private static ServiceProvider BuildConsoleProvider(out IServiceCollection services)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                { "AppConfig:AI:AgentFramework:ClientType", "Echo" },
            })
            .Build();

        services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(HarnessConfigSourceReport.FromConfigurationRoot(configuration));
        services.RegisterConfigSections(configuration);
        var appConfig = configuration.GetSection("AppConfig").Get<AppConfig>() ?? new AppConfig();
        services.BuildGlobalSolutionServices(appConfig, includeHealthChecksUI: false);
        Program.AddConsoleServices(services);

        return services.BuildValidatedServiceProvider();
    }
}
