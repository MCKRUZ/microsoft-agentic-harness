using Domain.Common.Helpers;

namespace Infrastructure.AI.Tools;

/// <summary>
/// Explains a refusal: tells a path that belongs to a root which cannot be checked right now from one
/// that is outside the sandbox. Never used to allow access.
/// </summary>
/// <remarks>
/// <para>
/// A root's setting can lead through several places before it reaches the real directory, and any of
/// them can be on a drive or share that goes missing. So this remembers every place on the way, and
/// decides from where a request STOPPED. Being on the same drive as a root is not enough.
/// </para>
/// <para>
/// A root is <em>unsettled</em> when it could not be resolved, or when it seemed not to exist only
/// because its drive was missing. Where it leads may not be known yet, so it is looked at again. One
/// that did not exist on a drive that was there is settled: if it is a link later, somebody made that
/// link, and it earns no trust.
/// </para>
/// </remarks>
internal sealed class SandboxRootAvailability
{
    private readonly SandboxPathCanonicalizer _canonicalizer;
    private readonly SandboxFileProbe _probe;
    private readonly IReadOnlyList<KnownRoot> _roots;

    /// <summary>Initializes a new instance of the <see cref="SandboxRootAvailability"/> class.</summary>
    /// <param name="canonicalizer">Resolved the roots, and looks at one again when asked to.</param>
    /// <param name="probe">Answers whether a drive or share is there.</param>
    /// <param name="previous">
    /// What was known before the settings changed. Optional. Used only for a root that still has the
    /// same setting and is unsettled.
    /// </param>
    public SandboxRootAvailability(
        SandboxPathCanonicalizer canonicalizer, SandboxFileProbe probe, SandboxRootAvailability? previous = null)
    {
        ArgumentNullException.ThrowIfNull(canonicalizer);
        ArgumentNullException.ThrowIfNull(probe);

        _canonicalizer = canonicalizer;
        _probe = probe;
        _roots = [.. canonicalizer.Roots.Select(root => ToKnownRoot(root, previous))];
    }

    /// <param name="Setting">The root exactly as it was configured.</param>
    /// <param name="IsResolved">Whether it was resolved when this was built.</param>
    /// <param name="IsSettled">Whether where it leads was known when this was built.</param>
    /// <param name="Kept">The places an unsettled root had before the settings changed.</param>
    /// <param name="Places">Every place on the way to the root, then the root itself, then the kept ones.</param>
    private sealed record KnownRoot(
        string Setting,
        bool IsResolved,
        bool IsSettled,
        IReadOnlyList<string> Kept,
        IReadOnlyList<string> Places);

    /// <summary>
    /// Whether a path the sandbox does not allow belongs to a root that cannot be checked right now.
    /// </summary>
    /// <param name="requested">The path exactly as it was requested.</param>
    /// <param name="resolution">What was found out about it.</param>
    public bool BelongsToUnavailableRoot(string requested, SandboxPathResolution resolution) =>
        _roots.Any(root =>
            IsUnderALostSetting(root, requested, resolution)
            || (resolution.StoppedAt is { } stoppedAt
                && (StoppedOnTheWay(root, stoppedAt, resolution) || StoppedWhereItMoved(root, stoppedAt))));

    private KnownRoot ToKnownRoot(SandboxRoot root, SandboxRootAvailability? previous)
    {
        var isSettled = IsSettled(root.Resolution);
        string[] kept = isSettled || previous is null
            ? []
            : [.. previous._roots.Where(known => known.Setting == root.Setting).SelectMany(known => known.Places)];

        string[] location = root.Resolution.Location is { } resolved ? [resolved] : [];
        string[] places = [.. root.Resolution.Steps.Concat(location).Concat(kept).Distinct(PathScope.Comparer)];
        return new KnownRoot(root.Setting, root.IsResolved, isSettled, kept, places);
    }

    private bool IsSettled(SandboxPathResolution resolution) =>
        resolution.Location is { } location
        && (!resolution.EndsAtMissingName || _probe.IsDrivePresent(location, out _));

    // Compares the request as text, because neither it nor the root has a location to compare. The
    // places on the way are left out: another root's could match, and hide a refusal.
    private bool IsUnderALostSetting(KnownRoot root, string requested, SandboxPathResolution resolution)
    {
        if (resolution.Location is not null
            || !PathScope.IsSameOrUnderNormalized(ToComparableText(requested), ToComparableText(root.Setting)))
        {
            return false;
        }

        var now = _canonicalizer.ExamineSetting(root.Setting);
        return now.Location is null
            && (!root.IsResolved || now.Status is SandboxPathStatus.Unreadable or SandboxPathStatus.NotNamed);
    }

    private bool StoppedOnTheWay(KnownRoot root, string stoppedAt, SandboxPathResolution resolution) =>
        IsInAny(stoppedAt, root.Places)
        && (resolution.Location is null || !_probe.IsDrivePresent(stoppedAt, out _));

    private bool StoppedWhereItMoved(KnownRoot root, string stoppedAt)
    {
        if (root.IsSettled)
            return false;

        var now = _canonicalizer.ExamineSetting(root.Setting);
        return IsSettled(now)
            ? PathScope.IsSameOrUnderNormalized(stoppedAt, now.Location!)
            : IsInAny(stoppedAt, root.Kept);
    }

    private static bool IsInAny(string path, IReadOnlyList<string> places) =>
        places.Any(place => PathScope.IsSameOrUnderNormalized(path, place));

    private static string ToComparableText(string path) =>
        PathSyntax.TrimSeparators(path).Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
}
