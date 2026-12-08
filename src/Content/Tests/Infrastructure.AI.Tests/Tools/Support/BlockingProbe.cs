using Domain.Common.Helpers;
using Infrastructure.AI.Tools;

namespace Infrastructure.AI.Tests.Tools;

/// <summary>
/// Answers from the real disk, except about the paths a test blocks, makes links, or puts on a made-up
/// volume. On Windows, fails rather than ask the real disk about a network path, or about any drive but
/// the one holding the test's files. So no test can contact a host or look for a real drive, even if a
/// check is broken.
/// </summary>
internal sealed class BlockingProbe : SandboxFileProbe
{
    private static readonly string TestDrive = Path.GetPathRoot(Path.GetTempPath())!;

    /// <summary>Paths whose attributes cannot be read.</summary>
    public HashSet<string> Blocked { get; } = [];

    /// <summary>Paths that fail in a way nothing expects, as a bug would.</summary>
    public HashSet<string> Broken { get; } = [];

    /// <summary>Directories that can be inspected, but fail when a reader lists them.</summary>
    public HashSet<string> Unlistable { get; } = [];

    /// <summary>Link paths mapped to the target text stored in each link.</summary>
    public Dictionary<string, string> Links { get; } = [];

    /// <summary>Links whose target the sandbox cannot follow.</summary>
    public HashSet<string> UnsupportedLinks { get; } = [];

    /// <summary>
    /// Paths ending in a short name, mapped to the long name. Both name the same entry, so plan its link
    /// or failure under the long name.
    /// </summary>
    public Dictionary<string, string> LongNames { get; } = [];

    /// <summary>
    /// Made-up drives and shares, such as <c>Q:</c> or <c>\\trusted\share</c>, mapped to the real
    /// directory that holds their files.
    /// </summary>
    public Dictionary<string, string> Volumes { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The made-up volumes that are not there. Windows reports paths on a missing drive as not found, and
    /// paths on an unavailable share as an error.
    /// </summary>
    public HashSet<string> MissingVolumes { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The made-up drives Windows lists as a local disk.</summary>
    public HashSet<char> LocalDisks { get; } = [];

    /// <summary>
    /// When set, every path is reported the way Windows reports one on a drive that is not there. A
    /// test must also delete its real files, because the code under test looks for those itself.
    /// </summary>
    public bool DriveIsMissing { get; set; }

    /// <summary>Returns the real path that holds what a test put at <paramref name="path"/>.</summary>
    /// <exception cref="InvalidOperationException">The test has planned no answer for the path.</exception>
    public string ToDiskPath(string path)
    {
        if (VolumeOf(path) is { } volume)
        {
            var rest = path[volume.Length..].TrimStart('\\');
            return Path.Join(MissingVolumes.Contains(volume) ? Volumes[volume] + ".missing" : Volumes[volume], rest);
        }

        return OperatingSystem.IsWindows() && !path.StartsWith(TestDrive, StringComparison.OrdinalIgnoreCase)
            ? throw new InvalidOperationException($"No test planned an answer for {path}.")
            : path;
    }

    /// <inheritdoc />
    public override string? GetDriveDevice(char drive) =>
        Volumes.ContainsKey($"{drive}:")
            ? LocalDisks.Contains(drive) ? @"\Device\HarddiskVolume99" : null
            : base.GetDriveDevice(drive);

    /// <inheritdoc />
    protected override FileAttributes ReadAttributes(string path)
    {
        path = WithLongName(path);
        if (DriveIsMissing)
            throw new DirectoryNotFoundException();

        if (VolumeOf(path) is { } volume && MissingVolumes.Contains(volume))
            throw PathSyntax.IsNetwork(path) ? new IOException("The share is offline.") : new DirectoryNotFoundException();

        if (Broken.Contains(path))
            throw new InvalidOperationException("This path is broken.");

        if (Blocked.Contains(path))
            throw new UnauthorizedAccessException();

        return Links.ContainsKey(path) || UnsupportedLinks.Contains(path)
            ? FileAttributes.ReparsePoint
            : base.ReadAttributes(ToDiskPath(path));
    }

    /// <inheritdoc />
    protected override string? ReadLinkTarget(string path)
    {
        path = WithLongName(path);
        if (UnsupportedLinks.Contains(path))
            throw WindowsLinkReader.Unsupported();

        return Links.TryGetValue(path, out var target) ? target : base.ReadLinkTarget(ToDiskPath(path));
    }

    /// <inheritdoc />
    protected override string ReadListedName(string path) =>
        LongNames.TryGetValue(path, out var longName) ? longName : base.ReadListedName(ToDiskPath(path));

    /// <inheritdoc />
    protected override HardLinkInspector.LinkCount ReadLinkCount(string path) => base.ReadLinkCount(ToDiskPath(path));

    private string WithLongName(string path) =>
        LongNames.TryGetValue(path, out var longName) ? Path.Join(Path.GetDirectoryName(path), longName) : path;

    private string? VolumeOf(string path) =>
        Volumes.Keys.FirstOrDefault(volume =>
            path.Equals(volume, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(volume + '\\', StringComparison.OrdinalIgnoreCase));
}
