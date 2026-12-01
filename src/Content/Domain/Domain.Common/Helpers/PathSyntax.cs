namespace Domain.Common.Helpers;

/// <summary>
/// Questions about a path that are answered from its text alone, without touching the file system.
/// </summary>
/// <remarks>
/// A security check must be able to refuse a path before anything looks it up, because on Windows
/// looking up <c>\\host\share\x</c> connects to that host. On other platforms network and device
/// prefixes and trailing-character trimming do not exist, so those questions answer
/// <see langword="false"/>.
/// </remarks>
public static class PathSyntax
{
    // Stands in for '~' while a path is made absolute. A private-use character has no meaning to
    // Windows path rules, so it survives the rewrite unchanged and can be swapped back.
    private const char TildeStandIn = (char)0xE07E;

    /// <summary>
    /// True for the Windows device forms: <c>\\?\</c>, <c>\\.\</c> and <c>\??\</c>, with either kind
    /// of separator. These bypass normal path rules and can reach devices, pipes, and network shares.
    /// </summary>
    /// <param name="path">The path text to classify.</param>
    public static bool IsDevice(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        if (!OperatingSystem.IsWindows() || path.Length < 3 || !IsSeparator(path[0]))
            return false;

        var isWin32Prefix = IsSeparator(path[1]) && path[2] is '?' or '.';
        var isNtPrefix = path[1] == '?' && path[2] == '?';

        return (isWin32Prefix || isNtPrefix) && (path.Length == 3 || IsSeparator(path[3]));
    }

    /// <summary>
    /// True for a Windows network path such as <c>\\host\share</c>, with either kind of separator.
    /// Device forms are reported by <see cref="IsDevice"/> instead.
    /// </summary>
    /// <param name="path">The path text to classify.</param>
    public static bool IsNetwork(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        return OperatingSystem.IsWindows()
            && path.Length >= 2
            && IsSeparator(path[0])
            && IsSeparator(path[1])
            && !IsDevice(path);
    }

    /// <summary>
    /// True for a Windows path such as <c>C:folder</c>, which is relative to whatever directory is
    /// current on that drive and so has no fixed meaning.
    /// </summary>
    /// <param name="path">The path text to classify.</param>
    public static bool IsDriveRelative(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        return OperatingSystem.IsWindows()
            && StartsWithDrive(path)
            && (path.Length == 2 || !IsSeparator(path[2]));
    }

    /// <summary>
    /// Returns the same result as <see cref="Path.GetFullPath(string)"/> except that Windows short
    /// names (<c>PROGRA~1</c>) are left as written, because expanding one looks it up on disk.
    /// </summary>
    /// <param name="path">The path to make absolute.</param>
    /// <exception cref="ArgumentException">
    /// The path is not valid, or contains both <c>~</c> and the private-use character this method
    /// reserves.
    /// </exception>
    public static string GetFullPathWithoutLookup(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        if (!OperatingSystem.IsWindows() || !path.Contains('~'))
            return Path.GetFullPath(path);

        return Path.GetFullPath(HideTildes(path)).Replace(TildeStandIn, '~');
    }

    /// <summary>
    /// Returns the same result as <see cref="Path.GetFullPath(string, string)"/> except that Windows
    /// short names are left as written, as for <see cref="GetFullPathWithoutLookup(string)"/>.
    /// </summary>
    /// <param name="path">The path to make absolute.</param>
    /// <param name="basePath">The absolute directory a relative <paramref name="path"/> starts from.</param>
    /// <exception cref="ArgumentException">
    /// Either path is not valid, <paramref name="basePath"/> is not absolute, or one path contains
    /// <c>~</c> and either contains the private-use character this method reserves.
    /// </exception>
    public static string GetFullPathWithoutLookup(string path, string basePath)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(basePath);

        if (!OperatingSystem.IsWindows() || !(path.Contains('~') || basePath.Contains('~')))
            return Path.GetFullPath(path, basePath);

        return Path.GetFullPath(HideTildes(path), HideTildes(basePath)).Replace(TildeStandIn, '~');
    }

    /// <summary>
    /// True when any name in a Windows path ends in a space or a dot, or contains a colon.
    /// Windows drops a trailing space or dot in some positions and keeps it in others, so the same
    /// text can name two entries. A colon does the reverse and gives one entry a second name:
    /// <c>folder::$INDEX_ALLOCATION</c> is <c>folder</c>.
    /// </summary>
    /// <param name="fullPath">
    /// A single name, or a path already made absolute once, for example by
    /// <see cref="GetFullPathWithoutLookup(string)"/>.
    /// </param>
    public static bool HasAmbiguousName(string fullPath)
    {
        ArgumentNullException.ThrowIfNull(fullPath);

        return OperatingSystem.IsWindows()
            && fullPath
                .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Skip(StartsWithDrive(fullPath) ? 1 : 0)
                .Any(name => name.EndsWith(' ') || name.EndsWith('.') || name.Contains(':'));
    }

    /// <summary>
    /// True when Windows uses <paramref name="fullPath"/> exactly as written. Checking a path means
    /// nothing unless the path is then used unchanged, so this must hold for every path handed to the
    /// file system. Always true on other platforms, which never rewrite a path.
    /// </summary>
    /// <param name="fullPath">
    /// An absolute path. A drive root needs its separator; see <see cref="RestoreRoot"/>.
    /// </param>
    public static bool IsExact(string fullPath)
    {
        ArgumentNullException.ThrowIfNull(fullPath);

        if (!OperatingSystem.IsWindows())
            return true;

        return fullPath.Length > 0
            && !IsDevice(fullPath)
            && !HasAmbiguousName(fullPath)
            && !(fullPath.Contains('~') && fullPath.Contains(TildeStandIn))
            && GetFullPathWithoutLookup(fullPath) == fullPath;
    }

    /// <summary>
    /// Does the same as <see cref="IsExact"/> for a path whose trailing separators were removed, so a
    /// drive root without its separator is accepted.
    /// </summary>
    /// <param name="trimmedPath">A path returned by <see cref="TrimSeparators"/>.</param>
    public static bool IsExactTrimmed(string trimmedPath) => IsExact(RestoreRoot(trimmedPath));

    /// <summary>
    /// Rewrites <c>\\?\C:\x</c> as <c>C:\x</c> and <c>\\?\UNC\host\share</c> as
    /// <c>\\host\share</c>, so one place has one spelling. Any other path is returned unchanged.
    /// </summary>
    /// <param name="path">The path text to rewrite.</param>
    public static string RemoveExtendedPrefix(string path)
    {
        const int PrefixLength = 4;
        const string NetworkMarker = @"UNC\";

        if (!IsDevice(path) || path.Length <= PrefixLength || path[2] != '?')
            return path;

        var rest = path[PrefixLength..].Replace('/', '\\');
        if (rest.StartsWith(NetworkMarker, StringComparison.OrdinalIgnoreCase))
            return @"\\" + rest[NetworkMarker.Length..];

        return StartsWithDrive(rest) && rest.Length > 2 && rest[2] == '\\' ? rest : path;
    }

    /// <summary>
    /// Removes trailing separators from an absolute path, producing the form
    /// <see cref="PathScope.IsSameOrUnderNormalized"/> compares. Unlike
    /// <see cref="PathScope.Normalize"/> it never reinterprets the text, so applying it twice gives
    /// the same result as applying it once.
    /// </summary>
    /// <param name="fullPath">An absolute path.</param>
    public static string TrimSeparators(string fullPath)
    {
        ArgumentNullException.ThrowIfNull(fullPath);

        return fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>
    /// Reverses <see cref="TrimSeparators"/> for the two roots it makes unusable: <c>C:</c> means the
    /// current directory on that drive rather than <c>C:\</c>, and an empty string is no path at all.
    /// </summary>
    /// <param name="trimmedPath">An absolute path without trailing separators.</param>
    public static string RestoreRoot(string trimmedPath)
    {
        ArgumentNullException.ThrowIfNull(trimmedPath);

        if (trimmedPath.Length == 0 && !OperatingSystem.IsWindows())
            return Path.DirectorySeparatorChar.ToString();

        return trimmedPath.Length == 2 && IsDriveRelative(trimmedPath)
            ? trimmedPath + Path.DirectorySeparatorChar
            : trimmedPath;
    }

    private static string HideTildes(string path) =>
        path.Contains(TildeStandIn)
            ? throw new ArgumentException("Path contains an unsupported character.", nameof(path))
            : path.Replace('~', TildeStandIn);

    private static bool StartsWithDrive(string path) =>
        path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';

    private static bool IsSeparator(char value) => value is '\\' or '/';
}
