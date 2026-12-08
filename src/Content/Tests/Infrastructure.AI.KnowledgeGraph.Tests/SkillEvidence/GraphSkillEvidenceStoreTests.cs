using Application.AI.Common.Interfaces.SkillEvidence;
using Domain.AI.KnowledgeGraph.Models;
using Domain.AI.SkillEvidence;
using FluentAssertions;
using Infrastructure.AI.KnowledgeGraph.InMemory;
using Infrastructure.AI.KnowledgeGraph.SkillEvidence;
using Infrastructure.AI.KnowledgeGraph.Tests.TestSupport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;
using static Infrastructure.AI.KnowledgeGraph.Tests.SkillEvidence.SkillEvidenceTestData;

namespace Infrastructure.AI.KnowledgeGraph.Tests.SkillEvidence;

public sealed class GraphSkillEvidenceStoreTests
{
    private readonly InMemoryGraphStore _graphStore;
    private readonly FakeTimeProvider _time = new(BaseTime.AddHours(1));
    private readonly GraphSkillEvidenceStore _sut;

    public GraphSkillEvidenceStoreTests()
    {
        _graphStore = new InMemoryGraphStore(Mock.Of<ILogger<InMemoryGraphStore>>());
        _sut = NewStore(StubAmbientRequestScope.None());
    }

    private GraphSkillEvidenceStore NewStore(StubAmbientRequestScope ambient, bool expiredRecordsAreDeleted = true) =>
        new(_graphStore, ambient, _time, expiredRecordsAreDeleted, Mock.Of<ILogger<GraphSkillEvidenceStore>>());

    /// <summary>
    /// A host that started with compliance off has no retention sweep, and switching capture on later by a
    /// configuration reload does not start one. Startup cannot see that switch, so the store itself must refuse:
    /// a record written here would outlive its retention period for good.
    /// </summary>
    [Fact]
    public async Task SaveAsync_HostStartedWithoutTheRetentionSweep_RefusesAndWritesNothing()
    {
        var store = NewStore(StubAmbientRequestScope.None(), expiredRecordsAreDeleted: false);

        var result = await store.SaveAsync(Build(), CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        (await _graphStore.GetAllNodesAsync()).Should().BeEmpty("nothing may be written that will never be deleted");
    }

    private static SkillEvidenceSearchCriteria For(string skillId, int maxResults = 500) => new()
    {
        SkillId = skillId,
        From = BaseTime.AddDays(-1),
        To = BaseTime.AddDays(1),
        MaxResults = maxResults
    };

    private async Task<IReadOnlyList<SkillTurnEvidence>> SearchAsync(SkillEvidenceSearchCriteria criteria)
    {
        var result = await _sut.SearchAsync(criteria, CancellationToken.None);
        result.IsSuccess.Should().BeTrue();
        return result.Value!;
    }

    [Fact]
    public async Task SaveAsync_ThenSearch_PreservesEveryField()
    {
        var evidence = Build();

        (await _sut.SaveAsync(evidence, CancellationToken.None)).IsSuccess.Should().BeTrue();
        var found = await SearchAsync(For("skill-a"));

        found.Should().ContainSingle().Which.Should().BeEquivalentTo(evidence, options => options.WithStrictOrdering());
        found[0].CreatedAt.Offset.Should().Be(TimeSpan.FromHours(5.5), "the stored instant keeps its offset");
    }

    [Fact]
    public async Task SearchAsync_RecordListingTwoSkills_IsFoundByEitherSkillOnly()
    {
        var both = Build(skillIds: ["skill-a", "skill-b"]);
        var onlyA = Build(skillIds: ["skill-a"]);
        await _sut.SaveAsync(both, CancellationToken.None);
        await _sut.SaveAsync(onlyA, CancellationToken.None);

        (await SearchAsync(For("skill-a"))).Select(e => e.EvidenceId).Should().BeEquivalentTo([both.EvidenceId, onlyA.EvidenceId]);
        (await SearchAsync(For("skill-b"))).Select(e => e.EvidenceId).Should().BeEquivalentTo([both.EvidenceId]);
        (await SearchAsync(For("skill-c"))).Should().BeEmpty();
    }

    [Fact]
    public async Task SearchAsync_SkillIdInDifferentCase_MatchesCaseInsensitively()
    {
        var evidence = Build(skillIds: ["Skill-A"]);
        await _sut.SaveAsync(evidence, CancellationToken.None);

        (await SearchAsync(For("skill-a"))).Should().ContainSingle().Which.EvidenceId.Should().Be(evidence.EvidenceId);
    }

    [Fact]
    public async Task SearchAsync_Window_IncludesBothEndsAndExcludesOutside()
    {
        var from = BaseTime;
        var to = BaseTime.AddHours(1);
        var atFrom = Build(createdAt: from);
        var atTo = Build(createdAt: to);
        var before = Build(createdAt: from.AddTicks(-1));
        var after = Build(createdAt: to.AddTicks(1));
        foreach (var e in new[] { atFrom, atTo, before, after })
            await _sut.SaveAsync(e, CancellationToken.None);

        var found = await SearchAsync(new SkillEvidenceSearchCriteria { SkillId = "skill-a", From = from, To = to });

        found.Select(e => e.EvidenceId).Should().BeEquivalentTo([atFrom.EvidenceId, atTo.EvidenceId]);
    }

    [Fact]
    public async Task SearchAsync_ManyMatches_ReturnsNewestFirstUpToMaxResults()
    {
        var oldest = Build(createdAt: BaseTime);
        var middle = Build(createdAt: BaseTime.AddMinutes(5));
        var newest = Build(createdAt: BaseTime.AddMinutes(10));
        foreach (var e in new[] { middle, oldest, newest })
            await _sut.SaveAsync(e, CancellationToken.None);

        var found = await SearchAsync(For("skill-a", maxResults: 2));

        found.Select(e => e.EvidenceId).Should().Equal(newest.EvidenceId, middle.EvidenceId);
    }

    [Fact]
    public async Task SearchAsync_RecordResavedWithoutSkill_IsNotFoundByThatSkill()
    {
        var id = Guid.NewGuid();
        await _sut.SaveAsync(Build(id: id, skillIds: ["skill-a", "skill-b"]), CancellationToken.None);
        await _sut.SaveAsync(Build(id: id, skillIds: ["skill-a"]), CancellationToken.None);

        (await SearchAsync(For("skill-b"))).Should().BeEmpty("the index edge left by the first save is only a candidate");
        (await SearchAsync(For("skill-a"))).Should().ContainSingle();
    }

    [Fact]
    public async Task SearchAsync_CorruptNodeInIndex_IsSkippedAndGoodRecordsReturned()
    {
        var good = Build();
        await _sut.SaveAsync(good, CancellationToken.None);
        var indexId = (await _graphStore.GetAllNodesAsync()).Single(n => n.Type == "SkillEvidenceIndex" && n.Name == "Skill:skill-a").Id;
        var corruptId = $"skillevidence:{Guid.NewGuid()}";
        await _graphStore.AddNodesAsync(
            [new GraphNode
            {
                Id = corruptId,
                Name = "corrupt",
                Type = "SkillTurnEvidence",
                Properties = new Dictionary<string, string> { ["Skills"] = "{not json", ["CreatedAt"] = "yesterday" }
            }],
            CancellationToken.None);
        await _graphStore.AddEdgesAsync(
            [new GraphEdge
            {
                Id = $"edge:{indexId}:{corruptId}",
                SourceNodeId = indexId,
                TargetNodeId = corruptId,
                Predicate = "has_evidence",
                ChunkId = "skillevidenceindex"
            }],
            CancellationToken.None);

        var found = await SearchAsync(For("skill-a"));

        found.Should().ContainSingle().Which.EvidenceId.Should().Be(good.EvidenceId);
    }

    [Fact]
    public async Task SearchAsync_AfterTheRecordExpires_FindsNothingEvenWithoutTheComplianceLayer()
    {
        // A host with compliance off has no decorator to hide expired nodes and no retention sweep, so the
        // store itself must stop returning them.
        var evidence = Build();
        await _sut.SaveAsync(evidence, CancellationToken.None);

        _time.SetUtcNow(evidence.ExpiresAt.AddSeconds(1));

        (await SearchAsync(For("skill-a"))).Should().BeEmpty();
    }

    [Fact]
    public async Task SaveAsync_WithAmbientOwner_StampsCanonicalOwnerOnNode()
    {
        // The compliance decorator leaves OwnerId writer-authoritative, so unless the store stamps the caller's owner
        // the node persists owner-less and owner-scoped erasure and export (GetNodesByOwnerAsync) never reach it.
        var sut = NewStore(StubAmbientRequestScope.ForOwner("  User-42  "));
        var evidence = Build();

        await sut.SaveAsync(evidence, CancellationToken.None);

        var node = await _graphStore.GetNodeAsync($"skillevidence:{evidence.EvidenceId}", CancellationToken.None);
        node!.OwnerId.Should().Be("user-42");
        (await _graphStore.GetNodesByOwnerAsync("user-42", CancellationToken.None))
            .Should().Contain(n => n.Id == node.Id);
        (await sut.SearchAsync(For("skill-a"), CancellationToken.None)).Value!
            .Should().ContainSingle().Which.OwnerId.Should().Be("user-42");
    }

    [Fact]
    public async Task SaveAsync_CallerSetOwner_IsIgnored()
    {
        var sut = NewStore(StubAmbientRequestScope.ForOwner("real-owner"));
        var evidence = Build() with { OwnerId = "spoofed-owner", TenantId = "spoofed-tenant" };

        await sut.SaveAsync(evidence, CancellationToken.None);

        var node = await _graphStore.GetNodeAsync($"skillevidence:{evidence.EvidenceId}", CancellationToken.None);
        node!.OwnerId.Should().Be("real-owner");
        node.Properties.Keys.Should().NotContain(["OwnerId", "TenantId"]);
        (await _graphStore.GetNodesByOwnerAsync("spoofed-owner", CancellationToken.None)).Should().BeEmpty();
    }
}
