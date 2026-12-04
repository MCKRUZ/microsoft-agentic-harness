using FluentAssertions;
using Infrastructure.AI.Skills;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Infrastructure.AI.Tests.Skills;

/// <summary>
/// Pins what skills and agents both do when more than one thing has changed: a drive or share is
/// missing, an item can be reached in two ways, or two items have one id.
/// </summary>
public sealed class ContentDiscoveryRuleTests : ContentDiscoveryTestBase
{
    private const string Share = @"\\trusted\share";
    private const string NoShareOrDrive = "Only Windows has drive letters and share paths.";

    /// <summary>Which part of a linked root is on the drive that goes missing.</summary>
    public enum OnTheDrive
    {
        Link,
        Target,
        Both,
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Refresh_WholeShareIsOffline_KeepsOnlyItsContentUntilItIsBack(bool isAgents)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), NoShareOrDrive);
        IsAgents = isAgents;
        Probe.Volumes[Share] = InTestFolder("share");
        var shared = WriteItem(InTestFolder("share"), "shared");
        var deleted = WriteItem(Second, "deleted");
        WriteItem(Second, "other");
        Start(Share, Second);
        Load().Should().Be("deleted other shared", "control: everything loads before the share is offline");

        Probe.MissingVolumes.Add(Share);
        Directory.Delete(deleted, recursive: true);
        (Refresh(), Refresh(), Refresh()).Should().Be(("other shared", "other shared", "other shared"));

        Probe.MissingVolumes.Clear();
        Directory.Delete(shared, recursive: true);
        Refresh().Should().Be("other", "the share is back, so its item really was deleted");
    }

    [SkippableTheory]
    [InlineData(false, OnTheDrive.Link)]
    [InlineData(false, OnTheDrive.Target)]
    [InlineData(false, OnTheDrive.Both)]
    [InlineData(true, OnTheDrive.Link)]
    [InlineData(true, OnTheDrive.Target)]
    [InlineData(true, OnTheDrive.Both)]
    public void Refresh_DriveOfALinkedRootIsMissing_KeepsOnlyItsContent(bool isAgents, OnTheDrive part)
    {
        IsAgents = isAgents;
        var link = WriteLinkedRoot(part);
        var deleted = WriteItem(Second, "deleted");
        Start(link, Second);
        Load().Should().Be("deleted linked other", "control: everything loads before the drive is missing");

        Probe.MissingVolumes.Add("Q:");
        Directory.Delete(deleted, recursive: true);

        (Refresh(), Refresh()).Should().Be(("linked other", "linked other"));
    }

    [SkippableTheory]
    [InlineData(false, OnTheDrive.Link, "other")]
    [InlineData(false, OnTheDrive.Target, "linked other")]
    [InlineData(false, OnTheDrive.Both, "other")]
    [InlineData(true, OnTheDrive.Link, "other")]
    [InlineData(true, OnTheDrive.Target, "linked other")]
    [InlineData(true, OnTheDrive.Both, "other")]
    public void Refresh_DriveWasMissingAtStart_LoadsTheRestAndThenWhatMayBeOpened(
        bool isAgents, OnTheDrive part, string onceBack)
    {
        IsAgents = isAgents;
        var link = WriteLinkedRoot(part);
        Probe.MissingVolumes.Add("Q:");
        var reader = Start(link, Second);
        Load().Should().Be("other");

        Probe.MissingVolumes.Clear();
        (Refresh(), Refresh()).Should().Be((onceBack, onceBack));

        reader.Guard = Reader(link, Second).Guard;
        Refresh().Should().Be("linked other", "a new guard knows where the link leads");
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Refresh_ChildLeadsToAnotherReadersRootOnAMissingDrive_IsKept(bool isAgents)
    {
        IsAgents = isAgents;
        var link = WriteLinkedRoot(OnTheDrive.Both);
        Directory.CreateDirectory(Path.Combine(Second, "into"));
        Probe.Links[Path.Combine(Second, "into")] = Path.Combine(link, "linked");
        Start(link, Second);
        ChangeSettings(Second);
        Load().Should().Be("linked other", "control: the link is followed while the drive is there");

        Probe.MissingVolumes.Add("Q:");

        (Refresh(), Refresh()).Should().Be(("linked other", "linked other"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Refresh_EitherPathToAKeptItemNowLeadsOut_RemovesIt(bool isAgents, bool isRealPath)
    {
        IsAgents = isAgents;
        var link = Directory.CreateDirectory(Path.Combine(Second, "into")).FullName;
        var group = InTestFolder("target/group");
        var item = WriteItem(group, "item");
        WriteItem(Second, "other");
        Probe.Links[link] = group;
        Start(Second, InTestFolder("target"));
        ChangeSettings(Second);
        (Load(), FolderOf("item")).Should().Be(("item other", item), "control: it is loaded by its real path");

        if (isRealPath)
            Probe.Blocked.Add(link);
        else
            Probe.Unlistable.Add(Second);
        Refresh().Should().Be("item other", "control: both are kept while nothing is refused");

        Probe.Links[isRealPath ? item : link] = InTestFolder("outside");
        (Refresh(), Refresh()).Should().Be(("other", "other"));
    }

    [Theory]
    [InlineData(false, "before")]
    [InlineData(false, "zlast")]
    [InlineData(true, "before")]
    [InlineData(true, "zlast")]
    public void Refresh_OneFolderCannotBeListed_StillRemovesADeletedSibling(bool isAgents, string deleted)
    {
        IsAgents = isAgents;
        WriteItem(Second, "before");
        WriteItem(Path.Combine(Second, "folder"), "kept");
        WriteItem(Second, "other");
        WriteItem(Second, "zlast");
        Start(Second);
        Load().Should().Be("before kept other zlast", "control: everything loads before anything changes");

        Probe.Unlistable.Add(Path.Combine(Second, "folder"));
        Directory.Delete(Path.Combine(Second, deleted), recursive: true);

        var expected = "before kept other zlast".Replace(deleted, "").Trim();
        (Refresh(), Refresh()).Should().Be((expected, expected));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Refresh_MissingRootThenCannotBeChecked_KeepsItsContent(bool isAgents)
    {
        IsAgents = isAgents;
        WriteItem(InTestFolder("target"), "item");
        WriteItem(Second, "other");
        Start(InTestFolder("target"), Second);
        Load().Should().Be("item other");

        Directory.Delete(InTestFolder("target"), recursive: true);
        Refresh().Should().Be("item other", "a missing root is kept once");

        Probe.Blocked.Add(InTestFolder("target"));
        (Refresh(), Refresh()).Should().Be(("item other", "item other"));
    }

    [Fact]
    public void Scan_SameRootTwiceAndCannotBeChecked_NeverAddsItsContentAgain()
    {
        WriteItem(Second, "other");
        var reader = Reader(Second);
        var discovery = new SkillDiscovery(reader, SkillParser(reader), [], NullLogger.Instance);
        var scan = discovery.Scan(Twice(ContentRootState.Available), ContentScan<DiscoveredSkill>.Empty);
        scan.Entries.Should().ContainSingle("control: the repeated root is scanned once");

        for (var refresh = 0; refresh < 5; refresh++)
            scan = discovery.Scan(Twice(ContentRootState.Unavailable), scan);

        scan.Entries.Should().ContainSingle();

        ContentRoot[] Twice(ContentRootState state) => [new(Second, state), new(Second, state)];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Refresh_ItemCannotBeChecked_IsNotReplacedByAnotherWithItsId(bool isAgents)
    {
        IsAgents = isAgents;
        var first = WriteItem(InTestFolder("one"), "same", folder: "a");
        var second = WriteItem(InTestFolder("two"), "same", folder: "b");
        Start(InTestFolder("one"), InTestFolder("two"));
        Load();
        FolderOf("same").Should().Be(first, "control: the first one wins");

        Probe.Blocked.Add(first);
        Refresh();
        Refresh();
        FolderOf("same").Should().Be(first);

        Probe.Blocked.Clear();
        Directory.Delete(first, recursive: true);
        Refresh();
        FolderOf("same").Should().Be(second, "the first one is gone, so the next one takes over");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Refresh_UnexpectedError_ServesTheLastListUntilAReadCanScanAgain(bool isAgents)
    {
        IsAgents = isAgents;
        WriteItem(Second, "other");
        var reader = Start(Second);
        var guard = reader.Guard;
        Load().Should().Be("other");
        WriteItem(Second, "new");

        // Without a guard, every question to the reader fails.
        reader.Guard = null!;
        FluentActions.Invoking(Refresh).Should().Throw<NullReferenceException>();
        Load().Should().Be("other", "this is not a refusal, so the last good list is still served");

        reader.Guard = guard;
        Load().Should().Be("new other");
    }

    // Without its link, the root's text no longer leads anywhere the sandbox knows.
    [Theory]
    [InlineData(false, Stopped)]
    [InlineData(true, "other")]
    public void Refresh_LinkOfARootIsDeleted_RefusesTheRoot(bool isAgents, string expected)
    {
        IsAgents = isAgents;
        Probe.Links[InTestFolder("link")] = InTestFolder("real");
        WriteItem(InTestFolder("real"), "linked");
        WriteItem(Second, "other");
        Start(InTestFolder("link"), Second);
        Load().Should().Be("linked other", "control: both load before anything changes");

        Probe.Links.Clear();

        (Refresh(), Refresh()).Should().Be((expected, expected));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Load_BlankSetting_IsSkipped(bool isAgents)
    {
        IsAgents = isAgents;
        WriteItem(Second, "other");
        Start(Second);
        ChangeSettings("", " ", Second);

        Load().Should().Be("other");
    }

    /// <summary>
    /// Writes one item under a linked root with the given part on the made-up drive Q:, which Windows
    /// lists as a local disk, and one under the second root. Returns the linked root.
    /// </summary>
    private string WriteLinkedRoot(OnTheDrive part)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), NoShareOrDrive);
        Probe.Volumes["Q:"] = InTestFolder("drive");
        Probe.LocalDisks.Add('Q');
        Directory.CreateDirectory(InTestFolder("drive/link"));
        var link = part is OnTheDrive.Target ? InTestFolder("link") : @"Q:\link";
        var target = part is OnTheDrive.Link ? InTestFolder("target") : @"Q:\target";
        Probe.Links[link] = target;
        WriteItem(Probe.ToDiskPath(target), "linked");
        WriteItem(Second, "other");
        return link;
    }
}
