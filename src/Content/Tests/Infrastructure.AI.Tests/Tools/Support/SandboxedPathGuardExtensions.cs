using Infrastructure.AI.Tools;

namespace Infrastructure.AI.Tests.Tools;

/// <summary>
/// Asks the guard only whether a path is allowed. Product code must not: it has to open the location
/// the verdict was about, so it needs the whole verdict.
/// </summary>
internal static class SandboxedPathGuardExtensions
{
    /// <summary>Returns whether the guard's verdict allows <paramref name="path"/>.</summary>
    /// <param name="guard">The guard to ask.</param>
    /// <param name="path">An absolute path.</param>
    public static bool IsPathAllowed(this SandboxedPathGuard guard, string path) =>
        guard.ResolveVerdict(path).IsAllowed;
}
