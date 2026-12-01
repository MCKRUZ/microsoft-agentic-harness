namespace Infrastructure.AI.Tools;

/// <summary>
/// What <see cref="SandboxPathResolver"/> found out about a path.
/// </summary>
/// <param name="Location">
/// The link-free location, or <see langword="null"/> when it could not be established.
/// </param>
/// <param name="Furthest">
/// The whole path as rewritten by the last link that was followed, or the path itself when none was.
/// <see langword="null"/> when the path, or the place a link leads it to, may not be asked about.
/// </param>
internal sealed record SandboxPathResolution(string? Location, string? Furthest);
