using Application.AI.Common.Interfaces.Skills;
using FluentAssertions;
using Tests.Common;
using Xunit;

namespace Presentation.Common.Tests.Architecture;

/// <summary>
/// Skill evidence leads to <em>proposed</em> skill edits that a person reviews; it must never reach
/// <see cref="ISkillAmendmentProvider"/>. An amendment is pasted unscreened into live prompts, and one with
/// no owner reaches every user, so wiring evidence into it would turn "propose" into "apply to everyone,
/// automatically". See the production skill-evidence plan, section 1.3.
/// </summary>
public sealed class SkillEvidenceNeverWritesAmendmentsTests
{
    private const string Forbidden = nameof(ISkillAmendmentProvider);

    [Fact]
    public void SkillEvidenceCode_NeverNamesTheAmendmentProvider()
    {
        var violations = SkillEvidenceSources()
            .Where(s => SourceScan.StripCommentsAndStrings(s.Code).Contains(Forbidden, StringComparison.Ordinal))
            .Select(s => s.Path)
            .ToList();

        violations.Should().BeEmpty(
            $"skill-evidence code may propose skill edits but must never write them through {Forbidden}, "
            + "which applies text to live prompts without review or screening");
    }

    [Fact]
    public void TheScan_FindsTheSkillEvidenceCode()
    {
        // The guard above passes vacuously if the path filter matches nothing.
        SkillEvidenceSources().Select(s => Path.GetFileName(s.Path)).Should().Contain(
        [
            "SkillEvidenceCaptureBehavior.cs",
            "GraphSkillEvidenceStore.cs",
            "SkillTurnEvidence.cs",
            "TurnSkillActivityBuilder.cs",
        ]);
    }

    [Fact]
    public void TheScan_SeesTheNameWhereItIsReallyUsed()
    {
        // Instrument check: the same stripping keeps a real use visible, so an empty result above means
        // the name is absent, not that the scan cannot see it.
        var factory = SourceScan.ReadProductionSources(Path.Combine(RepoRoot.Path, "src", "Content"))
            .Single(s => Path.GetFileName(s.Path) == "AgentExecutionContextFactory.cs");

        SourceScan.StripCommentsAndStrings(factory.Code).Should().Contain(Forbidden);
    }

    private static IEnumerable<(string Path, string Code)> SkillEvidenceSources() =>
        SourceScan.ReadProductionSources(Path.Combine(RepoRoot.Path, "src", "Content"))
            .Where(s => s.Path.Contains("SkillEvidence", StringComparison.OrdinalIgnoreCase)
                || s.Path.Contains("TurnSkillActivity", StringComparison.OrdinalIgnoreCase));
}
