using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.KnowledgeGraph;
using Application.AI.Common.Interfaces.SkillEvidence;
using Domain.Common.Config;
using Domain.Common.Config.AI.SkillEvidence;
using FluentAssertions;
using Infrastructure.AI.KnowledgeGraph.InMemory;
using Infrastructure.AI.KnowledgeGraph.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Infrastructure.AI.KnowledgeGraph.Tests.SkillEvidence;

/// <summary>
/// Pins the startup guard in <see cref="DependencyInjection.AddKnowledgeGraphDependencies"/> that refuses the
/// graph skill-evidence store when compliance is off: the retention sweep that deletes expired graph records runs
/// only with compliance on, so without it records would outlive their retention period.
/// </summary>
public sealed class SkillEvidenceStoreStartupGuardTests
{
    [Theory]
    [InlineData(true, SkillEvidenceConfig.GraphStoreProvider, false, true)]
    [InlineData(true, SkillEvidenceConfig.GraphStoreProvider, true, false)]
    [InlineData(true, SkillEvidenceConfig.InMemoryStoreProvider, false, false)]
    [InlineData(false, SkillEvidenceConfig.GraphStoreProvider, false, false)]
    public void AddKnowledgeGraphDependencies_EvidenceStoreSettings_FailsOnlyForGraphStoreWithoutCompliance(
        bool enabled, string provider, bool complianceEnabled, bool shouldThrow)
    {
        var config = new AppConfig();
        config.AI.Rag.GraphRag.GraphProvider = "in_memory";
        config.AI.Rag.GraphRag.ComplianceEnabled = complianceEnabled;
        config.AI.SkillEvidence.Enabled = enabled;
        config.AI.SkillEvidence.StoreProvider = provider;

        var act = () => new ServiceCollection().AddKnowledgeGraphDependencies(config);

        if (shouldThrow)
            act.Should().Throw<InvalidOperationException>().WithMessage("*ComplianceEnabled*");
        else
            act.Should().NotThrow();
    }

    /// <summary>
    /// The startup guard above sees only the settings at startup. A host that starts with capture off passes it
    /// whatever compliance is, then may switch capture on by reloading its configuration. The graph store composed
    /// here must therefore carry the startup compliance setting itself and refuse to write when it was off.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task SaveAsync_GraphStoreComposedWithCaptureOff_WritesOnlyWhenComplianceWasOnAtStartup(
        bool complianceEnabled, bool shouldSave)
    {
        var config = new AppConfig();
        config.AI.Rag.GraphRag.GraphProvider = "in_memory";
        config.AI.Rag.GraphRag.ComplianceEnabled = complianceEnabled;
        config.AI.SkillEvidence.Enabled = false;
        config.AI.SkillEvidence.StoreProvider = SkillEvidenceConfig.GraphStoreProvider;
        var graph = new InMemoryGraphStore(NullLogger<InMemoryGraphStore>.Instance);

        var services = new ServiceCollection().AddLogging();
        services.AddKnowledgeGraphDependencies(config);
        services.AddSingleton<IKnowledgeGraphStore>(graph);
        services.AddSingleton<IAmbientRequestScope>(StubAmbientRequestScope.None());
        using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredKeyedService<ISkillEvidenceStore>(SkillEvidenceConfig.GraphStoreProvider);

        var result = await store.SaveAsync(SkillEvidenceTestData.Build(), CancellationToken.None);

        result.IsSuccess.Should().Be(shouldSave);
        (await graph.GetAllNodesAsync()).Any().Should().Be(shouldSave);
    }

    /// <summary>
    /// Startup checks the store name only when capture is on. A host that starts with capture off and a misspelled
    /// name, then switches capture on by a reload, must get no store at all, never a silent stand-in: the capture
    /// step's background save then fails, is logged, and stores nothing.
    /// </summary>
    [Fact]
    public void SkillEvidenceStore_ComposedWithCaptureOffAndUnknownStoreName_CannotBeResolved()
    {
        var config = new AppConfig();
        config.AI.Rag.GraphRag.GraphProvider = "in_memory";
        config.AI.SkillEvidence.Enabled = false;
        config.AI.SkillEvidence.StoreProvider = "not-a-store";

        var services = new ServiceCollection().AddLogging();
        services.AddKnowledgeGraphDependencies(config);
        services.AddSingleton<IAmbientRequestScope>(StubAmbientRequestScope.None());
        using var provider = services.BuildServiceProvider();

        var resolve = () => provider.GetRequiredService<ISkillEvidenceStore>();

        resolve.Should().Throw<InvalidOperationException>();
    }
}
