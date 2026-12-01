using Domain.Common.Helpers;
using Infrastructure.AI.Skills;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Infrastructure.AI.Tools;

/// <summary>
/// One-shot startup validator that refuses to boot when the file-system tool may write into a directory
/// that skill or agent content is loaded from (#824).
/// </summary>
/// <remarks>
/// <para>
/// <b>The exposure.</b> The agent registry hot-reloads <c>AGENT.md</c> files (<c>WatchForChanges</c> is on by
/// default) and the skill registry does the same for <c>SKILL.md</c>; even with watching off, the next refresh
/// or restart picks them up. If an allowed base path overlaps one of those roots, a file the model writes with
/// the file-system tool becomes a registered agent or skill, with whatever tool list its front matter claims.
/// <c>ManifestSecurityGate</c> scans that content, but it is the only barrier, and a content scan is not a
/// substitute for keeping the model's write surface away from the registry. This is a runtime writer of agent
/// <em>content</em>, not of agent roots, which is why <c>AgentsConfig</c> being configuration-only does not
/// cover it. The bundle staging root is included for the same reason: skill content is read from it at run
/// time (<see cref="SkillContentRoots.All"/>), and <c>BundleStagingService</c> only keeps it apart from the
/// discovery roots, not from the file-system tool's allowed paths.
/// </para>
/// <para>
/// <b>Either direction counts.</b> An allowed base path that contains a root (the repository-root style grant)
/// and one that sits inside a root (<c>agents/team-a/workspace</c>) are both exploitable, because the
/// registries scan nested directories.
/// </para>
/// <para>
/// <b>Paths are resolved by the sandbox's own rules.</b> Each side goes through its own
/// <see cref="SandboxPathCanonicalizer"/>, so this check compares the same locations the sandbox enforces and
/// contacts no place that nobody named. Every link is resolved, including one in a <em>parent</em> directory
/// (macOS <c>/var</c> to <c>/private/var</c>, a symlinked app directory in a container), because it makes the
/// same directory appear under two spellings.
/// </para>
/// <para>
/// <b>When a path cannot be resolved.</b> A loop of links, or too many, is a refusal on either side. A path
/// that cannot be inspected is logged and compared as far as it is known. One that leads to a place nobody
/// named is logged and skipped, because nothing in it is allowed. An allowed base path that is not usable is a
/// refusal. A content root like that is logged, as the registries skip it. If that is because of a link that
/// cannot be followed, it is still compared as far as it is known. Otherwise there is nothing to compare.
/// </para>
/// <para>
/// <b>Roots are read when the host starts, and this validator is registered after
/// <c>PluginStartupLoader</c>.</b> Plugins append their skill directories to the live configuration there.
/// Hosted services start in registration order under the Generic Host's default (sequential) start, which every
/// host in this repo uses, as does the sibling <c>PluginToolBoundaryStartupValidator</c>. A host that opts into
/// <c>HostOptions.ServicesStartConcurrently</c> would lose that guarantee.
/// </para>
/// <para>
/// <b>Not covered, stated rather than implied:</b> UNC aliases of a local drive (<c>\\localhost\C$\...</c>) and
/// <c>SUBST</c>/mapped drives, which no path comparison can see through; a case-only difference on a
/// case-insensitive file system that is not Windows (macOS), because the comparison there is ordinal; and a
/// configuration edited after boot, the same boundary the sibling <see cref="FileSystemSandboxStartupValidator"/>
/// has.
/// </para>
/// </remarks>
public sealed class FileSystemDiscoveryOverlapStartupValidator : IHostedService
{
    private readonly IReadOnlyList<string> _allowedBasePaths;
    private readonly Func<IEnumerable<string>> _rootPaths;
    private readonly ILogger<FileSystemDiscoveryOverlapStartupValidator> _logger;
    private readonly SandboxFileProbe? _probe;

    /// <summary>Initializes a new <see cref="FileSystemDiscoveryOverlapStartupValidator"/>.</summary>
    /// <param name="allowedBasePaths">
    /// The base paths the file-system tool may reach, exactly as registered with
    /// <c>FileSystemService</c>, so the assertion covers the paths the service enforces.
    /// </param>
    /// <param name="rootPaths">
    /// Returns the paths skill or agent content is loaded from, as configured (relative entries are resolved
    /// here, one at a time, so a malformed entry can be skipped). A function rather than a list because it is
    /// evaluated at <see cref="StartAsync"/>, after plugins have extended the configuration.
    /// </param>
    /// <param name="logger">Logger for the validation outcome.</param>
    public FileSystemDiscoveryOverlapStartupValidator(
        IReadOnlyList<string> allowedBasePaths,
        Func<IEnumerable<string>> rootPaths,
        ILogger<FileSystemDiscoveryOverlapStartupValidator> logger)
        : this(allowedBasePaths, rootPaths, logger, probe: null)
    {
    }

    /// <summary>Lets tests replace the file system.</summary>
    internal FileSystemDiscoveryOverlapStartupValidator(
        IReadOnlyList<string> allowedBasePaths,
        Func<IEnumerable<string>> rootPaths,
        ILogger<FileSystemDiscoveryOverlapStartupValidator> logger,
        SandboxFileProbe? probe)
    {
        ArgumentNullException.ThrowIfNull(allowedBasePaths);
        ArgumentNullException.ThrowIfNull(rootPaths);
        ArgumentNullException.ThrowIfNull(logger);

        _allowedBasePaths = allowedBasePaths;
        _rootPaths = rootPaths;
        _logger = logger;
        _probe = probe;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">
    /// An allowed base path overlaps a root skill or agent content is loaded from, or is not a usable path.
    /// Also thrown when the links in a path on either side could not be fully resolved.
    /// </exception>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Tolerance differs by side. A content root that is not a usable path is logged, as the registries
        // skip it. An allowed base path that is not usable is a refusal, because it can never be checked.
        var bases = ResolveAll(_allowedBasePaths, "allowed base path", skipUnusable: false);
        var roots = ResolveAll(_rootPaths(), "skill/agent root", skipUnusable: true);

        var overlaps = (from allowed in bases
                        from root in roots
                        where PathScope.IsSameOrUnderNormalized(allowed, root)
                              || PathScope.IsSameOrUnderNormalized(root, allowed)
                        select new Overlap(allowed, root))
            .ToList();

        if (overlaps.Count == 0)
            return Task.CompletedTask;

        // Logged structurally as well as thrown: the exception message is one string for a human, while
        // these fields are what a log query can group and alert on.
        _logger.LogError(
            "Refusing to start: file-system tool allowed base path {AllowedBasePath} overlaps the skill/agent " +
            "content root {ContentRoot} ({OverlapCount} overlap(s) total).",
            overlaps[0].AllowedBasePath,
            overlaps[0].ContentRoot,
            overlaps.Count);

        throw new InvalidOperationException(BuildFailureMessage(overlaps));
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private readonly record struct Overlap(string AllowedBasePath, string ContentRoot);

    /// <summary>
    /// Resolves each configured path to the directory it really names. See the class remarks for what
    /// happens to one that cannot be resolved.
    /// </summary>
    private List<string> ResolveAll(IEnumerable<string> paths, string kind, bool skipUnusable)
    {
        var settings = new List<string>();
        foreach (var path in paths.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            try
            {
                settings.Add(SkillContentRoots.Resolve(path));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                HandleUnusable(path, kind, skipUnusable, ex);
            }
        }

        // One canonicalizer for each side: naming a place on one side must not let the other contact it.
        return [.. new SandboxPathCanonicalizer(settings, _probe).Roots
            .Where(root => IsComparable(root, kind, skipUnusable))
            .Select(root => root.Location!)
            .Distinct(PathScope.Comparer)];
    }

    private bool IsComparable(SandboxRoot root, string kind, bool skipUnusable)
    {
        switch (root.Status)
        {
            case SandboxPathStatus.Resolved:
                return true;

            case SandboxPathStatus.Unreadable:
                // The sandbox enforces the same point, so the comparison covers what it allows.
                _logger.LogError(
                    "The {Kind} {Path} could not be inspected, so it is compared only as far as it is known. " +
                    "Check that it is available. On Windows, this account needs the \"Read attributes\" " +
                    "permission on each directory and link in it", kind, root.Setting);
                return true;

            case SandboxPathStatus.NotNamed:
                // Nothing in it is allowed, so it cannot overlap anything.
                _logger.LogError(
                    "The {Kind} {Path} leads to a network location, or a drive Windows does not list as a local " +
                    "disk, that is not also configured in the same list. Nothing in it can be used", kind, root.Setting);
                return false;

            case SandboxPathStatus.Unusable:
                // The part before an unsupported link is still allowed, so it is still compared.
                HandleUnusable(root.Setting, kind, skipUnusable);
                return root.Location is not null;

            case SandboxPathStatus.TooManyLinks:
                // Not knowing where a path leads is a refusal: an unresolved link could point into (or out of)
                // a content root.
                throw new InvalidOperationException(
                    $"The {kind} '{root.Setting}' contains links that could not be fully resolved, so it cannot " +
                    "be shown not to overlap the skill/agent content roots. Point the setting at a directory " +
                    "without a long or cyclic link chain.");

            default:
                throw new InvalidOperationException(
                    $"The {kind} '{root.Setting}' has an unknown status, {root.Status}, so it cannot be shown " +
                    "not to overlap the skill/agent content roots.");
        }
    }

    private void HandleUnusable(string path, string kind, bool skip, Exception? error = null)
    {
        if (!skip)
        {
            throw new InvalidOperationException(
                $"The {kind} '{path}' is not a usable path, so it cannot be shown not to overlap the " +
                "skill/agent content roots.", error);
        }

        // Tolerated here as it is by the registries, rather than turned into a failed boot with an
        // unrelated stack trace.
        _logger.LogWarning(
            error,
            "The {Kind} '{Path}' is not a usable path, so only a part of it that is known, if any, is checked " +
            "for overlap",
            kind, path);
    }

    private static string BuildFailureMessage(IReadOnlyList<Overlap> overlaps)
    {
        var detail = string.Join(
            "; ",
            overlaps.Select(o => $"allowed base path '{o.AllowedBasePath}' overlaps content root '{o.ContentRoot}'"));

        return
            $"{overlaps.Count} file-system tool allowed base path{(overlaps.Count == 1 ? " overlaps" : "s overlap")} " +
            $"a directory skill or agent content is loaded from: {detail}. A file the model writes there as " +
            "AGENT.md or SKILL.md would be registered as a live agent or skill with whatever tools its front " +
            "matter claims, leaving the manifest content scan as the only barrier. " +
            "Fix: narrow AppConfig:Infrastructure:FileSystem:AllowedBasePaths so it neither contains nor sits " +
            "inside AppConfig:AI:Skills / AppConfig:AI:Agents paths or the bundle staging root " +
            "(AppConfig:AI:BundleExecution:TempRoot); the shipped default, 'workspace', already satisfies this.";
    }
}
