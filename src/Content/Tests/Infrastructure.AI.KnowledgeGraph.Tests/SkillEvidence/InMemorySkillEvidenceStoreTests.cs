using Application.AI.Common.Interfaces.KnowledgeGraph;
using Application.AI.Common.Interfaces.SkillEvidence;
using Application.AI.Common.Services;
using Domain.AI.SkillEvidence;
using Domain.Common.Compliance;
using FluentAssertions;
using Infrastructure.AI.KnowledgeGraph.SkillEvidence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;
using static Infrastructure.AI.KnowledgeGraph.Tests.SkillEvidence.SkillEvidenceTestData;

namespace Infrastructure.AI.KnowledgeGraph.Tests.SkillEvidence;

public sealed class InMemorySkillEvidenceStoreTests
{
    private readonly AmbientRequestScope _ambient = new();
    private readonly InMemorySkillEvidenceStore _sut;

    private readonly FakeTimeProvider _time = new(BaseTime.AddHours(1));

    public InMemorySkillEvidenceStoreTests() => _sut = new InMemorySkillEvidenceStore(_ambient, _time);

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
    public async Task SearchAsync_AfterTheRecordExpires_FindsNothing()
    {
        var evidence = Build();
        await _sut.SaveAsync(evidence, CancellationToken.None);

        _time.SetUtcNow(evidence.ExpiresAt.AddSeconds(1));

        (await SearchAsync(For("skill-a"))).Should().BeEmpty();
    }

    [Fact]
    public async Task SaveAsync_ThenSearch_PreservesEveryField()
    {
        var evidence = Build();

        (await _sut.SaveAsync(evidence, CancellationToken.None)).IsSuccess.Should().BeTrue();

        (await SearchAsync(For("skill-a"))).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(evidence, options => options.WithStrictOrdering());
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
        foreach (var e in new[] { atFrom, atTo, Build(createdAt: from.AddTicks(-1)), Build(createdAt: to.AddTicks(1)) })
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
    public async Task SaveAsync_WithAmbientScope_StampsOwnerAndTenantOverCallerValues()
    {
        var evidence = Build() with { OwnerId = "spoofed-owner", TenantId = "spoofed-tenant" };

        await SaveAsAsync(evidence, "  User-A  ", "Tenant-1");

        var stored = (await SearchAsync(For("skill-a"))).Should().ContainSingle().Subject;
        stored.OwnerId.Should().Be("user-a");
        stored.TenantId.Should().Be("tenant-1");
    }

    [Fact]
    public async Task EraseSubjectAsync_Owner_RemovesOnlyThatOwnersRecordsInEveryTenant()
    {
        await SaveAsAsync(Build(), "user-a", "tenant-1");
        await SaveAsAsync(Build(), "user-a", "tenant-2");
        var theirs = await SaveAsAsync(Build(), "user-b", "tenant-1");
        var nobodys = Build();
        await _sut.SaveAsync(nobodys, CancellationToken.None);

        var removed = await _sut.EraseSubjectAsync(new ErasureSubject("USER-A", []), CancellationToken.None);

        removed.Should().Be(2);
        (await SearchAsync(For("skill-a"))).Select(e => e.EvidenceId)
            .Should().BeEquivalentTo([theirs.EvidenceId, nobodys.EvidenceId]);
    }

    [Fact]
    public async Task ExportSubjectAsync_Owner_ReturnsOnlyThatOwnersRecords()
    {
        var mine = await SaveAsAsync(Build(), "user-a", "tenant-1");
        await SaveAsAsync(Build(), "user-b", "tenant-1");
        await _sut.SaveAsync(Build(), CancellationToken.None);

        var records = await _sut.ExportSubjectAsync(new ExportSubject("user-a", []), CancellationToken.None);

        records.Should().ContainSingle().Which.GetProperty("evidenceId").GetGuid().Should().Be(mine.EvidenceId);
    }

    [Fact]
    public async Task ExportSubjectAsync_AfterTheRecordExpires_ReturnsNothing()
    {
        // No search ever runs in slice 1, so expiry cannot wait for one.
        var evidence = await SaveAsAsync(Build(), "user-a", "tenant-1");

        _time.SetUtcNow(evidence.ExpiresAt.AddSeconds(1));

        (await _sut.ExportSubjectAsync(new ExportSubject("user-a", []), CancellationToken.None)).Should().BeEmpty();
    }

    private async Task<SkillTurnEvidence> SaveAsAsync(SkillTurnEvidence evidence, string userId, string tenantId)
    {
        await using var services = new ServiceCollection()
            .AddSingleton(Mock.Of<IKnowledgeScope>(k => k.UserId == userId && k.TenantId == tenantId))
            .BuildServiceProvider();
        using (_ambient.BeginScope(services))
            await _sut.SaveAsync(evidence, CancellationToken.None);
        return evidence;
    }
}
