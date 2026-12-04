using Domain.AI.SkillEvidence;

namespace Application.AI.Common.Interfaces.SkillEvidence;

/// <summary>Selects skill-evidence records for one skill inside a time window.</summary>
public sealed record SkillEvidenceSearchCriteria
{
    /// <summary>The skill whose evidence to return (<c>SkillDefinition.Id</c>).</summary>
    public required string SkillId { get; init; }

    /// <summary>The earliest creation time to include (inclusive).</summary>
    public required DateTimeOffset From { get; init; }

    /// <summary>The latest creation time to include (inclusive).</summary>
    public required DateTimeOffset To { get; init; }

    /// <summary>The most records to return. Default 500.</summary>
    public int MaxResults { get; init; } = 500;

    /// <summary>
    /// Whether <paramref name="evidence"/> names <see cref="SkillId"/> (ignoring case), was created inside
    /// the window, and has not expired at <paramref name="now"/>. Every store matches through this, so they
    /// cannot drift apart on what a search returns.
    /// </summary>
    /// <param name="evidence">The record to test.</param>
    /// <param name="now">The current time, for the expiry check.</param>
    public bool Matches(SkillTurnEvidence evidence, DateTimeOffset now) =>
        evidence.Skills.Any(s => string.Equals(s.SkillId, SkillId, StringComparison.OrdinalIgnoreCase))
        && evidence.CreatedAt >= From
        && evidence.CreatedAt <= To
        && evidence.ExpiresAt >= now;
}
