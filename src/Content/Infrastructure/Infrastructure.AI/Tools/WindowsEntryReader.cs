using System.Runtime.InteropServices;
using System.Text;
using Domain.Common.Helpers;
using Microsoft.Win32.SafeHandles;

namespace Infrastructure.AI.Tools;

/// <summary>
/// Asks Windows about one entry itself, never about what it links to.
/// </summary>
/// <remarks>
/// Every method takes an absolute path that Windows uses exactly as written, and passes it on in the
/// extended form, which Windows never rewrites. <see cref="SandboxFileProbe"/> makes that check.
/// </remarks>
internal static class WindowsEntryReader
{
    /// <summary>Opens the entry at <paramref name="path"/> without following it if it is a link.</summary>
    /// <param name="path">The entry's path.</param>
    /// <exception cref="IOException">The entry could not be opened.</exception>
    public static SafeFileHandle OpenWithoutFollowing(string path)
    {
        const uint ShareAll = 7;
        const uint OpenExisting = 3;
        const uint OpenTheLinkItself = 0x02200000; // FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT

        var handle = CreateFileW(ToExtendedPath(path), 0, ShareAll, 0, OpenExisting, OpenTheLinkItself, 0);
        if (!handle.IsInvalid)
            return handle;

        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw ReadFailed(error);
    }

    /// <summary>
    /// Returns the name the entry's own directory lists it under. Only that directory is read, so
    /// directories above it need not be readable.
    /// </summary>
    /// <param name="path">The entry's path, which may end in a short name.</param>
    /// <exception cref="IOException">The entry could not be looked up.</exception>
    public static string ReadListedName(string path)
    {
        const int FindDataSize = 592; // sizeof(WIN32_FIND_DATAW)
        const int NameOffset = 44;
        const int NameSize = 260 * sizeof(char);

        // Windows would treat these as a search for any matching entry.
        if (path.Contains('*') || path.Contains('?'))
            throw new IOException("The path contains a wildcard.");

        var data = new byte[FindDataSize];
        var search = FindFirstFileW(ToExtendedPath(path), data);
        if (search == -1)
            throw ReadFailed(Marshal.GetLastPInvokeError());

        FindClose(search);
        var name = Encoding.Unicode.GetString(data, NameOffset, NameSize);
        return name[..name.IndexOf('\0')];
    }

    /// <summary>The failure for a question Windows could not answer.</summary>
    /// <param name="error">The Windows error code.</param>
    public static IOException ReadFailed(int error) =>
        new($"The entry could not be read (Windows error {error}).");

    // Windows uses an extended path exactly as written, at any length.
    private static string ToExtendedPath(string path) =>
        PathSyntax.IsNetwork(path) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint FindFirstFileW(string path, [Out] byte[] data);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(nint search);
}
