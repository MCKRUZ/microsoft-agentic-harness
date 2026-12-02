namespace Infrastructure.AI.Tools;

/// <summary>The entry that could not be inspected while resolving a path.</summary>
/// <param name="Path">
/// The path at the moment resolving stopped. It is link-free, with short names expanded, down to the
/// entry that could not be inspected. That entry and the names below it are as written. Without a
/// trailing separator.
/// </param>
/// <param name="Error">What the operating system reported.</param>
internal sealed record SandboxPathObstacle(string Path, Exception Error);
