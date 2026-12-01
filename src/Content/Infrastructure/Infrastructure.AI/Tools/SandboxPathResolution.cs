namespace Infrastructure.AI.Tools;

/// <summary>
/// What <see cref="SandboxPathResolver"/> found out about a path.
/// </summary>
/// <param name="Status">Whether the path was resolved, and why not.</param>
/// <param name="Location">
/// The link-free location. Set only when <paramref name="Status"/> is
/// <see cref="SandboxPathStatus.Resolved"/>.
/// </param>
/// <param name="Furthest">
/// The whole path as rewritten by the last link that was followed, or the path itself when none was.
/// <see langword="null"/> when the path, or the place a link leads it to, may not be asked about.
/// </param>
/// <param name="Obstacle">
/// What could not be inspected. Set only when <paramref name="Status"/> is
/// <see cref="SandboxPathStatus.Unreadable"/>.
/// </param>
internal sealed record SandboxPathResolution(
    SandboxPathStatus Status,
    string? Location = null,
    string? Furthest = null,
    SandboxPathObstacle? Obstacle = null);
