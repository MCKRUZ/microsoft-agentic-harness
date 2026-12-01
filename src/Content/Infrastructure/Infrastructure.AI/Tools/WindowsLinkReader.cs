using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Domain.Common.Helpers;
using Microsoft.Win32.SafeHandles;

namespace Infrastructure.AI.Tools;

/// <summary>
/// Reads where a Windows link points, from the data Windows itself follows.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="FileSystemInfo.LinkTarget"/> cannot be used for a security decision. It removes the
/// prefix that marks a target as absolute and does not say whether one was there, so a link to
/// <c>\??\Volume{id}\Users</c> reads as a directory named <c>Volume{id}</c> beside the link.
/// </para>
/// <para>
/// Only targets that Windows and the sandbox are certain to read the same way are returned. Any
/// other target throws, and the sandbox refuses a path it cannot follow.
/// </para>
/// </remarks>
internal static class WindowsLinkReader
{
    private const uint SymbolicLinkTag = 0xA000000C;
    private const uint JunctionTag = 0xA0000003;

    // Set on every kind of reparse point that stands for another named entry. Without it the entry
    // is an ordinary file or directory, such as one held in cloud storage or compressed.
    private const uint StandsForAnotherEntry = 0x20000000;

    private const uint RelativeTargetFlag = 1;
    private const string AbsolutePrefix = @"\??\";

    /// <summary>
    /// Returns the target stored in the link at <paramref name="path"/>: an absolute drive or network
    /// path, or a relative path. Returns <see langword="null"/> when the entry is not a link. Never
    /// follows the link.
    /// </summary>
    /// <param name="path">An absolute path that Windows uses exactly as written.</param>
    /// <exception cref="IOException">The link could not be read, or its target is not supported.</exception>
    public static string? ReadTarget(string path)
    {
        const uint GetReparsePoint = 0x000900A8;
        const int NotAReparsePoint = 4390;
        const int MaxReparseDataSize = 16 * 1024;

        using var handle = WindowsEntryReader.OpenWithoutFollowing(path);
        var data = new byte[MaxReparseDataSize];
        if (!DeviceIoControl(handle, GetReparsePoint, 0, 0, data, (uint)data.Length, out var length, 0))
        {
            var error = Marshal.GetLastPInvokeError();
            return error == NotAReparsePoint ? null : throw WindowsEntryReader.ReadFailed(error);
        }

        return ParseTarget(data.AsSpan(0, (int)length), IsOnNetwork(path)) is { } target
            ? WindowsVolumePath.Translate(target, path, WindowsVolumePath.GetMountPaths)
            : null;
    }

    /// <summary>Interprets the data <see cref="ReadTarget"/> reads. Separate so every form can be tested.</summary>
    /// <param name="data">A <c>REPARSE_DATA_BUFFER</c>.</param>
    /// <param name="isOnNetwork">Whether the link itself is on another machine.</param>
    /// <returns>
    /// The target, which may still start with a volume id, or <see langword="null"/> when the data does
    /// not describe a link.
    /// </returns>
    /// <exception cref="IOException">The data is malformed, or its target is not supported.</exception>
    internal static string? ParseTarget(ReadOnlySpan<byte> data, bool isOnNetwork)
    {
        const int SharedFieldsSize = 16;
        const int FlagsSize = 4;

        if (data.Length < sizeof(uint))
            throw Unsupported();

        var tag = BinaryPrimitives.ReadUInt32LittleEndian(data);
        var isSymbolicLink = tag == SymbolicLinkTag;
        if (!isSymbolicLink && tag != JunctionTag)
            return (tag & StandsForAnotherEntry) == 0 ? null : throw Unsupported();

        // The server follows its own junctions, so "C:\x" there names the server's drive, not ours.
        if (!isSymbolicLink && isOnNetwork)
            throw Unsupported();

        var textStart = SharedFieldsSize + (isSymbolicLink ? FlagsSize : 0);
        if (data.Length < textStart)
            throw Unsupported();

        var start = textStart + BinaryPrimitives.ReadUInt16LittleEndian(data[8..]);
        var length = BinaryPrimitives.ReadUInt16LittleEndian(data[10..]);
        if (start + length > data.Length)
            throw Unsupported();

        var target = Encoding.Unicode.GetString(data.Slice(start, length));
        var isRelative = isSymbolicLink
            && (BinaryPrimitives.ReadUInt32LittleEndian(data[SharedFieldsSize..]) & RelativeTargetFlag) != 0;

        return isRelative ? CheckRelative(target) : CheckAbsolute(target);
    }

    private static string CheckRelative(string target)
    {
        // Windows does not treat '/' as a separator here, or drop a trailing space or dot.
        var isPlain = target.Length > 0
            && !PathSyntax.IsDevice(target)
            && !target.Contains(':')
            && !target.Contains('/')
            && !target.StartsWith(@"\\", StringComparison.Ordinal)
            && target.Split('\\').All(name => name is "." or ".." || !PathSyntax.HasAmbiguousName(name));

        return isPlain ? target : throw Unsupported();
    }

    private static string CheckAbsolute(string target)
    {
        if (!target.StartsWith(AbsolutePrefix, StringComparison.Ordinal) || target.Contains('/'))
            throw Unsupported();

        if (WindowsVolumePath.HasVolumeId(target))
            return target;

        // Leaves every form except a drive or network path unchanged, so those fail the next check.
        var plainTarget = PathSyntax.RemoveExtendedPrefix(target);
        return PathSyntax.IsExact(PathSyntax.RestoreRoot(PathSyntax.TrimSeparators(plainTarget)))
            ? plainTarget
            : throw Unsupported();
    }

    // The walk was already allowed to reach this link, so asking about its drive contacts nothing new.
    private static bool IsOnNetwork(string path) =>
        PathSyntax.IsNetwork(path)
        || new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network;

    /// <summary>The failure for a target that Windows and the sandbox might read differently.</summary>
    internal static IOException Unsupported() =>
        new("The link's target is not one the sandbox can follow safely.");

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle handle, uint code, nint input, uint inputSize,
        [Out] byte[] output, uint outputSize, out uint returned, nint overlapped);
}
