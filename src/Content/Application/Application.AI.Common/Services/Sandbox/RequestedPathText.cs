using Domain.Common.Helpers;

namespace Application.AI.Common.Services.Sandbox;

/// <summary>
/// Normalizes a path that came from a model or a caller, from its text alone. Used when no
/// <see cref="Interfaces.Sandbox.IPathCanonicalizer"/> is registered, so nothing here may touch the disk.
/// </summary>
internal static class RequestedPathText
{
    /// <summary>
    /// Returns the normalized form of <paramref name="path"/>. Returns <see langword="null"/> for a
    /// device path, for a network path outside <paramref name="trustedPaths"/>, for a path with a
    /// name Windows would not use exactly as written, and for any Windows path containing <c>~</c>.
    /// </summary>
    /// <remarks>
    /// A name with <c>~</c> may be a short name for a denied directory, and only looking it up would
    /// tell. That lookup could contact another machine, so even an ordinary name with <c>~</c> is
    /// refused. A host whose tools need such names must register a canonicalizer.
    /// </remarks>
    /// <param name="path">A fully qualified path, exactly as it was requested.</param>
    /// <param name="trustedPaths">Paths an operator configured as allowed.</param>
    public static string? Normalize(string path, IReadOnlyList<string> trustedPaths)
    {
        if (PathSyntax.IsDevice(path))
            return null;

        if (OperatingSystem.IsWindows() && path.Contains('~'))
            return null;

        var text = PathSyntax.TrimSeparators(PathSyntax.GetFullPathWithoutLookup(path));
        if (!PathSyntax.IsExact(PathSyntax.RestoreRoot(text)))
            return null;

        return PathSyntax.IsNetwork(text) && !trustedPaths.Any(trusted => IsInside(text, trusted))
            ? null
            : text;
    }

    private static bool IsInside(string text, string? trusted) =>
        trusted is not null
        && Path.IsPathFullyQualified(trusted)
        && ConfiguredPath.TryNormalize(trusted, out var place)
        && PathScope.IsSameOrUnderNormalized(text, place);
}
