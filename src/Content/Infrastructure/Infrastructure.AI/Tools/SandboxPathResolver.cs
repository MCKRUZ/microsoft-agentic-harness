using Domain.Common.Helpers;

namespace Infrastructure.AI.Tools;

/// <summary>
/// Turns an absolute path into the one link-free path it names, checking each place by its text
/// before asking the file system anything about it.
/// </summary>
/// <remarks>
/// <para>
/// The path is walked one name at a time from its root. Everything above the current name is already
/// known to be link-free, so asking about that name cannot be redirected somewhere unchecked. When a
/// name turns out to be a link, its stored target is read without following it, and the walk starts
/// again from that target, which must pass the same text check first.
/// </para>
/// <para>
/// The walk stops at the first name this process may not inspect, whoever the path came from. That
/// name could be a link, and Windows follows a link to answer any question about something below it.
/// </para>
/// <para>
/// Because the result contains no links, a caller that opens the result opens what was checked. The
/// usual limit applies: an entry swapped for a link after the check is not seen.
/// </para>
/// </remarks>
internal sealed class SandboxPathResolver
{
    /// <summary>
    /// Stops a loop of links. Both Windows (63) and Linux (40) give up at a similar depth.
    /// </summary>
    internal const int MaxLinksFollowed = 64;

    // ERROR_INVALID_NAME as an HRESULT. A name Windows rejects cannot exist, so it is missing.
    private const int InvalidNameHResult = unchecked((int)0x8007007B);

    private readonly SandboxFileProbe _probe;

    /// <summary>Initializes a new instance of the <see cref="SandboxPathResolver"/> class.</summary>
    /// <param name="probe">Answers every file-system question this resolver asks.</param>
    public SandboxPathResolver(SandboxFileProbe probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        _probe = probe;
    }

    private enum EntryKind
    {
        Missing,
        PossibleLink,
        Ordinary,
    }

    /// <summary>
    /// Resolves a path that came from a model or a caller. Unless the result is
    /// <see cref="SandboxPathStatus.Resolved"/>, the path must be refused.
    /// </summary>
    /// <remarks>
    /// A path is refused when it is a device path, has no fixed meaning, is not used by Windows
    /// exactly as written, is refused by <paramref name="policy"/>, or follows too many links. It is
    /// also refused when a name exists but cannot be inspected. Names that do not exist are kept as
    /// written, because nothing missing can be a link.
    /// </remarks>
    /// <param name="path">A rooted path. Separators and relative segments need no cleaning.</param>
    /// <param name="policy">
    /// Decides whether the file system may be asked about a path. Consulted about the requested path
    /// and every link target, always before the first question about it.
    /// </param>
    public SandboxPathResolution Resolve(string path, SandboxTouchPolicy policy)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(policy);

        return Walk(path, policy);
    }

    /// <summary>
    /// Resolves a path an operator configured, by the same rules as <see cref="Resolve"/>.
    /// </summary>
    /// <remarks>
    /// The input has already been cleaned once. A name that still ends in a space or dot would lose
    /// that character if it were cleaned again, and so name a different entry. Such a path is refused.
    /// </remarks>
    /// <param name="normalizedPath">A path returned by <see cref="ConfiguredPath.TryNormalize"/>.</param>
    /// <param name="policy">As for <see cref="Resolve"/>.</param>
    public SandboxPathResolution ResolveConfigured(string normalizedPath, SandboxTouchPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(normalizedPath);
        ArgumentNullException.ThrowIfNull(policy);

        var path = PathSyntax.RestoreRoot(normalizedPath);
        return PathSyntax.IsExact(path)
            ? Walk(path, policy)
            : new SandboxPathResolution(SandboxPathStatus.Unusable, []);
    }

    private SandboxPathResolution Walk(string path, SandboxTouchPolicy policy)
    {
        var steps = new List<string>();

        // The path being asked about. Null while only text is being examined, because an error about
        // text says nothing about what is on disk.
        string? inspecting = null;
        try
        {
            for (var followed = 0; followed <= MaxLinksFollowed; followed++)
            {
                if (ToSafeFullPath(path) is not { } fullPath)
                    return new SandboxPathResolution(SandboxPathStatus.Unusable, steps);

                var trimmed = PathSyntax.TrimSeparators(fullPath);
                if (!policy.MayTouch(trimmed))
                    return new SandboxPathResolution(SandboxPathStatus.NotNamed, steps) { Rejected = trimmed };

                steps.Add(trimmed);
                var followedLink = TryFollowLink(fullPath, ref inspecting, out path, out var endsAtMissingName);
                inspecting = null;
                if (!followedLink)
                    return ToResolution(path, steps, endsAtMissingName);
            }

            return new SandboxPathResolution(SandboxPathStatus.TooManyLinks, steps);
        }
        catch (Exception ex) when (inspecting is not null
                                   && ex is (IOException and not UnsupportedLinkTargetException)
                                       or UnauthorizedAccessException)
        {
            // Something exists but could not be read. It cannot be ruled out as a link, so it is
            // refused rather than trusted as written. Nothing below it may be asked about.
            return new SandboxPathResolution(SandboxPathStatus.Unreadable, steps)
            {
                Obstacle = new SandboxPathObstacle(PathSyntax.TrimSeparators(inspecting), ex),
            };
        }
        catch (Exception ex) when (ex is IOException
                                      or UnauthorizedAccessException
                                      or ArgumentException
                                      or NotSupportedException)
        {
            return new SandboxPathResolution(SandboxPathStatus.Unusable, steps);
        }
    }

    // Checked again because a short name can expand to one that is not used as written.
    private static SandboxPathResolution ToResolution(
        string linkFreePath, IReadOnlyList<string> steps, bool endsAtMissingName) =>
        PathSyntax.IsExact(linkFreePath)
            ? new SandboxPathResolution(SandboxPathStatus.Resolved, steps)
            {
                Location = PathSyntax.TrimSeparators(linkFreePath),
                EndsAtMissingName = endsAtMissingName,
            }
            : new SandboxPathResolution(SandboxPathStatus.Unusable, steps);

    private static string? ToSafeFullPath(string path)
    {
        // The raw text comes first: these forms must not reach even the text-only rewrite, which
        // reads per-drive state for a drive-relative path.
        if (PathSyntax.IsDevice(path) || PathSyntax.IsDriveRelative(path))
            return null;

        // Checked again afterwards because the rewrite turns reserved names such as NUL into devices.
        var fullPath = PathSyntax.GetFullPathWithoutLookup(path);
        return PathSyntax.IsDevice(fullPath) || PathSyntax.HasAmbiguousName(fullPath) ? null : fullPath;
    }

    /// <summary>
    /// Returns whether <paramref name="fullPath"/> contains a link. If so, <paramref name="result"/>
    /// is the whole path rewritten through the first one. Otherwise, it is the link-free path, and
    /// <paramref name="endsAtMissingName"/> is whether a name in it does not exist.
    /// <paramref name="inspecting"/> is set before each question to the entry being asked about, followed
    /// by the rest of the path, which has not been asked about.
    /// </summary>
    private bool TryFollowLink(
        string fullPath, ref string? inspecting, out string result, out bool endsAtMissingName)
    {
        endsAtMissingName = false;
        result = Path.GetPathRoot(fullPath)!;
        var names = fullPath[result.Length..].Split(
            Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);

        for (var index = 0; index < names.Length; index++)
        {
            var entry = Path.Join(result, names[index]);
            var rest = Path.Join(names[(index + 1)..]);
            inspecting = Path.Join(entry, rest);
            switch (Inspect(entry))
            {
                case EntryKind.Missing:
                    endsAtMissingName = true;
                    result = Path.Join(entry, rest);
                    return false;

                case EntryKind.PossibleLink when _probe.GetLinkTarget(entry) is { } target:
                    result = Path.Join(Destination(result, target), rest);
                    return true;

                default:
                    result = Expand(entry);
                    break;
            }
        }

        return false;
    }

    // Only for an entry that is link-free and has nothing but link-free entries above it.
    private string Expand(string entry) =>
        OperatingSystem.IsWindows() && Path.GetFileName(entry).Contains('~') ? _probe.GetListedPath(entry) : entry;

    private static string Destination(string linkDirectory, string target)
    {
        // A target such as \folder starts at the root of the link's own drive. Path.Combine would
        // leave it to be completed with the process's current drive instead.
        return Path.IsPathRooted(target)
            && !Path.IsPathFullyQualified(target)
            && !PathSyntax.IsDriveRelative(target)
                ? Path.Join(Path.GetPathRoot(linkDirectory), target)
                : Path.Combine(linkDirectory, target);
    }

    private EntryKind Inspect(string entry)
    {
        try
        {
            return _probe.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint)
                ? EntryKind.PossibleLink
                : EntryKind.Ordinary;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException
                                      || (ex is IOException && ex.HResult == InvalidNameHResult))
        {
            return EntryKind.Missing;
        }
    }
}
