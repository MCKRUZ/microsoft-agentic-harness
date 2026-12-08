using Application.AI.Common.Interfaces.Sandbox;

namespace Infrastructure.AI.Tools;

/// <summary>
/// Gives the per-tool permission check the same path resolution that <see cref="SandboxedPathGuard"/>
/// uses, as an <see cref="IPathCanonicalizer"/>, so the two agree on what a path names.
/// </summary>
/// <remarks>
/// The permission check runs before the sandbox, on the same model-supplied path. It must therefore
/// refuse a network place nobody named before contacting it, by the same rules. See
/// <see cref="SandboxPathCanonicalizer"/>.
/// </remarks>
internal sealed class FileSystemPathCanonicalizer : IPathCanonicalizer
{
    // Built on first use, because resolving the roots reads the disk and may contact a network root.
    private readonly Lazy<SandboxPathCanonicalizer> _canonicalizer;

    /// <summary>Initializes a new instance of the <see cref="FileSystemPathCanonicalizer"/> class.</summary>
    /// <param name="sandboxRoots">
    /// The file tool's allowed roots. A root on a network or mapped drive stays usable when a
    /// permission profile only lists denied paths, because it is trusted here.
    /// </param>
    /// <param name="probe">Answers every path question. Optional; tests replace it.</param>
    public FileSystemPathCanonicalizer(IEnumerable<string> sandboxRoots, SandboxFileProbe? probe = null)
    {
        ArgumentNullException.ThrowIfNull(sandboxRoots);

        string[] roots = [.. sandboxRoots];
        _canonicalizer = new Lazy<SandboxPathCanonicalizer>(() => new SandboxPathCanonicalizer(roots, probe));
    }

    /// <inheritdoc />
    public string? Canonicalize(string normalizedPath) => _canonicalizer.Value.Canonicalize(normalizedPath);

    /// <inheritdoc />
    public string? CanonicalizeRequest(string path, IReadOnlyList<string> trustedPaths)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(trustedPaths);

        // A relative entry matches nothing in the permission check, so it earns no trust here. An
        // entry can be null despite its type, when the configured list contains a JSON null.
        return _canonicalizer.Value.ResolveRequest(
            path, trustedPaths.Where(trusted => trusted is not null && Path.IsPathFullyQualified(trusted)));
    }
}
