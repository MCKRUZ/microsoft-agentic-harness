namespace Application.AI.Common.Interfaces.Sandbox;

/// <summary>
/// Resolves an already-normalized filesystem path to its canonical, link-resolved absolute form, so
/// a containment comparison (<see cref="ICapabilityEnforcer"/>'s path scoping) cannot be defeated by a
/// symlink or junction that spells a different path to the same — or a different — location than it
/// appears to name.
/// </summary>
/// <remarks>
/// Implemented in Infrastructure, where filesystem I/O belongs, and consumed here as an interface so
/// <c>CapabilityEnforcer</c> (Application layer) never references the filesystem directly. Optional at
/// every call site that takes one: a host that doesn't register an implementation still gets the
/// normalized-string comparison <c>CapabilityEnforcer</c> falls back to, just without symlink
/// resolution — a real but bounded loss of guarantee, not a broken build. That fallback never touches
/// the disk, so on Windows it also refuses any requested path containing <c>~</c>.
/// </remarks>
public interface IPathCanonicalizer
{
    /// <summary>
    /// Returns the canonical absolute form of a path an operator configured: where a file access at
    /// that path would really go, links included. Returns <see langword="null"/> when that cannot be
    /// established.
    /// </summary>
    /// <remarks>
    /// A name that does not exist is kept as written, because nothing missing can be a link. Never
    /// return the input because something could not be read. A denied path would then be compared
    /// under a name no request resolves to, and the rule would do nothing. When a denied path gives
    /// <see langword="null"/>, the caller must refuse every request. This may contact a network
    /// host, so use <see cref="CanonicalizeRequest"/> for a path that came from a model or a caller.
    /// </remarks>
    /// <param name="normalizedPath">An already path-normalized (absolute, separator-trimmed) input.</param>
    string? Canonicalize(string normalizedPath);

    /// <summary>
    /// Returns the canonical absolute form of a path that came from a model or a caller, or
    /// <see langword="null"/> when it must be refused.
    /// </summary>
    /// <remarks>
    /// Inspecting a Windows network path contacts its host and can send it the process's sign-in
    /// details. So can inspecting a drive letter mapped to one, and so can
    /// <see cref="Path.GetFullPath(string)"/> on a path containing <c>~</c>. An implementation must
    /// therefore decide whether a path may be inspected before it touches the disk, and must make the
    /// same decision about each link target before following it. There is deliberately no default:
    /// only the implementation knows what it touches.
    /// </remarks>
    /// <param name="path">A fully qualified path, exactly as it was requested.</param>
    /// <param name="trustedPaths">
    /// Paths an operator configured as allowed. A network path inside one of these may be inspected.
    /// </param>
    string? CanonicalizeRequest(string path, IReadOnlyList<string> trustedPaths);
}
