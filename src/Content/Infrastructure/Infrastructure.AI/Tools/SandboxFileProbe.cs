using Domain.Common.Helpers;

namespace Infrastructure.AI.Tools;

/// <summary>
/// Every file-system question the sandbox asks while it decides whether a path is allowed.
/// </summary>
/// <remarks>
/// Asking about a path can itself be harmful: on Windows, reading the attributes of
/// <c>\\host\share\x</c> connects to that host and can send it the process's sign-in details. Keeping
/// the questions in one replaceable type lets a test record which paths were asked about, in what
/// order, without any network-shaped path reaching the operating system. Every question about a path
/// is refused unless Windows uses that path exactly as written, because the answer would otherwise
/// be about a different entry. The checks are here, and not overridable, so no caller can skip them.
/// </remarks>
internal class SandboxFileProbe
{
    /// <summary>The probe that asks the real operating system.</summary>
    public static SandboxFileProbe Default { get; } = new();

    /// <summary>
    /// Returns <paramref name="path"/> with its last name as Windows lists it, which is the long name
    /// when <paramref name="path"/> ends in a short one such as <c>PROGRA~1</c>.
    /// </summary>
    /// <remarks>
    /// <see cref="Path.GetFullPath(string)"/> cannot be used for this. When it may not list a directory
    /// in the path, it returns the short name unchanged and reports no error.
    /// </remarks>
    /// <exception cref="IOException">
    /// Windows would not use the path, or the result, exactly as written, or the entry could not be
    /// looked up.
    /// </exception>
    public string GetListedPath(string path) =>
        RequireExact(Path.Join(Path.GetDirectoryName(RequireExact(path)), ReadListedName(path)));

    /// <summary>Reads the attributes of the entry itself; throws when there is no such entry.</summary>
    /// <exception cref="IOException">Windows would not use the path exactly as written.</exception>
    public FileAttributes GetAttributes(string path) => ReadAttributes(RequireExact(path));

    /// <summary>
    /// Returns where the link at <paramref name="path"/> points, as stored in the link, without
    /// following it. Returns <see langword="null"/> when the entry is not a link.
    /// </summary>
    /// <exception cref="IOException">
    /// Windows would not use the path exactly as written, the entry could not be read, so it cannot
    /// be ruled out as a link, or its target is one the sandbox cannot follow safely.
    /// </exception>
    public string? GetLinkTarget(string path) => ReadLinkTarget(RequireExact(path));

    /// <summary>
    /// Counts the directory entries that name a file. Never throws because of what is on disk: the answer is
    /// <see cref="HardLinkInspector.LinkCount.Unknown"/> when it cannot be known, which includes a
    /// path Windows would not use exactly as written.
    /// </summary>
    public HardLinkInspector.LinkCount CountLinks(string path) =>
        PathSyntax.IsExact(path) ? ReadLinkCount(path) : HardLinkInspector.LinkCount.Unknown;

    /// <summary>
    /// Returns whether the drive that holds a path is there, or the share when the path is a whole share.
    /// When it is not, what is on it can be reported as not found, which does not mean it was deleted.
    /// </summary>
    /// <remarks>
    /// A drive may be asked about whenever a path on it may. A share may not, because an operator may
    /// have named only part of it. So it is asked about only when the path is the whole share, exactly as
    /// written. Below that no question is needed, because an offline share is reported as an error.
    /// </remarks>
    /// <param name="checkedPath">A path that may be asked about.</param>
    /// <param name="error">What the operating system reported. Set only when the drive is not there.</param>
    public bool IsDrivePresent(string checkedPath, out IOException? error)
    {
        error = null;
        var path = PathSyntax.RestoreRoot(checkedPath);
        var root = Path.GetPathRoot(path)!;
        var isNetwork = PathSyntax.IsNetwork(path);
        if (isNetwork && PathSyntax.TrimSeparators(path) != PathSyntax.TrimSeparators(root))
            return true;

        try
        {
            GetAttributes(isNetwork ? path : root);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // Only a drive that is there can refuse to be read.
            return true;
        }
        catch (IOException ex)
        {
            error = ex;
            return false;
        }
    }

    /// <summary>
    /// Returns the device a Windows drive letter stands for, or <see langword="null"/> when there is
    /// none. Asks nothing of the drive, so it is safe for one mapped to another machine.
    /// </summary>
    public virtual string? GetDriveDevice(char drive) => WindowsDriveTable.GetDevice(drive);

    /// <summary>Answers <see cref="GetListedPath"/> once the path has been checked.</summary>
    protected virtual string ReadListedName(string path) => WindowsEntryReader.ReadListedName(path);

    /// <summary>Answers <see cref="GetAttributes"/> once the path has been checked.</summary>
    protected virtual FileAttributes ReadAttributes(string path) => File.GetAttributes(path);

    /// <summary>Answers <see cref="CountLinks"/> once the path has been checked.</summary>
    protected virtual HardLinkInspector.LinkCount ReadLinkCount(string path) => HardLinkInspector.Inspect(path);

    /// <summary>Answers <see cref="GetLinkTarget"/> once the path has been checked.</summary>
    protected virtual string? ReadLinkTarget(string path)
    {
        if (OperatingSystem.IsWindows())
            return WindowsLinkReader.ReadTarget(path);

        var info = new FileInfo(path);
        if (info.LinkTarget is { } target)
            return target;

        // LinkTarget also answers null when the entry cannot be opened. This second call tells the
        // two apart: it throws on a failed read, and does not follow the link either.
        return info.ResolveLinkTarget(returnFinalTarget: false) is null
            ? null
            : throw new IOException("The entry changed while its link target was being read.");
    }

    private static string RequireExact(string path) =>
        PathSyntax.IsExact(path)
            ? path
            : throw new IOException("Windows would read this path as a different one.");
}
