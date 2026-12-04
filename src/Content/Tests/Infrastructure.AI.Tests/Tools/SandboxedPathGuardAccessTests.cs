using System.Text;
using FluentAssertions;
using Infrastructure.AI.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace Infrastructure.AI.Tests.Tools;

/// <summary>
/// Records which paths may be opened, and where each one leads, when drives, shares and links are there,
/// missing, or changed. Explaining a refusal differently must never change this. The disk is fake, so no
/// test looks for a real drive or contacts a host.
/// </summary>
public sealed class SandboxedPathGuardAccessTests(ITestOutputHelper output)
{
    private static readonly string[] Roots =
    [
        @"C:\plain",
        @"Q:\link",
        @"C:\above\set",
        @"C:\SHORTN~1",
        @"C:\hop1",
        @"C:\unsupported",
        @"C:\unnamed",
        @"S:\none",
        @"\\trusted\share",
        @"\\server\share\team",
    ];

    private static readonly string[] Requests =
    [
        .. Roots.Select(root => root + @"\x"),
        @"C:\plain\protected\x",
        @"C:\plain\out\x",
        @"C:\plain\into\x",
        @"C:\plain\other-drive\x",
        @"C:\plain\network\x",
        @"C:\hop2\x",
        @"C:\short name\x",
        @"D:\real\x",
        @"D:\real\protected\x",
        @"D:\real\out\x",
        @"D:\elsewhere\x",
        @"D:\outside\x",
        @"Q:\x",
        @"R:\end\x",
        @"R:\moved\set\x",
        @"R:\other\x",
        @"\\server\share\x",
        @"\\blocked\share\x",
    ];

    private const string Everything = """
        everything is there
          C:\plain\x -> C:\plain\x
          Q:\link\x -> D:\real\x
          C:\above\set\x -> R:\moved\set\x
          C:\SHORTN~1\x -> C:\short name\x
          C:\hop1\x -> R:\end\x
          S:\none\x -> S:\none\x
          \\trusted\share\x -> \\trusted\share\x
          \\server\share\team\x -> \\server\share\team\x
          C:\plain\into\x -> D:\real\item\x
          C:\hop2\x -> R:\end\x
          C:\short name\x -> C:\short name\x
          D:\real\x -> D:\real\x
          R:\end\x -> R:\end\x
          R:\moved\set\x -> R:\moved\set\x
        Q: goes missing
          C:\plain\x -> C:\plain\x
          C:\above\set\x -> R:\moved\set\x
          C:\SHORTN~1\x -> C:\short name\x
          C:\hop1\x -> R:\end\x
          S:\none\x -> S:\none\x
          \\trusted\share\x -> \\trusted\share\x
          \\server\share\team\x -> \\server\share\team\x
          C:\hop2\x -> R:\end\x
          C:\short name\x -> C:\short name\x
          D:\real\x -> D:\real\x
          R:\end\x -> R:\end\x
          R:\moved\set\x -> R:\moved\set\x
        Q: goes missing and is no longer listed
          C:\plain\x -> C:\plain\x
          C:\above\set\x -> R:\moved\set\x
          C:\SHORTN~1\x -> C:\short name\x
          C:\hop1\x -> R:\end\x
          S:\none\x -> S:\none\x
          \\trusted\share\x -> \\trusted\share\x
          \\server\share\team\x -> \\server\share\team\x
          C:\hop2\x -> R:\end\x
          C:\short name\x -> C:\short name\x
          D:\real\x -> D:\real\x
          R:\end\x -> R:\end\x
          R:\moved\set\x -> R:\moved\set\x
        R: goes missing
          C:\plain\x -> C:\plain\x
          Q:\link\x -> D:\real\x
          C:\above\set\x -> R:\moved\set\x
          C:\SHORTN~1\x -> C:\short name\x
          C:\hop1\x -> R:\end\x
          S:\none\x -> S:\none\x
          \\trusted\share\x -> \\trusted\share\x
          \\server\share\team\x -> \\server\share\team\x
          C:\plain\into\x -> D:\real\item\x
          C:\hop2\x -> R:\end\x
          C:\short name\x -> C:\short name\x
          D:\real\x -> D:\real\x
          R:\end\x -> R:\end\x
          R:\moved\set\x -> R:\moved\set\x
        R: goes missing and is no longer listed
          C:\plain\x -> C:\plain\x
          Q:\link\x -> D:\real\x
          C:\SHORTN~1\x -> C:\short name\x
          S:\none\x -> S:\none\x
          \\trusted\share\x -> \\trusted\share\x
          \\server\share\team\x -> \\server\share\team\x
          C:\plain\into\x -> D:\real\item\x
          C:\short name\x -> C:\short name\x
          D:\real\x -> D:\real\x
        built without Q: and R:
          C:\plain\x -> C:\plain\x
          Q:\link\x -> Q:\link\x
          C:\above\set\x -> R:\moved\set\x
          C:\SHORTN~1\x -> C:\short name\x
          C:\hop1\x -> R:\end\x
          S:\none\x -> S:\none\x
          \\trusted\share\x -> \\trusted\share\x
          \\server\share\team\x -> \\server\share\team\x
          C:\plain\into\x -> Q:\link\item\x
          C:\hop2\x -> R:\end\x
          C:\short name\x -> C:\short name\x
          R:\end\x -> R:\end\x
          R:\moved\set\x -> R:\moved\set\x
        built without Q: and R:, which come back
          C:\plain\x -> C:\plain\x
          C:\above\set\x -> R:\moved\set\x
          C:\SHORTN~1\x -> C:\short name\x
          C:\hop1\x -> R:\end\x
          S:\none\x -> S:\none\x
          \\trusted\share\x -> \\trusted\share\x
          \\server\share\team\x -> \\server\share\team\x
          C:\hop2\x -> R:\end\x
          C:\short name\x -> C:\short name\x
          R:\end\x -> R:\end\x
          R:\moved\set\x -> R:\moved\set\x
        built without Q: and R:, neither listed
          C:\plain\x -> C:\plain\x
          Q:\link\x -> Q:\link\x
          C:\SHORTN~1\x -> C:\short name\x
          S:\none\x -> S:\none\x
          \\trusted\share\x -> \\trusted\share\x
          \\server\share\team\x -> \\server\share\team\x
          C:\plain\into\x -> Q:\link\item\x
          C:\short name\x -> C:\short name\x
        the first link of each root leads elsewhere
          C:\plain\x -> C:\plain\x
          C:\SHORTN~1\x -> C:\short name\x
          S:\none\x -> S:\none\x
          \\trusted\share\x -> \\trusted\share\x
          \\server\share\team\x -> \\server\share\team\x
          C:\hop2\x -> R:\end\x
          C:\short name\x -> C:\short name\x
          D:\real\x -> D:\real\x
          R:\end\x -> R:\end\x
          R:\moved\set\x -> R:\moved\set\x
        the first link of each root leads to a place nobody named
          C:\plain\x -> C:\plain\x
          C:\SHORTN~1\x -> C:\short name\x
          S:\none\x -> S:\none\x
          \\trusted\share\x -> \\trusted\share\x
          \\server\share\team\x -> \\server\share\team\x
          C:\hop2\x -> R:\end\x
          C:\short name\x -> C:\short name\x
          D:\real\x -> D:\real\x
          R:\end\x -> R:\end\x
          R:\moved\set\x -> R:\moved\set\x
        the first link of each root cannot be read
          C:\plain\x -> C:\plain\x
          C:\SHORTN~1\x -> C:\short name\x
          S:\none\x -> S:\none\x
          \\trusted\share\x -> \\trusted\share\x
          \\server\share\team\x -> \\server\share\team\x
          C:\hop2\x -> R:\end\x
          C:\short name\x -> C:\short name\x
          D:\real\x -> D:\real\x
          R:\end\x -> R:\end\x
          R:\moved\set\x -> R:\moved\set\x
        built while the first link of each root cannot be read
          C:\plain\x -> C:\plain\x
          C:\SHORTN~1\x -> C:\short name\x
          S:\none\x -> S:\none\x
          \\trusted\share\x -> \\trusted\share\x
          \\server\share\team\x -> \\server\share\team\x
          C:\short name\x -> C:\short name\x
        built while the shares are offline
          C:\plain\x -> C:\plain\x
          Q:\link\x -> D:\real\x
          C:\above\set\x -> R:\moved\set\x
          C:\SHORTN~1\x -> C:\short name\x
          C:\hop1\x -> R:\end\x
          S:\none\x -> S:\none\x
          C:\plain\into\x -> D:\real\item\x
          C:\hop2\x -> R:\end\x
          C:\short name\x -> C:\short name\x
          D:\real\x -> D:\real\x
          R:\end\x -> R:\end\x
          R:\moved\set\x -> R:\moved\set\x
        S:\none becomes a link
          C:\plain\x -> C:\plain\x
          Q:\link\x -> D:\real\x
          C:\above\set\x -> R:\moved\set\x
          C:\SHORTN~1\x -> C:\short name\x
          C:\hop1\x -> R:\end\x
          \\trusted\share\x -> \\trusted\share\x
          \\server\share\team\x -> \\server\share\team\x
          C:\plain\into\x -> D:\real\item\x
          C:\hop2\x -> R:\end\x
          C:\short name\x -> C:\short name\x
          D:\real\x -> D:\real\x
          R:\end\x -> R:\end\x
          R:\moved\set\x -> R:\moved\set\x
        """;

    [SkippableFact]
    public void ResolveVerdict_DrivesSharesAndLinksChange_AllowsExactlyTheRecordedPaths()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The fake disk uses Windows paths.");

        var recorded = string.Join('\n',
            Record("everything is there", NoChange, NoChange),
            Record("Q: goes missing", NoChange, disk => Remove(disk, 'Q')),
            Record("Q: goes missing and is no longer listed", NoChange, disk => Unlist(disk, 'Q')),
            Record("R: goes missing", NoChange, disk => Remove(disk, 'R')),
            Record("R: goes missing and is no longer listed", NoChange, disk => Unlist(disk, 'R')),
            Record("built without Q: and R:", disk => Remove(disk, 'Q', 'R'), NoChange),
            Record("built without Q: and R:, which come back", disk => Remove(disk, 'Q', 'R'), Restore),
            Record("built without Q: and R:, neither listed", disk => Unlist(disk, 'Q', 'R'), NoChange),
            Record("the first link of each root leads elsewhere", NoChange, LeadElsewhere),
            Record("the first link of each root leads to a place nobody named", NoChange, LeadToAnUnnamedPlace),
            Record("the first link of each root cannot be read", NoChange, BlockLinks),
            Record("built while the first link of each root cannot be read", BlockLinks, NoChange),
            Record("built while the shares are offline", TakeSharesOffline, NoChange),
            Record("S:\\none becomes a link", NoChange, MakeTheMissingRootALink));

        output.WriteLine(recorded);
        recorded.Should().Be(Everything.ReplaceLineEndings("\n"));
    }

    private static string Record(string state, Action<RecordingProbe> before, Action<RecordingProbe> after)
    {
        var disk = NewDisk();
        before(disk);
        var guard = new SandboxedPathGuard(
            NullLogger.Instance, Roots, [@"C:\plain\protected", @"D:\real\protected"], disk);
        after(disk);

        var text = new StringBuilder(state);
        foreach (var request in Requests)
        {
            if (guard.ResolveVerdict(request) is { IsAllowed: true } verdict)
                text.Append('\n').Append("  ").Append(request).Append(" -> ").Append(verdict.CanonicalPath);
        }

        disk.Asked.Should().NotContain(asked => asked.Contains("blocked"), "nobody named that share ({0})", state);
        return text.ToString();
    }

    private static RecordingProbe NewDisk()
    {
        var disk = new RecordingProbe();
        disk.Drives['Q'] = @"\Device\HarddiskVolume20";
        disk.Drives['R'] = @"\Device\HarddiskVolume21";
        disk.Links[@"Q:\link"] = @"D:\real";
        disk.Links[@"C:\above"] = @"R:\moved";
        disk.Links[@"C:\hop1"] = @"C:\hop2";
        disk.Links[@"C:\hop2"] = @"R:\end";
        disk.Links[@"C:\unsupported"] = @"\\?\Volume{00000000-0000-0000-0000-000000000000}\x";
        disk.Links[@"C:\unnamed"] = @"\\blocked\share";
        disk.Links[@"C:\plain\out"] = @"D:\outside";
        disk.Links[@"C:\plain\into"] = @"Q:\link\item";
        disk.Links[@"C:\plain\other-drive"] = @"R:\other";
        disk.Links[@"C:\plain\network"] = @"\\blocked\share";
        disk.Links[@"D:\real\out"] = @"D:\outside";
        disk.LongNames[@"C:\SHORTN~1"] = @"C:\short name";
        disk.Missing.Add(@"S:\none");
        return disk;
    }

    private static void NoChange(RecordingProbe disk)
    {
    }

    private static void Remove(RecordingProbe disk, params char[] drives) => disk.MissingDrives.UnionWith(drives);

    private static void Unlist(RecordingProbe disk, params char[] drives)
    {
        Remove(disk, drives);
        foreach (var drive in drives)
            disk.Drives.Remove(drive);
    }

    private static void Restore(RecordingProbe disk) => disk.MissingDrives.Clear();

    private static void LeadElsewhere(RecordingProbe disk)
    {
        foreach (var link in FirstLinks)
            disk.Links[link] = @"D:\elsewhere";
    }

    private static void LeadToAnUnnamedPlace(RecordingProbe disk)
    {
        foreach (var link in FirstLinks)
            disk.Links[link] = @"\\blocked\share";
    }

    private static void MakeTheMissingRootALink(RecordingProbe disk)
    {
        disk.Missing.Clear();
        disk.Links[@"S:\none"] = @"D:\outside";
    }

    private static void BlockLinks(RecordingProbe disk) => disk.Unreadable.UnionWith(FirstLinks);

    private static void TakeSharesOffline(RecordingProbe disk) =>
        disk.Offline.UnionWith(
            [@"\\trusted\share", @"\\trusted\share\x", @"\\server\share\team", @"\\server\share\team\x"]);

    private static readonly string[] FirstLinks = [@"Q:\link", @"C:\above", @"C:\hop1"];
}
