using Domain.Common.Helpers;

namespace Infrastructure.AI.Tools;

/// <summary>
/// Decides from a path's text whether the file system may be asked about it, based on the places an
/// operator named. This is not the sandbox decision, which is made on the resolved path.
/// </summary>
/// <remarks>
/// This covers Windows, where asking about a network path, or a drive letter mapped to one, contacts
/// another machine. A network path must be inside a named place. A drive must hold a named place, or
/// be listed by Windows as a local disk. Automatic network mounts on other platforms are not covered.
/// </remarks>
internal sealed class SandboxTouchPolicy
{
    // Windows gives every local disk volume this device name, followed by a number and nothing else.
    // Anything else, such as a network redirector, a SUBST alias or a shadow copy, is refused unless
    // an operator named a place on it.
    private const string LocalDiskDevice = @"\Device\HarddiskVolume";

    private readonly SandboxFileProbe _probe;
    private readonly string[] _places;
    private readonly string[] _locations;

    /// <summary>Initializes a new instance of the <see cref="SandboxTouchPolicy"/> class.</summary>
    /// <param name="probe">Reports which device each drive letter stands for.</param>
    /// <param name="places">
    /// The places an operator named, as returned by <see cref="ConfiguredPath.TryNormalize"/>.
    /// </param>
    /// <param name="locations">
    /// Where those places really are, for any that have been resolved. Needed for a network place
    /// named by a short name, because its resolved paths use the long one. They never make a drive
    /// trusted: its letter is the same either way, and can later stand for another machine.
    /// </param>
    public SandboxTouchPolicy(
        SandboxFileProbe probe, IEnumerable<string> places, IEnumerable<string>? locations = null)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(places);

        _probe = probe;
        _places = [.. places];
        _locations = [.. locations ?? []];
    }

    /// <summary>Returns this policy with more named places and locations.</summary>
    /// <param name="places">More places, in the same form the constructor takes.</param>
    /// <param name="locations">More locations, in the same form the constructor takes. Optional.</param>
    public SandboxTouchPolicy With(IEnumerable<string> places, IEnumerable<string>? locations = null) =>
        new(_probe, [.. _places, .. places], [.. _locations, .. locations ?? []]);

    /// <summary>True when the file system may be asked about <paramref name="trimmedPath"/>.</summary>
    /// <param name="trimmedPath">An absolute path without trailing separators.</param>
    public bool MayTouch(string trimmedPath)
    {
        if (!OperatingSystem.IsWindows())
            return true;

        if (PathSyntax.IsNetwork(trimmedPath))
            return _places.Concat(_locations).Any(place => PathScope.IsSameOrUnderNormalized(trimmedPath, place));

        return IsOnLocalDisk(trimmedPath)
            || _places.Any(place => !PathSyntax.IsNetwork(place) && IsSameDrive(place, trimmedPath));
    }

    // Asks nothing of the drive, only which device Windows lists for its letter.
    private bool IsOnLocalDisk(string trimmedPath) =>
        trimmedPath.Length > 0
        && _probe.GetDriveDevice(char.ToUpperInvariant(trimmedPath[0])) is { } device
        && device.StartsWith(LocalDiskDevice, StringComparison.OrdinalIgnoreCase)
        && device.Length > LocalDiskDevice.Length
        && device[LocalDiskDevice.Length..].All(char.IsAsciiDigit);

    private static bool IsSameDrive(string place, string path) =>
        place.Length > 0
        && path.Length > 0
        && char.ToUpperInvariant(place[0]) == char.ToUpperInvariant(path[0]);
}
