using Domain.Common.Helpers;

namespace Infrastructure.AI.Tools;

/// <summary>
/// Resolves file-system paths to their real locations for one set of allowed roots, so an alias
/// cannot sidestep a comparison against the real location.
/// </summary>
/// <remarks>
/// <para>
/// Shared by <see cref="SandboxedPathGuard"/>, <see cref="FileSystemPathCanonicalizer"/> and
/// <see cref="FileSystemSandboxStartupValidator"/>. All three ask which entry a path really names. If
/// their answers differed, a startup check could pass a folder layout the sandbox then treats as
/// overlapping, or a permission check could judge a different file from the one opened.
/// </para>
/// <para>
/// <b>Trust.</b> On Windows, a network place, or a drive Windows does not list as a local disk, is
/// contacted only when an operator named it. A link earns no trust for the place it leads to, because
/// a tool may have made the link. When a root is reached through a link to such a place, the operator
/// must name that place as a root too. There are no exceptions.
/// </para>
/// <para>
/// <b>Unreadable entries.</b> Nothing below an entry this process may not inspect is ever asked
/// about, so a path through one is not resolved. On Windows, the account needs the "Read attributes"
/// permission on each directory and link in a path, but needs no other access to those above it.
/// </para>
/// <para>
/// Every link in a path is resolved, including links in parent directories, and Windows 8.3 short
/// names are expanded (<c>PROGRA~1</c> becomes <c>Program Files</c>). A name that does not exist is
/// left as written: a protected directory that does not exist holds nothing to protect.
/// </para>
/// <para>
/// Hard links are deliberately <em>not</em> covered, and cannot be: a hard link is a second
/// directory entry for the same file, not a reparse point, so there is no link target to
/// resolve and the canonical form of a hard link is the hard link itself. No path-based
/// canonicalization can close that, and no allowlist geometry can either — a hard link needs
/// only the same volume as its target. It is closed instead by asking the operating system for
/// the file's link count, via <see cref="HardLinkInspector"/>, at the point of use.
/// </para>
/// </remarks>
internal sealed class SandboxPathCanonicalizer
{
    private readonly SandboxPathResolver _resolver;
    private readonly SandboxTouchPolicy _policy;

    /// <summary>
    /// Initializes a new instance of the <see cref="SandboxPathCanonicalizer"/> class, resolving the
    /// roots. Never throws because of a root's value.
    /// </summary>
    /// <param name="allowedRoots">The configured roots. Blank entries are ignored.</param>
    /// <param name="probe">Answers every path question. Optional; tests replace it.</param>
    public SandboxPathCanonicalizer(IEnumerable<string> allowedRoots, SandboxFileProbe? probe = null)
    {
        ArgumentNullException.ThrowIfNull(allowedRoots);

        probe ??= SandboxFileProbe.Default;
        _resolver = new SandboxPathResolver(probe);

        string[] settings = [.. allowedRoots.Where(root => !string.IsNullOrWhiteSpace(root))];
        var named = settings.Select(NormalizeOrNull).ToList();
        var namedPlaces = new SandboxTouchPolicy(probe, named.OfType<string>());
        Roots = [.. settings.Zip(named, (setting, path) => ToRoot(setting, path, namedPlaces))];
        _policy = namedPlaces.With([], Roots.Where(root => root.IsResolved).Select(root => root.Location!));
    }

    /// <summary>The configured roots, in order, including any that are unusable.</summary>
    public IReadOnlyList<SandboxRoot> Roots { get; }

    /// <summary>
    /// Resolves a path that came from a model or a caller, or returns <see langword="null"/> when it
    /// must be refused. Refuses a network place nobody named before contacting it.
    /// </summary>
    /// <param name="path">A rooted path, exactly as it was requested.</param>
    /// <param name="alsoNamed">Configured paths that may be inspected besides the roots. Optional.</param>
    public string? ResolveRequest(string path, IEnumerable<string>? alsoNamed = null) =>
        ExamineRequest(path, alsoNamed).Location;

    /// <summary>
    /// Does the same as <see cref="ResolveRequest"/>, and also reports why a path must be refused.
    /// </summary>
    /// <param name="path">As for <see cref="ResolveRequest"/>.</param>
    /// <param name="alsoNamed">As for <see cref="ResolveRequest"/>.</param>
    public SandboxPathResolution ExamineRequest(string path, IEnumerable<string>? alsoNamed = null)
    {
        var places = (alsoNamed ?? []).Select(NormalizeOrNull).OfType<string>().ToList();

        // Without a short name, the location of a network place is its own text, inside another named
        // place, or on a local disk. All of those may already be inspected, so there is no need to
        // contact it here.
        var shortNamed = places.Where(place => PathSyntax.IsNetwork(place) && place.Contains('~'));
        return _resolver.Resolve(path, _policy.With(places, shortNamed.Select(Canonicalize).OfType<string>()));
    }

    /// <summary>
    /// Resolves a path an operator configured, or returns <see langword="null"/> when its real
    /// location cannot be established. The path itself may be contacted, so never pass one that came
    /// from a model or a caller. Use <see cref="ResolveRequest"/> for those.
    /// </summary>
    /// <param name="normalizedPath">A path returned by <see cref="ConfiguredPath.TryNormalize"/>.</param>
    public string? Canonicalize(string normalizedPath) =>
        _resolver.ResolveConfigured(normalizedPath, _policy.With([normalizedPath])).Location;

    /// <summary>
    /// Does the same as <see cref="Canonicalize"/> for a setting that has not been normalized. Also
    /// returns <see langword="null"/> when it is not a usable path.
    /// </summary>
    /// <param name="setting">The path exactly as it was configured.</param>
    public string? CanonicalizeSetting(string setting) => ExamineSetting(setting).Location;

    /// <summary>
    /// Does the same as <see cref="CanonicalizeSetting"/>, and also reports why the setting could not
    /// be resolved.
    /// </summary>
    /// <param name="setting">As for <see cref="CanonicalizeSetting"/>.</param>
    public SandboxPathResolution ExamineSetting(string setting) =>
        NormalizeOrNull(setting) is { } normalized
            ? _resolver.ResolveConfigured(normalized, _policy.With([normalized]))
            : new SandboxPathResolution(SandboxPathStatus.Unusable);

    private SandboxRoot ToRoot(string setting, string? normalizedPath, SandboxTouchPolicy namedPlaces)
    {
        if (normalizedPath is null)
            return new SandboxRoot(setting, null, SandboxPathStatus.Unusable);

        var resolution = _resolver.ResolveConfigured(normalizedPath, namedPlaces);
        return new SandboxRoot(setting, resolution.Location ?? resolution.Furthest, resolution.Status);
    }

    private static string? NormalizeOrNull(string setting) =>
        ConfiguredPath.TryNormalize(setting, out var normalized) ? normalized : null;
}
