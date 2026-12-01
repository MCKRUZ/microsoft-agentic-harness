using System.Runtime.InteropServices;
using Domain.Common.Helpers;

namespace Infrastructure.AI.Tools;

/// <summary>
/// Turns a link target that names a disk volume by its id, such as
/// <c>\??\Volume{id}\folder</c>, into a path the sandbox can check.
/// </summary>
/// <remarks>
/// Windows stores this form when a disk is mounted as a folder instead of a drive letter. One volume
/// can be reached through several paths, so one of them is always chosen. Otherwise the same folder
/// could pass a check under one path while being denied under another.
/// </remarks>
internal static class WindowsVolumePath
{
    private const string NtPrefix = @"\??\";
    private const string VolumeMarker = "Volume";
    private const int IdLength = 38; // A GUID with its braces.

    /// <summary>True when <paramref name="target"/> is a full path that starts with a volume id.</summary>
    /// <param name="target">A link's stored target.</param>
    public static bool HasVolumeId(string target)
    {
        const int IdStart = 10; // NtPrefix and VolumeMarker.

        return target.StartsWith(NtPrefix + VolumeMarker, StringComparison.OrdinalIgnoreCase)
            && target.Length > IdStart + IdLength
            && target[IdStart + IdLength] == '\\'
            && Guid.TryParseExact(target.AsSpan(IdStart, IdLength), "B", out _);
    }

    /// <summary>
    /// Rewrites <paramref name="target"/> when it starts with a volume id, and otherwise returns it
    /// unchanged. Returns <see langword="null"/> when the link is the chosen path to its own volume,
    /// because the folder where a disk is mounted leads nowhere else.
    /// </summary>
    /// <param name="target">A link's stored target.</param>
    /// <param name="linkPath">The link's own path.</param>
    /// <param name="getMountPaths">Returns every path at which a volume is mounted.</param>
    /// <exception cref="UnsupportedLinkTargetException">
    /// Windows would not use the result exactly as written.
    /// </exception>
    /// <exception cref="IOException">The volume is not mounted, which may change.</exception>
    public static string? Translate(
        string target, string linkPath, Func<string, IReadOnlyList<string>> getMountPaths)
    {
        if (!HasVolumeId(target))
            return target;

        var rootLength = target.IndexOf('\\', NtPrefix.Length) + 1;
        var volumeRoot = @"\\?\" + target[NtPrefix.Length..rootLength];
        var rest = target[rootLength..];

        // A drive letter is shorter than any folder, so it comes first.
        var mountPath = getMountPaths(volumeRoot)
            .OrderBy(path => path.Length)
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault() ?? throw new IOException("The volume the link leads to is not mounted.");

        if (rest.Length == 0 && PathScope.Comparer.Equals(PathSyntax.TrimSeparators(mountPath), linkPath))
            return null;

        var path = Path.Join(mountPath, rest);
        return PathSyntax.IsExact(PathSyntax.RestoreRoot(PathSyntax.TrimSeparators(path)))
            ? path
            : throw WindowsLinkReader.Unsupported();
    }

    /// <summary>
    /// Returns every path at which a volume is mounted. Windows answers from its own list of mounted
    /// disks, without asking about any of the paths.
    /// </summary>
    /// <param name="volumeRoot">The volume, as <c>\\?\Volume{id}\</c>.</param>
    /// <exception cref="IOException">Windows could not answer.</exception>
    public static IReadOnlyList<string> GetMountPaths(string volumeRoot)
    {
        const int BufferLength = 32 * 1024;

        var buffer = new char[BufferLength];
        return GetVolumePathNamesForVolumeNameW(volumeRoot, buffer, BufferLength, out var length)
            ? new string(buffer, 0, (int)length).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            : throw WindowsEntryReader.ReadFailed(Marshal.GetLastPInvokeError());
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNamesForVolumeNameW(
        string volumeRoot, [Out] char[] paths, uint pathsLength, out uint returnedLength);
}
