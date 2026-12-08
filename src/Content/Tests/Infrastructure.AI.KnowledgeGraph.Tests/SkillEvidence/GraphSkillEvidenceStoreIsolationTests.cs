using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.KnowledgeGraph;
using Application.AI.Common.Interfaces.SkillEvidence;
using Domain.AI.KnowledgeGraph.Models;
using Domain.AI.SkillEvidence;
using Domain.Common.Config;
using FluentAssertions;
using Infrastructure.AI.KnowledgeGraph.Compliance;
using Infrastructure.AI.KnowledgeGraph.InMemory;
using Infrastructure.AI.KnowledgeGraph.Scoping;
using Infrastructure.AI.KnowledgeGraph.SkillEvidence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;
using static Infrastructure.AI.KnowledgeGraph.Tests.SkillEvidence.SkillEvidenceTestData;

namespace Infrastructure.AI.KnowledgeGraph.Tests.SkillEvidence;

/// <summary>
/// <see cref="GraphSkillEvidenceStore"/> over the production decorator chain (compliance over tenant
/// isolation over the in-memory graph), with multi-tenant isolation on. A bare graph cannot show how the
/// decorators stamp and filter the store's index nodes, which is where a shared per-skill index would hide
/// one tenant's evidence from another.
/// </summary>
public sealed class GraphSkillEvidenceStoreIsolationTests
{
    private readonly InMemoryGraphStore _inner = new(NullLogger<InMemoryGraphStore>.Instance);
    private readonly FakeTimeProvider _time = new(BaseTime.AddHours(1));
    private readonly KnowledgeScopeValidator _validator;

    public GraphSkillEvidenceStoreIsolationTests()
    {
        var config = new AppConfig();
        config.AI.Rag.GraphRag.MultiTenantIsolation = true;
        _validator = new KnowledgeScopeValidator(Mock.Of<IOptionsMonitor<AppConfig>>(m => m.CurrentValue == config));
    }

    [Fact]
    public async Task TwoTenantsSharingASkill_EachFindTheirOwnEvidence()
    {
        var a = StoreFor("tenant-a", "user-a");
        var b = StoreFor("tenant-b", "user-b");
        var fromA = Build(skillIds: ["shared-skill"]);
        var fromB = Build(skillIds: ["shared-skill"]);

        (await a.SaveAsync(fromA, CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await b.SaveAsync(fromB, CancellationToken.None)).IsSuccess.Should().BeTrue();

        (await IdsFound(a, "shared-skill")).Should().Equal(fromA.EvidenceId);
        (await IdsFound(b, "shared-skill")).Should().Equal(fromB.EvidenceId);
    }

    [Fact]
    public async Task SaveAsync_StampsTheRecordsOwnExpiryOnTheNode()
    {
        var store = StoreFor("tenant-a", "user-a");
        var evidence = Build();

        await store.SaveAsync(evidence, CancellationToken.None);

        var node = (await _inner.GetAllNodesAsync()).Single(n => n.Type == "SkillTurnEvidence");
        node.ExpiresAt.Should().Be(evidence.ExpiresAt);
    }

    [Fact]
    public async Task SearchAsync_AfterTheRecordExpires_FindsNothing()
    {
        var store = StoreFor("tenant-a", "user-a");
        var evidence = Build();
        await store.SaveAsync(evidence, CancellationToken.None);

        _time.SetUtcNow(evidence.ExpiresAt.AddSeconds(1));

        (await IdsFound(store, "skill-a")).Should().BeEmpty();
    }

    private static async Task<IReadOnlyList<Guid>> IdsFound(ISkillEvidenceStore store, string skillId)
    {
        var result = await store.SearchAsync(
            new SkillEvidenceSearchCriteria { SkillId = skillId, From = BaseTime.AddDays(-1), To = BaseTime.AddDays(1) },
            CancellationToken.None);
        result.IsSuccess.Should().BeTrue();
        return [.. result.Value!.Select(e => e.EvidenceId)];
    }

    private GraphSkillEvidenceStore StoreFor(string tenantId, string userId)
    {
        var services = new ServiceCollection();
        services.AddSingleton(Mock.Of<IKnowledgeScope>(s => s.UserId == userId && s.TenantId == tenantId));
        var ambient = Mock.Of<IAmbientRequestScope>(a => a.Current == services.BuildServiceProvider());

        var isolated = new TenantIsolatedGraphStore(_inner, ambient, _validator, NullLogger<TenantIsolatedGraphStore>.Instance);
        var compliant = new ComplianceAwareGraphStore(
            isolated,
            Mock.Of<IMemoryAuditSink>(),
            ambient,
            Mock.Of<IRetentionPolicyProvider>(r => r.GetPolicy(It.IsAny<string>()) ==
                new RetentionPolicy { EntityType = "any", RetentionPeriod = TimeSpan.Zero, AllowIndefinite = true }),
            _time,
            NullLogger<ComplianceAwareGraphStore>.Instance);

        return new GraphSkillEvidenceStore(
            compliant, ambient, _time, expiredRecordsAreDeleted: true, NullLogger<GraphSkillEvidenceStore>.Instance);
    }
}
