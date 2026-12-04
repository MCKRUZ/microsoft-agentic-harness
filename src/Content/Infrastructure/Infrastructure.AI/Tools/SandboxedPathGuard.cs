using Domain.Common.Helpers;
using Microsoft.Extensions.Logging;

namespace Infrastructure.AI.Tools;

/// <summary>
/// Decides whether a path may be touched: the allow/deny geometry, link resolution, and file-identity
/// checks that confine a file-access surface to a configured set of directories.
/// </summary>
/// <remarks>
/// <para>
/// Extracted from <see cref="FileSystemService"/> so the harness can run <em>more than one</em>
/// sandbox without owning more than one implementation of the rules. There are two today and they
/// deliberately permit different directories:
/// </para>
/// <list type="bullet">
///   <item><description>
///     <see cref="FileSystemService"/> — reachable by the model through <see cref="FileSystemTool"/>,
///     and able to <b>write</b>. Confined to <c>AppConfig:Infrastructure:FileSystem:AllowedBasePaths</c>.
///   </description></item>
///   <item><description>
///     <c>SkillFileReader</c> — the harness's own skill loader. Confined to the configured skill
///     content roots and exposes <b>no write operation at all</b>.
///   </description></item>
/// </list>
/// <para>
/// <b>Why they are separate instances rather than one widened allowlist.</b> Skill content lives
/// outside the model's sandbox by default (<c>skills</c> versus <c>workspace</c>), so routing skill
/// loading through the model's own service would have required adding the skill roots to it. That
/// service can write, and <see cref="FileSystemTool"/> exposes its write operation to the model with
/// no approval gate — so the widening would have handed the model the ability to rewrite its own
/// <c>SKILL.md</c> files, including the <c>allowed-tools</c> list that constrains it. Two narrow
/// sandboxes over one shared rulebook is what closes the skill-loading bypass without opening that
/// one (issue #247).
/// </para>
/// </remarks>
internal sealed class SandboxedPathGuard
{
    private static readonly HashSet<string> SystemDirectoryBlocklist = BuildSystemBlocklist();

    // Harness-owned state directories the tool may never read or write, regardless of the
    // configured allowlist. Holds the governance-state database — pending escalations, their
    // resolved verdicts, and change proposals. An agent that could read that file could mine the
    // approval payloads it carries; one that could write it could truncate or corrupt the
    // harness's own governance state. It could NOT forge an approval verdict: every outcome is
    // HMAC-sealed by AttestationGovernanceRecordSealer with a key the agent has no access to, the
    // seal is bound to the row id, and both read paths in EfCoreEscalationStateStore verify it and
    // quarantine on failure. So the exposure this list closes is disclosure and tamper/denial of
    // service, not forgery.
    //
    // Compared as CANONICAL ABSOLUTE PATHS, never as directory names: name matching is
    // defeated by a Windows 8.3 short alias (AGENT-~1) or any other alias that resolves to the
    // same directory but spells it differently. The canonical form comes from the same
    // resolver the database registration uses, so the two cannot drift.
    //
    // This deny list cannot see through a hard link, and nothing path-based can: a hard link is a
    // second directory entry for the same file, not a reparse point, so there is no link target to
    // resolve and its canonical form is itself. That gap is closed by asking about the file's
    // identity instead of its path — see IsSingleLinked — because a hard link needs only the same
    // VOLUME as its target, which no allowlist geometry can prevent.
    //
    // Legitimately EMPTY on a host with no governance state to guard. The composition root
    // (DependencyInjection.ResolveGovernanceStateProtectedPaths) supplies the governance-state
    // directory only when a durable-state toggle is on or a database from an earlier run is still
    // on disk; in the shipped default neither holds. An empty set disarms both this deny list and
    // the identity check below, which is the correct outcome when there is nothing to alias.
    private readonly HashSet<string> _protectedPaths;

    private readonly ILogger _logger;
    private readonly SandboxFileProbe _probe;
    private readonly SandboxPathCanonicalizer _canonicalizer;
    private readonly SandboxRootAvailability _availability;
    // Each allowed base path in canonical form, in configured order, mapped to the configured path made absolute
    // (links not resolved).
    private readonly Dictionary<string, string> _allowedBasePaths;

    /// <summary>
    /// Initializes a new instance of the <see cref="SandboxedPathGuard"/> class.
    /// </summary>
    /// <param name="logger">Receives a warning for every refusal, and the path that caused it.</param>
    /// <param name="allowedBasePaths">
    /// The set of absolute directory paths this guard permits. Paths are canonicalized and normalized
    /// once, here. One that is not a usable path, or leads somewhere it may not, is left out with a
    /// logged error, so it cannot stop the others from working. An empty set denies everything — see
    /// <see cref="AllowedPathCount"/>.
    /// </param>
    /// <param name="protectedPaths">
    /// Absolute directory paths denied even when they fall inside <paramref name="allowedBasePaths"/>.
    /// The deny check wins over the allowlist. Optional; omit for callers with no protected state.
    /// </param>
    /// <param name="probe">Answers every path question. Optional; tests replace it.</param>
    /// <param name="previous">
    /// The guard this one replaces after a settings change. Optional. What it knew about where a root leads
    /// is used only to explain a refusal, and only while that root cannot be found. It never allows access.
    /// </param>
    /// <exception cref="ArgumentException">
    /// A protected path is not a usable path, or cannot be resolved to its real location. Leaving it
    /// out would leave that location open, so nothing is allowed until it is corrected.
    /// </exception>
    public SandboxedPathGuard(
        ILogger logger,
        IEnumerable<string> allowedBasePaths,
        IEnumerable<string>? protectedPaths = null,
        SandboxFileProbe? probe = null,
        SandboxedPathGuard? previous = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(allowedBasePaths);

        _logger = logger;
        _probe = probe ?? SandboxFileProbe.Default;
        _canonicalizer = new SandboxPathCanonicalizer(allowedBasePaths, _probe);
        _availability = new SandboxRootAvailability(_canonicalizer, _probe, previous?._availability);

        // PathScope.Comparer, never a hardcoded StringComparer.OrdinalIgnoreCase: on Linux
        // "/srv/state" and "/srv/State" are two different directories, and case-insensitive
        // hashing would collapse them into one entry. For the deny set that collapse is
        // fail-OPEN — the second protected directory silently stops being protected.
        _allowedBasePaths = new Dictionary<string, string>(PathScope.Comparer);
        _protectedPaths = new HashSet<string>(PathScope.Comparer);

        // Both sets are stored in canonical form (absolute, links resolved, trailing separator
        // trimmed), because the paths compared with them at runtime are in that form too. A literal
        // base would miss whenever it is itself reached through a link.
        foreach (var path in protectedPaths ?? [])
        {
            if (!string.IsNullOrWhiteSpace(path))
                _protectedPaths.Add(ResolveProtected(path));
        }

        foreach (var root in _canonicalizer.Roots)
            AddAllowed(root);
    }

    private string ResolveProtected(string path) =>
        _canonicalizer.CanonicalizeSetting(path)
        ?? throw new ArgumentException(
            $"The protected sandbox path '{path}' is not a usable path, or cannot be resolved to its real location. " +
            "On Windows, this account needs the \"Read attributes\" permission on each directory and link in it.");

    private void AddAllowed(SandboxRoot root)
    {
        if (root.Location is null)
        {
            _logger.LogError(
                "Nothing in sandbox root {Path} is allowed. It is not a usable path, or a link in its path " +
                "leads to a network location, or a drive Windows does not list as a local disk, that " +
                "must also be configured in the same list as this root. If its links lead to several, " +
                "configure each one, spelled as the link spells it",
                root.Setting);
            return;
        }

        if (!root.IsResolved)
        {
            _logger.LogError(
                "Sandbox root {Path} could not be resolved to its real location, so access to it may be " +
                "refused. Check that it is available. On Windows, this account needs the " +
                "\"Read attributes\" permission on each directory and link in it",
                root.Setting);
        }

        _allowedBasePaths.TryAdd(
            root.Location,
            ConfiguredPath.TryNormalize(root.Setting, out var configured) ? configured : root.Setting);
    }

    /// <summary>
    /// The number of directories this guard permits. <b>Zero means every operation is refused</b> —
    /// callers surface that at construction so a misconfiguration shows up in the log rather than
    /// only as a refusal on first use.
    /// </summary>
    public int AllowedPathCount => _allowedBasePaths.Count;

    /// <summary>
    /// The refusal handed to a caller whose path names a file the sandbox cannot prove is unique.
    /// </summary>
    public const string HardLinkDenialMessage =
        "Path names a file the sandbox cannot prove has a single directory entry, so it cannot " +
        "rule out that the file is a hard link aliasing protected harness state.";

    /// <summary>
    /// Resolves a caller-supplied path to an absolute path and validates it against the
    /// sandbox (input validation, allowlist, symlink resolution, file identity, write blocklist).
    /// </summary>
    /// <param name="path">The caller-supplied path, absolute or relative to an allowed base.</param>
    /// <param name="write">When <see langword="true"/>, additionally refuses system directories.</param>
    /// <returns>
    /// The absolute, link-free path that was checked. Callers must open this value and not
    /// <paramref name="path"/>, so that what is opened is what was checked.
    /// </returns>
    /// <exception cref="ArgumentException">The path is empty or contains traversal patterns.</exception>
    /// <exception cref="SandboxPathUnavailableException">
    /// The path belongs to the sandbox, but cannot be checked right now.
    /// </exception>
    /// <exception cref="UnauthorizedAccessException">The path is refused by the sandbox.</exception>
    public string ResolveAndValidate(string path, bool write = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        // Defense-in-depth: reject traversal patterns, null bytes, shell injection
        if (!SecureInputValidatorHelper.ValidateFilePath(path))
            throw new ArgumentException("Path contains invalid characters or traversal patterns.");

        // Nothing here may touch the file system before the resolver has checked the path's text.
        var decision = Path.IsPathRooted(path) ? Decide(path) : DecideRelative(path).Decision;
        if (!decision.Verdict.IsAllowed)
            throw Refuse(decision);

        var fullPath = PathSyntax.RestoreRoot(decision.Verdict.CanonicalPath);

        // Identity, after path. Everything above reasons about what the path spells; this asks the
        // operating system what file it actually names. Only the second question sees a hard link.
        if (!IsSingleLinked(fullPath))
            throw new UnauthorizedAccessException(HardLinkDenialMessage);

        if (write)
            ValidateWriteTarget(fullPath);

        return fullPath;
    }

    /// <summary>
    /// True when <paramref name="fullPath"/> names a file with exactly one directory entry — the
    /// only case in which a path-based sandbox decision about it is trustworthy.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why a path check is not enough.</b> A hard link is a second directory entry for one file,
    /// carrying no reparse point, so it resolves to itself and reads to every check above as an
    /// ordinary workspace file. The startup validator keeps protected directories out of the
    /// allowed tree, which is worth doing, but it is not what closes this: a hard link requires the
    /// same VOLUME as its target, not the same subtree, and the shipped default puts
    /// <c>workspace</c> and <c>.agent-state</c> side by side on one volume. Non-containment is
    /// strictly narrower than volume separation, and volume separation is unreachable anyway
    /// because <c>GovernanceStatePaths.Resolve</c> pins the database under the application base
    /// directory.
    /// </para>
    /// <para>
    /// <b>Fail closed.</b> <see cref="HardLinkInspector.LinkCount.Unknown"/> — an unimplemented
    /// platform (anything but Windows and Linux), a failed platform call, or an untrustworthy
    /// count — denies. A consumer running on such a platform with protected paths configured gets
    /// a closed file tool rather than a silently unguarded one.
    /// </para>
    /// <para>
    /// <b>Scoped to hosts that have something to protect.</b> With no protected paths configured
    /// there is nothing a hard link could alias, so the inspection is skipped outright and callers
    /// with no harness state pay nothing — neither the handle open nor the platform restriction.
    /// This is the shipped default rather than an edge case: the composition root withholds the
    /// governance-state directory until a durable-state toggle is on or a database from an earlier
    /// run exists, so an out-of-the-box host runs this tool on every platform, macOS included.
    /// </para>
    /// </remarks>
    /// <param name="fullPath">An absolute path. Need not exist; a file yet to be created passes.</param>
    public bool IsSingleLinked(string fullPath)
    {
        if (_protectedPaths.Count == 0)
            return true;

        var linkCount = _probe.CountLinks(fullPath);
        if (linkCount == HardLinkInspector.LinkCount.Single)
            return true;

        _logger.LogWarning(
            "Blocked access to a path the sandbox cannot prove is singly-linked: {Path} ({LinkCount})",
            fullPath,
            linkCount);
        return false;
    }

    // The caller gets the same message either way, so it learns nothing about what is on disk.
    private UnauthorizedAccessException Refuse(Decision decision)
    {
        const string message = "Path is outside the allowed sandbox.";
        if (!IsUnavailable(decision))
        {
            _logger.LogWarning("Blocked access to path outside sandbox: {Path}", decision.Verdict.CanonicalPath);
            return new UnauthorizedAccessException(message);
        }

        var error = decision.Resolution.Obstacle?.Error;
        _logger.LogWarning(error, "Blocked access to a path that cannot be checked right now: {Path}", decision.Requested);
        return new SandboxPathUnavailableException(message, error);
    }

    /// <summary>
    /// The allowed base path, as configured but made absolute (links not resolved), that <see cref="ResolveAndValidate"/> would choose
    /// for <paramref name="relativePath"/> now.
    /// </summary>
    /// <returns>
    /// The base path, or null when the path is rooted, blank or refused by the text check <see cref="ResolveAndValidate"/>
    /// makes first, or when no base path is configured. A path that passes the text check but that
    /// <see cref="ResolveAndValidate"/> would then refuse (a protected path, one that leads out of every base path through
    /// a link, or one under a base path that cannot be checked right now) still gets the base path that method chose
    /// before refusing it, so a reader can see where the request would have gone.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The same choice <see cref="ResolveAndValidate"/> makes, after the same text check, so it touches nothing that
    /// method would not. It may check whether the path exists under each base path, as that method does.
    /// </para>
    /// <para>
    /// A base path that cannot be checked right now does not make it throw: the path counts as refused, as above. It
    /// does inspect the file system, though, so an error of a kind the guard does not expect can still escape. A caller
    /// that must not fail has to catch it.
    /// </para>
    /// </remarks>
    public string? FindBaseFolder(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath)
            || !SecureInputValidatorHelper.ValidateFilePath(relativePath) || _allowedBasePaths.Count == 0)
            return null;

        return _allowedBasePaths[DecideRelative(relativePath).BasePath];
    }

    private (Decision Decision, string BasePath) DecideRelative(string path)
    {
        (Decision Decision, string BasePath)? first = null;
        foreach (var basePath in _allowedBasePaths.Keys)
        {
            var decision = Decide(Path.Join(PathSyntax.RestoreRoot(basePath), path));
            if (decision.Verdict.IsAllowed && Exists(PathSyntax.RestoreRoot(decision.Verdict.CanonicalPath)))
                return (decision, basePath);

            // Nothing matched yet, so a new file would go under the first configured root.
            first ??= (decision, basePath);
        }

        return first ?? throw new UnauthorizedAccessException("No allowed base paths configured.");
    }

    private bool Exists(string checkedPath)
    {
        try
        {
            _probe.GetAttributes(checkedPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <inheritdoc cref="SandboxFileProbe.IsDrivePresent"/>
    /// <param name="checkedPath">A path returned by <see cref="ResolveAndValidate"/>.</param>
    /// <param name="error">What the operating system reported. Set only when the drive is not there.</param>
    public bool IsDrivePresent(string checkedPath, out IOException? error) =>
        _probe.IsDrivePresent(checkedPath, out error);

    /// <summary>
    /// The sandbox decision for one path, and the location that decision was made about.
    /// </summary>
    /// <remarks>
    /// The two travel together because separating them is what lets a path escape the sandbox: one
    /// spelling is approved and another is opened.
    /// </remarks>
    /// <param name="IsAllowed">
    /// <see langword="true"/> when the location is inside an allowed root and not protected.
    /// </param>
    /// <param name="CanonicalPath">
    /// The absolute, link-free location without a trailing separator. When the path could not be
    /// resolved safely, <paramref name="IsAllowed"/> is <see langword="false"/> and this is the
    /// original text, which is only suitable for a log.
    /// </param>
    public readonly record struct DirectoryVerdict(bool IsAllowed, string CanonicalPath);

    /// <summary>
    /// A verdict with what led to it. Examining the path again to explain the verdict could give a
    /// different answer.
    /// </summary>
    private readonly record struct Decision(
        string Requested, SandboxPathResolution Resolution, DirectoryVerdict Verdict);

    /// <summary>
    /// Decides whether an existing entry is inside the sandbox, telling one that cannot be checked
    /// right now from one that is refused. Only <see cref="SandboxAccess.Allowed"/> grants access.
    /// </summary>
    /// <param name="entryPath">The entry's absolute path, exactly as it was found.</param>
    public SandboxAccess CheckEntry(string entryPath)
    {
        if (PathSyntax.HasAmbiguousName(Path.GetFileName(entryPath)))
            return SandboxAccess.Refused;

        var decision = Decide(entryPath);
        if (decision.Verdict.IsAllowed)
            return SandboxAccess.Allowed;

        return IsUnavailable(decision) ? SandboxAccess.Unavailable : SandboxAccess.Refused;
    }

    /// <summary>
    /// Decides whether an existing entry, such as one found by listing a directory, is inside the
    /// sandbox, and returns the location to open.
    /// </summary>
    /// <remarks>
    /// An entry whose own name ends in a space or dot, or contains a colon, is refused on Windows.
    /// Cleaning its path could drop that character and so decide about a different entry.
    /// </remarks>
    /// <param name="entryPath">The entry's absolute path, exactly as it was found.</param>
    /// <param name="directoryVerdicts">
    /// <para>
    /// Optional memo of canonical directory path to verdict, scoped to a <em>single</em> search
    /// operation. Without it a recursive search resolves every name in the path of every file it
    /// scans, rather than only in the path of every directory it enters.
    /// </para>
    /// <para>
    /// The scope is deliberately per-operation and must NOT be promoted to a process-lifetime cache.
    /// An agent can create a benign file, let its verdict be recorded, then replace it with a symlink
    /// into the protected directory; a cache that outlives the operation would serve the stale
    /// "allowed" verdict and hand over the approval-verdict database. Per-operation scope bounds that
    /// staleness window to the same window the directory prune already has.
    /// </para>
    /// </param>
    public DirectoryVerdict ResolveVerdict(
        string entryPath, IReadOnlyDictionary<string, DirectoryVerdict>? directoryVerdicts = null)
    {
        if (PathSyntax.HasAmbiguousName(Path.GetFileName(entryPath)))
            return new DirectoryVerdict(false, entryPath);

        return directoryVerdicts is not null
            && TryInheritParentVerdict(entryPath, directoryVerdicts, out var inherited)
                ? inherited
                : Decide(entryPath).Verdict;
    }

    private Decision Decide(string path)
    {
        var resolution = _canonicalizer.ExamineRequest(path);
        var verdict = resolution.Location is { } canonical
            ? DecideLocation(canonical)
            : new DirectoryVerdict(false, path);

        return new Decision(path, resolution, verdict);
    }

    private DirectoryVerdict DecideLocation(string canonical)
    {
        // Deny list wins over the allowlist. Protected directories hold the harness's own
        // governance state — the SQLite database of approval verdicts — and typically sit
        // under a configured base path, so allowlisting alone would leave them reachable.
        // An agent able to read that file could mine approval payloads, and one able to write it
        // could truncate or corrupt the harness's own state; the HMAC seal on every row is what
        // stops it forging a verdict. The tool must not reach it under any configuration.
        if (IsProtected(canonical))
        {
            _logger.LogWarning("Blocked access to protected harness state directory: {Path}", canonical);
            return new DirectoryVerdict(false, canonical);
        }

        // Compared against the CANONICAL path, never the literal one. A junction at
        // workspace\notes pointing at C:\Users\victim\.ssh yields files whose literal paths all
        // look like workspace\notes\..., which satisfy any workspace-rooted allowlist; only the
        // resolved target reveals that they are outside the sandbox. PathScope matches on a
        // directory boundary, so C:\workspace-backup is not mistaken for a child of C:\workspace.
        return new DirectoryVerdict(IsInsideBase(canonical), canonical);
    }

    private bool IsProtected(string canonical) =>
        _protectedPaths.Any(denied => PathScope.IsSameOrUnderNormalized(canonical, denied));

    private bool IsInsideBase(string canonical) =>
        _allowedBasePaths.Keys.Any(basePath => PathScope.IsSameOrUnderNormalized(canonical, basePath));

    /// <summary>
    /// Whether a refused path belongs to the sandbox but cannot be checked right now. Callers use this
    /// to decide how serious a refusal is, never to allow access.
    /// </summary>
    /// <remarks>
    /// A path is unavailable when something inside an allowed root cannot be inspected, or when the path
    /// belongs to a root that is itself unavailable. Otherwise it is refused outright, such as when it is
    /// known to lead elsewhere. So is anything protected, so no detail about protected state is logged.
    /// </remarks>
    private bool IsUnavailable(Decision decision)
    {
        var resolution = decision.Resolution;
        if (resolution.StoppedAt is { } stoppedAt && IsProtected(stoppedAt))
            return false;

        return (resolution.Obstacle is { } obstacle && IsInsideBase(obstacle.Path))
            || _availability.BelongsToUnavailableRoot(decision.Requested, resolution);
    }

    /// <summary>
    /// Decides about a plain file from its already-resolved parent directory, avoiding a walk of the
    /// whole path for every file in a search.
    /// </summary>
    /// <remarks>
    /// Sound only for a plain file. A subdirectory can itself be a protected root, and a link leads
    /// somewhere its parent says nothing about, so both fall through to the full check. This is
    /// enforced here, because a caller that got it wrong would fail open without any sign. A plain
    /// file really is inside its parent, so adding its name to the parent's canonical path gives the
    /// same location a full check would.
    /// </remarks>
    private bool TryInheritParentVerdict(
        string entryPath,
        IReadOnlyDictionary<string, DirectoryVerdict> directoryVerdicts,
        out DirectoryVerdict verdict)
    {
        verdict = default;

        var parent = Path.GetDirectoryName(entryPath);
        if (parent is null
            || !directoryVerdicts.TryGetValue(PathSyntax.TrimSeparators(parent), out var parentVerdict)
            || !parentVerdict.IsAllowed)
        {
            return false;
        }

        try
        {
            var attributes = _probe.GetAttributes(entryPath);
            if (attributes.HasFlag(FileAttributes.Directory)
                || attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException
                                      or UnauthorizedAccessException
                                      or ArgumentException
                                      or NotSupportedException)
        {
            // Unreadable, already gone, or not a usable path: use the full check instead of guessing.
            return false;
        }

        verdict = new DirectoryVerdict(
            true, Path.Join(PathSyntax.RestoreRoot(parentVerdict.CanonicalPath), Path.GetFileName(entryPath)));
        return true;
    }

    private void ValidateWriteTarget(string fullPath)
    {
        foreach (var sysDir in SystemDirectoryBlocklist)
        {
            if (fullPath.StartsWith(sysDir, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Blocked write to system directory: {Path}", fullPath);
                throw new UnauthorizedAccessException("Cannot write to system directories.");
            }
        }
    }

    private static HashSet<string> BuildSystemBlocklist()
    {
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AddIfNotEmpty(dirs, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        AddIfNotEmpty(dirs, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        AddIfNotEmpty(dirs, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        AddIfNotEmpty(dirs, Environment.GetFolderPath(Environment.SpecialFolder.System));

        return dirs;

        static void AddIfNotEmpty(HashSet<string> set, string path)
        {
            if (!string.IsNullOrEmpty(path))
                set.Add(Path.GetFullPath(path));
        }
    }
}
