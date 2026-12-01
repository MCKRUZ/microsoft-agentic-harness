using Application.AI.Common.Exceptions;
using Domain.Common.Config.AI;
using FluentAssertions;
using Infrastructure.AI.Skills;
using Infrastructure.AI.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Infrastructure.AI.Tests.Skills;

/// <summary>
/// Pins why blocked content is blocked: because it cannot be reached right now, or because it is
/// outside the sandbox. The first must never look like the second, or one missing drive stops every
/// skill. The second must never look like the first, or an outside link can go unnoticed.
/// </summary>
/// <remarks>
/// Each test asks every question a reader can, and checks whether a listing would drop the item. The
/// drives are made up, and their files are kept in the test's own folder.
/// </remarks>
public sealed class RefusalReasonTests : SandboxedContentTestBase
{
    private const string Found = "found, listed";
    private const string Unavailable = "unavailable, listed";
    private const string Refused = "refused, dropped";

    /// <summary>How a request reaches an item through drive Q:.</summary>
    public enum Way
    {
        /// <summary>The root is an ordinary folder on Q:.</summary>
        PlainRoot,

        /// <summary>The root is a link on Q: that leads to another drive.</summary>
        LinkedRoot,

        /// <summary>The root is a link on another drive that leads to Q:.</summary>
        RootLinkedToTheDrive,

        /// <summary>The root is in a folder on Q: that is a link.</summary>
        LinkedFolderAboveTheRoot,

        /// <summary>The root is a link on Q: that leads to another one.</summary>
        SeveralLinks,

        /// <summary>The root is named by a short name on Q:.</summary>
        ShortName,

        /// <summary>The item is a link, in a root on another drive, that leads into a linked root on Q:.</summary>
        LinkIntoAnotherRoot,
    }

    /// <summary>Why the sandbox may ask about drive Q:.</summary>
    public enum Permission
    {
        /// <summary>Windows lists it as a local disk, even while it is missing.</summary>
        AlwaysListed,

        /// <summary>Windows lists it as a local disk, but not while it is missing.</summary>
        ListedWhileThere,

        /// <summary>Windows never lists it, but an operator named a place on it.</summary>
        Named,
    }

    public static TheoryData<Way, Permission> AllWays
    {
        get
        {
            var data = new TheoryData<Way, Permission>();
            foreach (var way in Enum.GetValues<Way>())
            {
                foreach (var permission in Enum.GetValues<Permission>())
                    data.Add(way, permission);
            }

            return data;
        }
    }

    [SkippableTheory]
    [MemberData(nameof(AllWays))]
    public void Reader_DriveGoesMissing_IsUnavailable(Way way, Permission permission)
    {
        var (roots, item, _) = Arrange(way, permission);
        var reader = Reader(roots);
        Answer(reader, item).Should().Be(Found, "control: it can be read while the drive is there");

        RemoveDrive(permission);

        Answer(reader, item).Should().Be(Unavailable);
    }

    [SkippableTheory]
    [MemberData(nameof(AllWays))]
    public void Reader_DriveIsMissingAtStartAndComesBack_IsOpenedOnlyWhereItWasKnownToLead(Way way, Permission permission)
    {
        var (roots, item, _) = Arrange(way, permission);
        RemoveDrive(permission);
        var reader = Reader(roots);
        var whileMissing = Answer(reader, item);

        RestoreDrive(permission);

        var onceBack = IsReadableOnceBack(way, permission) ? Found : Unavailable;
        (whileMissing, Answer(reader, item), Answer(Reader(roots), item)).Should().Be(
            (Unavailable, onceBack, Found), "only a new guard may learn where a root leads");
    }

    [SkippableTheory]
    [MemberData(nameof(AllWays))]
    public void Reader_SettingsChangeWhileTheDriveIsMissing_KeepsOldItemsUnavailable(Way way, Permission permission)
    {
        var (roots, item, realItem) = Arrange(way, permission);
        var reader = Reader(roots);
        RemoveDrive(permission);

        // Twice, because the second guard learns where the root led only from the first.
        ReplaceGuard(reader, roots);
        ReplaceGuard(reader, roots);
        var whileMissing = (Answer(reader, item), Answer(reader, realItem));
        RestoreDrive(permission);

        var onceBack = IsReadableOnceBack(way, permission) ? Found : Unavailable;
        (whileMissing, (Answer(reader, item), Answer(reader, realItem))).Should().Be(
            ((Unavailable, Unavailable), (onceBack, onceBack)));
    }

    [SkippableFact]
    public void Reader_SettingsChangeWhileTheDriveIsMissingAndTheRootThenLeadsElsewhere_RefusesTheOldPlace()
    {
        var (roots, _, realItem) = Arrange(Way.LinkedRoot, Permission.AlwaysListed);
        var reader = Reader(roots);
        RemoveDrive(Permission.AlwaysListed);
        ReplaceGuard(reader, roots);
        RestoreDrive(Permission.AlwaysListed);
        Probe.Links[@"Q:\link"] = First;

        Answer(reader, realItem).Should().Be(Refused, "the root can be found again, and it leads somewhere else");
    }

    [SkippableFact]
    public void Reader_RootIsDroppedFromTheSettingsWhileTheDriveIsMissing_RefusesItsOldPlace()
    {
        var (roots, _, realItem) = Arrange(Way.LinkedRoot, Permission.AlwaysListed);
        var reader = Reader(roots);
        RemoveDrive(Permission.AlwaysListed);

        ReplaceGuard(reader, [First]);

        Answer(reader, realItem).Should().Be(Refused, "nothing in the settings leads there any more");
    }

    [SkippableTheory]
    [InlineData(false, Refused)]
    [InlineData(true, Unavailable)]
    public void Reader_MissingRootBecomesALinkOutOfTheRoots_IsRefusedIfItsDriveWasThere(
        bool driveWasMissing, string expected)
    {
        AddDrive(Permission.AlwaysListed);
        if (driveWasMissing)
            RemoveDrive(Permission.AlwaysListed);
        var reader = Reader(First, @"Q:\none");
        RestoreDrive(Permission.AlwaysListed);

        Probe.Links[@"Q:\none"] = Second;

        Answer(reader, @"Q:\none\other").Should().Be(expected, "a folder that was not there could not be a link");
    }

    [SkippableTheory]
    [InlineData(Permission.AlwaysListed)]
    [InlineData(Permission.ListedWhileThere)]
    public void Reader_LinkInARootLeadsOutOfTheRoots_IsRefusedWithOrWithoutItsDrive(Permission permission)
    {
        AddDrive(permission);
        Write(OnDisk(@"Q:\outside"), "other", "SKILL.md");
        Probe.Links[Path.Combine(First, "link")] = @"Q:\outside";
        var reader = Reader(First);
        var item = Path.Combine(First, "link", "other");
        var whileThere = Answer(reader, item);

        RemoveDrive(permission);

        (whileThere, Answer(reader, item)).Should().Be((Refused, Refused));
    }

    [SkippableTheory]
    [InlineData(Permission.AlwaysListed, Refused)]
    [InlineData(Permission.ListedWhileThere, Unavailable)]
    public void Reader_RootNowLeadsToANewPlaceOnAMissingDrive_IsUnavailableOnlyIfNobodyMayAskAboutIt(
        Permission permission, string expected)
    {
        AddDrive(permission);
        var root = InTestFolder("link");
        Probe.Links[root] = Second;
        var reader = Reader(First, root);
        RemoveDrive(permission);

        Probe.Links[root] = @"Q:\new";

        Answer(reader, Path.Combine(root, "other")).Should().Be(expected);
    }

    [SkippableFact]
    public void Reader_ItemBecomesAnUnsupportedLinkWhileAnotherRootToItIsUnavailable_IsRefused()
    {
        SkipUnlessWindows();
        var (one, two) = (InTestFolder("one"), InTestFolder("two"));
        Probe.Links[one] = Second;
        Probe.Links[two] = Second;
        var reader = Reader(one, two);
        Probe.Blocked.Add(one);
        Probe.UnsupportedLinks.Add(Path.Combine(Second, "other"));

        (Answer(reader, Path.Combine(two, "other")), Answer(reader, Path.Combine(Second, "other"))).Should().Be(
            (Refused, Refused), "the root it was found through can be checked");
    }

    [SkippableFact]
    public void Reader_RootIsBackAndALinkInItLeadsOutOfIt_IsRefused()
    {
        var (roots, item, _) = Arrange(Way.LinkedRoot, Permission.AlwaysListed);
        RemoveDrive(Permission.AlwaysListed);
        var reader = Reader(roots);
        RestoreDrive(Permission.AlwaysListed);

        Probe.Links[Path.Combine(Second, "other")] = InTestFolder("outside");

        Answer(reader, item).Should().Be(Refused, "it is known to lead out of the place its root leads to now");
    }

    [SkippableFact]
    public void Reader_RootIsBackAndAnItemInItCannotBeInspected_IsUnavailable()
    {
        var (roots, item, _) = Arrange(Way.LinkedRoot, Permission.AlwaysListed);
        RemoveDrive(Permission.AlwaysListed);
        var reader = Reader(roots);
        RestoreDrive(Permission.AlwaysListed);

        Block(Second, "other");

        Answer(reader, item).Should().Be(Unavailable);
    }

    [SkippableFact]
    public void Reader_LinkToAPlaceOnAnotherRootsWayCannotBeInspected_IsUnavailable()
    {
        var (roots, item, _) = Arrange(Way.LinkIntoAnotherRoot, Permission.AlwaysListed);
        var reader = Reader(roots);

        Probe.Blocked.Add(@"Q:\link");

        Answer(reader, item).Should().Be(Unavailable);
    }

    [SkippableFact]
    public void Reader_ProtectedPlaceIsOnAMissingDrive_IsRefused()
    {
        var (roots, item, _) = Arrange(Way.PlainRoot, Permission.AlwaysListed);
        var reader = new GuardedReader(
            new SandboxedPathGuard(NullLogger.Instance, roots, [item], Probe), Probe);

        RemoveDrive(Permission.AlwaysListed);

        Answer(reader, item).Should().Be(Refused);
    }

    [SkippableFact]
    public void SkillFileReader_SettingsChangeWhileTheDriveIsMissing_KeepsOldItemsUnavailable()
    {
        SkipUnlessWindows();
        Probe.Volumes["Q:"] = InTestFolder("q");
        Probe.LocalDisks.Add('Q');
        Probe.Links[@"Q:\link"] = First;
        Directory.CreateDirectory(InTestFolder(@"q\link"));
        var manifest = Path.Combine(First, "healthy", "SKILL.md");
        var config = new AIConfig { Skills = new SkillsConfig { AdditionalPaths = [@"Q:\link"] } };
        var reader = new SkillFileReader(Monitor(config), NullLogger<SkillFileReader>.Instance, Probe);
        reader.FileExists(manifest).Should().BeTrue("control: the link leads to this file's folder");

        Probe.MissingVolumes.Add("Q:");
        config.Skills = new SkillsConfig { AdditionalPaths = [@"Q:\link", Second] };

        reader.Invoking(r => r.FileExists(manifest)).Should().Throw<SkillPathUnavailableException>();
    }

    /// <summary>
    /// Sets up one way to reach an item. Returns the roots, the item's folder as it is reached that
    /// way, and where that folder really is.
    /// </summary>
    private (string[] Roots, string Item, string RealItem) Arrange(Way way, Permission permission)
    {
        AddDrive(permission);
        var (root, item, realItem) = ArrangeRoot(way);
        string[] named = permission is Permission.Named ? [@"Q:\named"] : [];
        return ([First, root, .. named], item, realItem);
    }

    private (string Root, string Item, string RealItem) ArrangeRoot(Way way)
    {
        var onSecond = Path.Combine(Second, "other");
        switch (way)
        {
            case Way.PlainRoot:
                return (@"Q:\skills", @"Q:\skills\other", @"Q:\skills\other");

            case Way.LinkedRoot:
                Probe.Links[@"Q:\link"] = Second;
                return (@"Q:\link", @"Q:\link\other", onSecond);

            case Way.RootLinkedToTheDrive:
                Probe.Links[InTestFolder("link")] = @"Q:\skills";
                return (InTestFolder("link"), InTestFolder(@"link\other"), @"Q:\skills\other");

            case Way.LinkedFolderAboveTheRoot:
                Probe.Links[@"Q:\above"] = InTestFolder("");
                return (@"Q:\above\second", @"Q:\above\second\other", onSecond);

            case Way.SeveralLinks:
                Probe.Links[@"Q:\one"] = @"Q:\two";
                Probe.Links[@"Q:\two"] = Second;
                return (@"Q:\one", @"Q:\one\other", onSecond);

            case Way.ShortName:
                Probe.LongNames[@"Q:\SKILLS~1"] = "skills";
                return (@"Q:\SKILLS~1", @"Q:\SKILLS~1\other", @"Q:\skills\other");

            case Way.LinkIntoAnotherRoot:
                Probe.Links[@"Q:\link"] = Second;
                Probe.Links[Path.Combine(First, "into")] = @"Q:\link\other";
                return (@"Q:\link", Path.Combine(First, "into"), onSecond);

            default:
                throw new ArgumentOutOfRangeException(nameof(way), way, null);
        }
    }

    /// <summary>
    /// Whether a guard built without the drive already knows where the item is. It does only if no link
    /// or short name on the drive had to be read, and if it may ask about the drive at all.
    /// </summary>
    private static bool IsReadableOnceBack(Way way, Permission permission) =>
        way is Way.PlainRoot || (way is Way.RootLinkedToTheDrive && permission is not Permission.ListedWhileThere);

    private void AddDrive(Permission permission)
    {
        SkipUnlessWindows();
        Probe.Volumes["Q:"] = InTestFolder("q");
        Write(InTestFolder(@"q\skills"), "other", "SKILL.md");
        RestoreDrive(permission);
    }

    private void RemoveDrive(Permission permission)
    {
        Probe.MissingVolumes.Add("Q:");
        if (permission is Permission.ListedWhileThere)
            Probe.LocalDisks.Remove('Q');
    }

    private void RestoreDrive(Permission permission)
    {
        Probe.MissingVolumes.Remove("Q:");
        if (permission is not Permission.Named)
            Probe.LocalDisks.Add('Q');
    }

    private void ReplaceGuard(GuardedReader reader, string[] roots) =>
        reader.Guard = new SandboxedPathGuard(NullLogger.Instance, roots, probe: Probe, previous: reader.Guard);

    private string InTestFolder(string relativePath) =>
        Path.TrimEndingDirectorySeparator(Path.Combine(Path.GetDirectoryName(First)!, relativePath));

    private string OnDisk(string path) => Probe.ToDiskPath(path);

    private static void SkipUnlessWindows() =>
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has drives.");

    /// <summary>Returns what every question about an item says, and whether a listing keeps it.</summary>
    private static string Answer(GuardedReader reader, string item)
    {
        var manifest = Path.Combine(item, "SKILL.md");
        var answers = new[]
        {
            Ask(() => reader.FileExists(manifest)),
            Ask(() => reader.DirectoryExists(item)),
            Ask(() => reader.EnumerateDirectories(item).Count == 0),
            Ask(() => reader.ReadText(manifest).Length > 0),
            Ask(() => reader.ReadTextAsync(manifest).GetAwaiter().GetResult().Length > 0),
        };

        var isDropped = reader.Guard.CheckEntry(item) is SandboxAccess.Refused;
        return string.Join('/', answers.Distinct()) + (isDropped ? ", dropped" : ", listed");
    }

    private static string Ask(Func<bool> question)
    {
        try
        {
            return question() ? "found" : "missing";
        }
        catch (SkillPathUnavailableException)
        {
            return "unavailable";
        }
        catch (SkillPathRefusedException)
        {
            return "refused";
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return "missing";
        }
    }
}
