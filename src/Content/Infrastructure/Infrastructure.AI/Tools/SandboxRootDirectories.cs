using System.Diagnostics.CodeAnalysis;
using Domain.Common.Helpers;

namespace Infrastructure.AI.Tools;

/// <summary>
/// Says where an allowed root's directory may be created at startup.
/// </summary>
/// <remarks>
/// Creating a directory follows every link in its path, so on Windows it could contact a network
/// place that nobody named. Every root is resolved first, by the same rules the sandbox uses, and a
/// directory is created only at the link-free location found that way. The usual limit applies: an
/// entry swapped for a link after the check is not seen.
/// </remarks>
internal sealed class SandboxRootDirectories
{
    private readonly ILookup<string, SandboxRoot> _roots;

    /// <summary>
    /// Initializes a new instance of the <see cref="SandboxRootDirectories"/> class, resolving the roots.
    /// </summary>
    /// <param name="allowedBasePaths">
    /// Every allowed root, because a link in one may lead to a place that only another one names.
    /// </param>
    /// <param name="probe">Answers every path question. Optional; tests replace it.</param>
    public SandboxRootDirectories(IEnumerable<string> allowedBasePaths, SandboxFileProbe? probe = null)
    {
        ArgumentNullException.ThrowIfNull(allowedBasePaths);

        _roots = new SandboxPathCanonicalizer(allowedBasePaths, probe)
            .Roots.ToLookup(root => root.Setting, StringComparer.Ordinal);
    }

    /// <summary>
    /// Finds where a root's directory is, or should be created.
    /// </summary>
    /// <remarks>
    /// Returns <see langword="false"/> when part of the path cannot be inspected, or leads to a place
    /// that nobody named. The sandbox and <see cref="FileSystemDiscoveryOverlapStartupValidator"/> log
    /// both, and neither stops the host, because the other roots still work.
    /// </remarks>
    /// <param name="setting">One of the roots this instance was created with, exactly as it was given.</param>
    /// <param name="directory">The link-free location, which need not exist yet.</param>
    /// <exception cref="InvalidOperationException">
    /// The root can never work as configured, because it is not a usable path or its links cannot be
    /// followed to an end.
    /// </exception>
    public bool TryLocate(string setting, [NotNullWhen(true)] out string? directory)
    {
        var root = _roots[setting].First();
        if (root.Status is SandboxPathStatus.Unusable or SandboxPathStatus.TooManyLinks)
        {
            throw new InvalidOperationException(
                $"The allowed directory '{setting}' cannot be used. It, or the target of a link in it, is not " +
                "a usable path, or it goes through a loop of links or too many of them. Correct " +
                "AppConfig:Infrastructure:FileSystem:AllowedBasePaths or AppConfig:Logging:LogsBasePath.");
        }

        directory = root.IsResolved ? PathSyntax.RestoreRoot(root.Location!) : null;
        return directory is not null;
    }
}
