using System.Diagnostics.CodeAnalysis;

namespace Domain.Common.Helpers;

/// <summary>
/// Turns a path an operator configured into the one form every path check compares.
/// </summary>
/// <remarks>
/// The sandbox, its startup check and the per-tool permission check must all read a setting the same
/// way. If they did not, a startup check could pass a folder layout that the sandbox then treats as
/// unsafe. Works from the text alone, so a Windows short name (<c>PROGRA~1</c>) is left as written.
/// </remarks>
public static class ConfiguredPath
{
    /// <summary>
    /// Returns <see langword="true"/> and the normalized path, or <see langword="false"/> when the
    /// setting is not a usable path. On Windows that includes a device path and a name that could
    /// mean two things. <c>\\?\C:\x</c> and <c>\\?\UNC\host\share</c> are read as their plain forms,
    /// but only when Windows would use the plain form exactly as written.
    /// </summary>
    /// <param name="path">The configured path.</param>
    /// <param name="normalizedPath">An absolute path without trailing separators.</param>
    public static bool TryNormalize(string path, [NotNullWhen(true)] out string? normalizedPath)
    {
        ArgumentNullException.ThrowIfNull(path);
        normalizedPath = null;

        var plainPath = PathSyntax.RemoveExtendedPrefix(path);
        if (PathSyntax.IsDevice(plainPath))
            return false;

        try
        {
            // The prefix told Windows not to clean the rest. Cleaning it now could name another entry.
            var hadPrefix = plainPath != path;
            if (hadPrefix && !IsExact(PathSyntax.TrimSeparators(plainPath)))
                return false;

            var candidate = PathSyntax.TrimSeparators(PathSyntax.GetFullPathWithoutLookup(plainPath));
            if (!IsExact(candidate))
                return false;

            normalizedPath = candidate;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
    }

    private static bool IsExact(string trimmedPath) =>
        PathSyntax.IsExact(PathSyntax.RestoreRoot(trimmedPath));
}
