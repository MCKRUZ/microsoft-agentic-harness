namespace Infrastructure.AI.Tools;

/// <summary>
/// What <see cref="SandboxPathResolver"/> found out about a path.
/// </summary>
/// <param name="Status">Whether the path was resolved, and why not.</param>
/// <param name="Steps">
/// Each place the walk was allowed to ask about, in order: the whole path as first written, and after
/// each link that was followed. Only facts about the walk: no place here is trusted for being listed.
/// </param>
internal sealed record SandboxPathResolution(SandboxPathStatus Status, IReadOnlyList<string> Steps)
{
    /// <summary>
    /// The link-free location. Set only when <see cref="Status"/> is
    /// <see cref="SandboxPathStatus.Resolved"/>.
    /// </summary>
    public string? Location { get; init; }

    /// <summary>
    /// Whether the walk ended at a name that does not exist. A drive that is missing looks the same.
    /// </summary>
    public bool EndsAtMissingName { get; init; }

    /// <summary>
    /// The entry that could not be inspected, followed by the rest of the path, which was never asked
    /// about. Set only when <see cref="Status"/> is <see cref="SandboxPathStatus.Unreadable"/>.
    /// </summary>
    public SandboxPathObstacle? Obstacle { get; init; }

    /// <summary>
    /// The place that only an operator may name. It was never asked about. Set only when
    /// <see cref="Status"/> is <see cref="SandboxPathStatus.NotNamed"/>.
    /// </summary>
    public string? Rejected { get; init; }

    /// <summary>
    /// Where the walk ended, whatever the reason. <see langword="null"/> when the path or a link in it
    /// has no usable meaning, or there are too many links.
    /// </summary>
    public string? StoppedAt => Location ?? Obstacle?.Path ?? Rejected;

    /// <summary>
    /// The whole path as rewritten by the last link that was followed, or the path itself when none was.
    /// <see langword="null"/> when the path, or the place a link leads it to, may not be asked about.
    /// </summary>
    public string? Furthest => Status is SandboxPathStatus.NotNamed ? null : Steps.LastOrDefault();
}
