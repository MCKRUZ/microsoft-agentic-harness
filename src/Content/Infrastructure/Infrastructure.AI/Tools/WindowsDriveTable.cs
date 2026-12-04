using System.Runtime.InteropServices;

namespace Infrastructure.AI.Tools;

/// <summary>
/// Reads which device each Windows drive letter stands for.
/// </summary>
/// <remarks>
/// Windows keeps drive letters as entries in an in-memory table. Reading an entry asks nothing of
/// the drive itself, so it is safe for a letter that may be mapped to another machine.
/// <see cref="DriveInfo"/> is not used for this, because its documentation makes no such promise.
/// </remarks>
internal static class WindowsDriveTable
{
    /// <summary>
    /// Returns the device <paramref name="drive"/> currently stands for, such as
    /// <c>\Device\HarddiskVolume3</c>, or <see langword="null"/> when there is none or it cannot be read.
    /// </summary>
    /// <param name="drive">The drive letter.</param>
    public static string? GetDevice(char drive)
    {
        var buffer = new char[1024];
        var length = QueryDosDeviceW(drive + ":", buffer, (uint)buffer.Length);

        // The result is a list. Its first entry is the mapping in force; the rest are ones it hides.
        return length == 0 ? null : new string(buffer, 0, Array.IndexOf(buffer, '\0'));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string name, [Out] char[] buffer, uint size);
}
