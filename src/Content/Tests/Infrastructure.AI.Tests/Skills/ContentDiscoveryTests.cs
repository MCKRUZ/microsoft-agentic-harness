using FluentAssertions;
using Xunit;

namespace Infrastructure.AI.Tests.Skills;

/// <summary>
/// Pins what one change does to the skills or agents a registry holds: it decides only about the
/// content at the place that changed.
/// </summary>
/// <remarks>
/// Every refresh also has an unrelated folder that cannot be checked. Its item must be kept, and must
/// not cause anything else to be kept.
/// </remarks>
public sealed class ContentDiscoveryTests : ContentDiscoveryTestBase
{
    private const string Everything = "alone noise one other two";
    private const string OtherRootOnly = "noise other";

    /// <summary>How the changed root is configured.</summary>
    public enum RootKind
    {
        /// <summary>An ordinary folder.</summary>
        Plain,

        /// <summary>A link to the folder.</summary>
        Link,

        /// <summary>A folder inside a link.</summary>
        InsideALink,

        /// <summary>The folder's short name.</summary>
        ShortName,

        /// <summary>The folder, with other separators and an extra one at the end.</summary>
        OddSpelling,

        /// <summary>The folder, configured twice.</summary>
        Identical,

        /// <summary>The folder, and a link to it.</summary>
        AlsoThroughALink,

        /// <summary>The folder, and the folder it is in.</summary>
        InsideAnotherRoot,

        /// <summary>The folder, after a blank setting.</summary>
        AfterABlank,
    }

    /// <summary>What happens, and to which place.</summary>
    public enum Change
    {
        RootDeleted,
        RootUnavailable,
        RootUnlistable,
        RootLeadsOut,
        RootRemovedFromSettings,
        FolderDeleted,
        FolderUnavailable,
        FolderUnlistable,
        FolderLeadsOut,
        FolderIsAnUnsupportedLink,
        ItemDeleted,
        ItemUnavailable,
        ItemLeadsOut,
        ItemIsAnUnsupportedLink,
        ManifestDeleted,
        ManifestUnavailable,
        ManifestLeadsOut,
        ManifestIsAnUnsupportedLink,
        ManifestTooLarge,
        ManifestRejectedByTheScan,
    }

    public static TheoryData<bool, RootKind, Change> Refreshes => Cases(Enum.GetValues<RootKind>());

    public static TheoryData<bool, RootKind, Change> FirstLoads => Cases([RootKind.Plain, RootKind.Link]);

    private string Target => InTestFolder("outer/target");

    [SkippableTheory]
    [MemberData(nameof(Refreshes))]
    public void Refresh_OnePlaceChanges_DecidesOnlyAboutTheContentThere(bool isAgents, RootKind kind, Change change)
    {
        IsAgents = isAgents;
        Arrange(kind);
        Load().Should().Be(Everything, "control: everything loads before the change");

        Make(change);
        Block(Second, "noise");

        (Refresh(), Refresh()).Should().Be(ExpectedAfterRefresh(kind, change));
    }

    [SkippableTheory]
    [MemberData(nameof(FirstLoads))]
    public void FirstLoad_OnePlaceIsNotReadable_LoadsEverythingElse(bool isAgents, RootKind kind, Change change)
    {
        IsAgents = isAgents;
        Arrange(kind);

        Make(change);
        Block(Second, "noise");

        Load().Should().Be(ExpectedOnFirstLoad(change), "there is nothing earlier to keep");
    }

    private static TheoryData<bool, RootKind, Change> Cases(RootKind[] kinds)
    {
        var data = new TheoryData<bool, RootKind, Change>();
        foreach (var kind in kinds)
        {
            foreach (var change in Enum.GetValues<Change>())
            {
                data.Add(false, kind, change);
                data.Add(true, kind, change);
            }
        }

        return data;
    }

    private (string First, string Second) ExpectedAfterRefresh(RootKind kind, Change change) => change switch
    {
        // The short name of a folder that is gone leads nowhere, like a root whose own link is gone.
        Change.RootDeleted when kind is RootKind.ShortName =>
            (WithoutTheChangedPlace(Change.RootLeadsOut), WithoutTheChangedPlace(Change.RootLeadsOut)),
        Change.RootDeleted => (Everything, OtherRootOnly),
        _ when IsUnavailable(change) => (Everything, Everything),
        _ => (WithoutTheChangedPlace(change), WithoutTheChangedPlace(change)),
    };

    private string ExpectedOnFirstLoad(Change change)
    {
        var expected = WithoutTheChangedPlace(change);
        return expected == Stopped ? Stopped : expected.Replace("noise ", "");
    }

    private static bool IsUnavailable(Change change) =>
        change is Change.RootUnavailable or Change.RootUnlistable
            or Change.FolderUnavailable or Change.FolderUnlistable
            or Change.ItemUnavailable or Change.ManifestUnavailable;

    private string WithoutTheChangedPlace(Change change)
    {
        // These are the places a refusal is found by asking for them, not by listing their parent.
        if (!IsAgents
            && change is Change.RootLeadsOut or Change.ManifestLeadsOut or Change.ManifestIsAnUnsupportedLink)
            return Stopped;

        var name = change.ToString();
        return name.StartsWith("Root") ? OtherRootOnly
            : name.StartsWith("Folder") ? "alone noise other"
            : "alone noise other two";
    }

    /// <summary>Puts three items under the target, two of them in one folder, and two under the second root.</summary>
    private void Arrange(RootKind kind)
    {
        WriteItem(Path.Combine(Target, "folder"), "one");
        WriteItem(Path.Combine(Target, "folder"), "two");
        WriteItem(Target, "alone");
        WriteItem(Second, "noise");
        WriteItem(Second, "other");
        Start([.. Configure(kind), Second]);
    }

    private string[] Configure(RootKind kind)
    {
        switch (kind)
        {
            case RootKind.Plain:
                return [Target];

            case RootKind.Link:
                Probe.Links[InTestFolder("link")] = Target;
                return [InTestFolder("link")];

            case RootKind.InsideALink:
                Probe.Links[InTestFolder("link")] = InTestFolder("outer");
                return [InTestFolder("link/target")];

            case RootKind.ShortName:
                Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has short names.");
                Probe.LongNames[InTestFolder("outer/TARGET~1")] = "target";
                return [InTestFolder("outer/TARGET~1")];

            case RootKind.OddSpelling:
                return [Target.Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + "/"];

            case RootKind.Identical:
                return [Target, Target];

            case RootKind.AlsoThroughALink:
                Probe.Links[InTestFolder("link")] = Target;
                return [Target, InTestFolder("link")];

            case RootKind.InsideAnotherRoot:
                return [InTestFolder("outer"), Target];

            case RootKind.AfterABlank:
                return [" ", Target];

            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    private void Make(Change change)
    {
        var name = change.ToString();
        var place = name.StartsWith("Root") ? Target
            : name.StartsWith("Folder") ? Path.Combine(Target, "folder")
            : name.StartsWith("Item") ? Path.Combine(Target, "folder", "one")
            : Path.Combine(Target, "folder", "one", Manifest);

        if (change is Change.RootRemovedFromSettings)
            ChangeSettings(Second);
        else if (change is Change.ManifestRejectedByTheScan)
            File.AppendAllText(place, RejectedText);
        else if (change is Change.ManifestTooLarge)
            File.WriteAllBytes(place, new byte[(10 * 1024 * 1024) + 1]);
        else if (name.EndsWith("Unavailable"))
            Probe.Blocked.Add(place);
        else if (name.EndsWith("Unlistable"))
            Probe.Unlistable.Add(place);
        else if (name.EndsWith("LeadsOut"))
            Probe.Links[place] = InTestFolder("outside");
        else if (name.EndsWith("IsAnUnsupportedLink"))
            Probe.UnsupportedLinks.Add(place);
        else if (!name.EndsWith("Deleted"))
            throw new ArgumentOutOfRangeException(nameof(change), change, null);
        else if (File.Exists(place))
            File.Delete(place);
        else
            Directory.Delete(place, recursive: true);
    }
}
