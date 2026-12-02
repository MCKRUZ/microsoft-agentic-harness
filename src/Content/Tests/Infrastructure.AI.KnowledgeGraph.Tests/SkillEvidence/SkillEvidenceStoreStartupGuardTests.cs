using Domain.Common.Config;
using Domain.Common.Config.AI.SkillEvidence;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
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
}
