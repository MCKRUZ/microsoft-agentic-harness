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
}
