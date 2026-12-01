using Domain.Common.Helpers;
using Infrastructure.AI.Tools;

namespace Infrastructure.AI.Tests.Tools;

/// <summary>
/// Answers from the real disk, except about the paths a test blocks or makes links. Fails rather than
/// ask the real disk about a network path, so no test can contact a host, even if a check is broken.
/// </summary>
internal sealed class BlockingProbe : SandboxFileProbe
{
    /// <summary>Paths whose attributes cannot be read.</summary>
    public HashSet<string> Blocked { get; } = [];

    /// <summary>Link paths mapped to the target text stored in each link.</summary>
    public Dictionary<string, string> Links { get; } = [];

    /// <summary>Links whose target the sandbox cannot follow.</summary>
    public HashSet<string> UnsupportedLinks { get; } = [];

    /// <summary>
    /// When set, every path is reported the way Windows reports one on a drive that is not there. A
    /// test must also delete its real files, because the code under test looks for those itself.
    /// </summary>
    public bool DriveIsMissing { get; set; }

    /// <inheritdoc />
    protected override FileAttributes ReadAttributes(string path)
    {
        if (DriveIsMissing)
            throw new DirectoryNotFoundException();

        if (Blocked.Contains(path))
            throw new UnauthorizedAccessException();

        if (PathSyntax.IsNetwork(path))
            throw new InvalidOperationException("A network path reached the disk.");

        return Links.ContainsKey(path) || UnsupportedLinks.Contains(path)
            ? FileAttributes.ReparsePoint
            : base.ReadAttributes(path);
    }

    /// <inheritdoc />
    protected override string? ReadLinkTarget(string path)
    {
        if (UnsupportedLinks.Contains(path))
            throw WindowsLinkReader.Unsupported();

        return Links.TryGetValue(path, out var target) ? target : base.ReadLinkTarget(path);
    }
}
