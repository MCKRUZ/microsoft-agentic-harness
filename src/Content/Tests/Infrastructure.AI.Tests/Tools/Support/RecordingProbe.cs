using Infrastructure.AI.Tools;

namespace Infrastructure.AI.Tests.Tools;

/// <summary>
/// Answers every sandbox question from memory and records the ones that would touch the disk or
/// network, so a test can use a network-shaped path without it reaching the operating system.
/// </summary>
internal sealed class RecordingProbe : SandboxFileProbe
{
    /// <summary>
    /// Each question asked, as its kind followed by the path. Windows follows every link above a path
    /// to answer, whether or not the process may inspect that link. Each place it would reach that way
    /// is added after the question, as <c>via</c> followed by the path.
    /// </summary>
    public List<string> Asked { get; } = [];

    /// <summary>Link paths mapped to the target text stored in each link.</summary>
    public Dictionary<string, string> Links { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Entries that are plain files. Every other entry that is not a link is a directory.</summary>
    public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Paths whose attributes cannot be read.</summary>
    public HashSet<string> Unreadable { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Entries that do not exist.</summary>
    public HashSet<string> Missing { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The letters of drives that are not there. Windows reports every path on one as not found.</summary>
    public HashSet<char> MissingDrives { get; } = [];

    /// <summary>What each drive letter stands for. Any other letter stands for nothing.</summary>
    public Dictionary<char, string> Drives { get; } = new()
    {
        ['C'] = @"\Device\HarddiskVolume3",
        ['D'] = @"\Device\HarddiskVolume12",
        ['Z'] = @"\Device\LanmanRedirector\;Z:000000000001\blocked\share",
    };

    /// <summary>Paths that fail the way an unavailable network location does.</summary>
    public HashSet<string> Offline { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Full paths ending in a short name, mapped to the same path with the long name.</summary>
    public Dictionary<string, string> LongNames { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Short names that cannot be looked up, as full paths.</summary>
    public HashSet<string> Unexpandable { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Questions asked with a path Windows would read as something else. Worked out here from the
    /// runtime's own rules, so that the check under test does not mark its own work.
    /// </summary>
    public List<string> Reinterpreted { get; } = [];

    /// <inheritdoc />
    protected override string ReadListedName(string path)
    {
        Note("name", path);
        if (Unexpandable.Contains(path))
            throw new IOException("The directory cannot be listed.");

        var listed = LongNames.GetValueOrDefault(path, path);
        return listed[(listed.LastIndexOf('\\') + 1)..];
    }

    /// <inheritdoc />
    protected override FileAttributes ReadAttributes(string path)
    {
        Note("attributes", path);
        if (Offline.Contains(path))
            throw new IOException("The network location cannot be reached.");
        if (MissingDrives.Contains(path[0]))
            throw new DirectoryNotFoundException();
        if (Missing.Contains(path))
            throw new FileNotFoundException();
        if (Unreadable.Contains(path))
            throw new UnauthorizedAccessException();
        if (Links.ContainsKey(path))
            return FileAttributes.Directory | FileAttributes.ReparsePoint;

        return Files.Contains(path) ? FileAttributes.Normal : FileAttributes.Directory;
    }

    /// <inheritdoc />
    protected override string? ReadLinkTarget(string path)
    {
        Note("link", path);
        return Links.GetValueOrDefault(path);
    }

    /// <inheritdoc />
    protected override HardLinkInspector.LinkCount ReadLinkCount(string path)
    {
        Note("links", path);
        return HardLinkInspector.LinkCount.Single;
    }

    /// <inheritdoc />
    public override string? GetDriveDevice(char drive) => Drives.GetValueOrDefault(drive);

    private void Note(string question, string path)
    {
        Asked.Add($"{question} {path}");
        NoteIfReinterpreted(path);

        // Stops after a few links, because some tests make a loop of them.
        for (var followed = 0; followed < 8; followed++)
        {
            if (Links.Keys.FirstOrDefault(link => path.StartsWith(link + '\\', StringComparison.OrdinalIgnoreCase))
                is not { } link)
                return;

            path = Path.Combine(Path.GetDirectoryName(link)!, Links[link]) + path[link.Length..];
            Asked.Add("via " + path);
        }
    }

    private void NoteIfReinterpreted(string path)
    {
        // Replacing '~' keeps this a text-only question.
        var text = path.Replace('~', '-');
        if (Path.GetFullPath(text) != text || text.LastIndexOf(':') > 1)
            Reinterpreted.Add(path);
    }
}
