using Domain.AI.SkillEvidence;

namespace Infrastructure.AI.KnowledgeGraph.Tests.SkillEvidence;

/// <summary>Builds <see cref="SkillTurnEvidence"/> records for the skill-evidence store tests.</summary>
internal static class SkillEvidenceTestData
{
    /// <summary>A fixed instant with a non-zero offset, so a round trip that drops the offset is caught.</summary>
    public static readonly DateTimeOffset BaseTime = new(2026, 11, 30, 9, 15, 30, 123, TimeSpan.FromHours(5.5));

    /// <summary>
    /// A record that exercises every field: both exposure values, every tool status, a null and a set content
    /// hash, a flagged gist and a denied tool. Skills default to <c>skill-a</c> and <c>skill-b</c>.
    /// </summary>
    public static SkillTurnEvidence Build(
        Guid? id = null,
        DateTimeOffset? createdAt = null,
        params string[] skillIds)
    {
        string[] skills = skillIds.Length == 0 ? ["skill-a", "skill-b"] : skillIds;
        return new SkillTurnEvidence
        {
            EvidenceId = id ?? Guid.NewGuid(),
            AgentId = "agent-x",
            ConversationId = "conv-1",
            TurnNumber = 3,
            CreatedAt = createdAt ?? BaseTime,
            ExpiresAt = (createdAt ?? BaseTime).AddDays(30),
            Skills =
            [
                .. skills.Select((s, i) => new SkillEvidenceSkill(
                    s,
                    i == 0 ? "sha256:abc123" : null,
                    i == 0 ? SkillExposure.LoadedOnDemand : SkillExposure.Declared))
            ],
            ToolUses =
            [
                new SkillToolUse("file_system", ToolUseStatus.Returned, 0),
                new SkillToolUse("web_fetch", ToolUseStatus.Threw, 1),
                new SkillToolUse("calculation_engine", ToolUseStatus.NoResult, 2)
            ],
            DeniedToolNames = ["shell_exec"],
            Outcome = SkillEvidenceOutcome.InternalError,
            TaskGist = "Summarise the [REDACTED:Email] thread",
            TaskGistFlagged = true,
            InputTokens = 1234,
            OutputTokens = 567
        };
    }
}
