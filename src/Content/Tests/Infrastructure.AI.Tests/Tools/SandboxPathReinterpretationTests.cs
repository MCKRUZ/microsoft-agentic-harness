using System.Runtime.InteropServices;
using System.Text;
using FluentAssertions;
using Infrastructure.AI.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Infrastructure.AI.Tests.Tools;

/// <summary>
/// Pins one invariant: every path the sandbox hands to Windows, or returns to be opened, is one
/// Windows uses exactly as written.
/// </summary>
/// <remarks>
/// A path can change meaning after its text was checked: a short name expands to a name ending in a
/// dot, a link stores text Windows reads differently, or a name is another name for its own entry.
/// </remarks>
public sealed class SandboxPathReinterpretationTests : IDisposable
{
    private const string Extended = @"\\?\";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fss-re-{Guid.NewGuid():N}");

    public SandboxPathReinterpretationTests() => Directory.CreateDirectory(_root);

    /// <summary>Removes everything, including names only the extended prefix can address.</summary>
    public void Dispose()
    {
        var root = OperatingSystem.IsWindows() ? Extended + _root : _root;
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    [SkippableTheory]
    [InlineData("long-name.", "")]
    [InlineData("long-name.", @"\x.txt")]
    [InlineData("long-name ", "")]
    [InlineData("long-name ", @"\x.txt")]
    [InlineData("NUL", "")]
    [InlineData("NUL", @"\x.txt")]
    [InlineData("long-name::$INDEX_ALLOCATION", "")]
    [InlineData("long-name::$INDEX_ALLOCATION", @"\x.txt")]
    public void ResolveAndValidate_ShortNameExpandsToUnclearName_IsRefusedBeforeItIsLookedUp(
        string longName, string rest)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has short names.");
        var probe = new RecordingProbe();
        probe.LongNames[@"C:\root\LONGNA~1"] = @"C:\root\" + longName;
        probe.LongNames[@"C:\root\ORDINA~1"] = @"C:\root\ordinary";
        var guard = new SandboxedPathGuard(NullLogger.Instance, [@"C:\root"], null, probe);

        var act = () => guard.ResolveAndValidate(@"C:\root\LONGNA~1" + rest);

        guard.ResolveAndValidate(@"C:\root\ORDINA~1" + rest).Should().Be(
            @"C:\root\ordinary" + rest, "the control must show that an ordinary short name still works");
        act.Should().Throw<UnauthorizedAccessException>();
        probe.Reinterpreted.Should().BeEmpty("Windows would look up a different entry than the one checked");
    }

    [SkippableTheory]
    [InlineData(@"C:\root\NUL")]
    [InlineData(@"C:\root\NUL\x.txt")]
    [InlineData(@"C:\root\x.txt:stream")]
    [InlineData(@"C:\root\sub::$INDEX_ALLOCATION\x.txt")]
    public void Resolve_NameThatIsADeviceOrAnotherNameForAnEntry_IsRefusedBeforeItIsLookedUp(string path)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has these names.");
        var probe = new RecordingProbe();
        var guard = new SandboxedPathGuard(NullLogger.Instance, [@"C:\root"], null, probe);
        var adapter = new FileSystemPathCanonicalizer([@"C:\root"], probe);

        guard.IsPathAllowed(path).Should().BeFalse();
        adapter.CanonicalizeRequest(path, []).Should().BeNull();

        guard.IsPathAllowed(@"C:\root\sub\x.txt").Should().BeTrue("the control must show an ordinary path passes");
        probe.Reinterpreted.Should().BeEmpty();
    }

    [SkippableFact]
    public void ResolveRequest_ExpandedNameMakesTheRestUnclear_IsRefusedThoughTheRestDoesNotExist()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has short names.");
        var unclear = @"C:\root\long-" + (char)0xE07E; // stands in for '~', so no path may hold both
        var probe = new RecordingProbe();
        probe.LongNames[@"C:\root\ORDINA~1"] = @"C:\root\ordinary";
        probe.LongNames[@"C:\root\LONGNA~1"] = unclear;
        probe.Missing.Add(@"C:\root\ordinary\new");
        probe.Missing.Add(unclear + @"\new");
        var sut = new SandboxPathCanonicalizer([@"C:\root"], probe);

        sut.ResolveRequest(@"C:\root\ORDINA~1\new\x~1").Should().Be(
            @"C:\root\ordinary\new\x~1", "this is the control");
        sut.ResolveRequest(@"C:\root\LONGNA~1\new\x~1").Should().BeNull();
    }

    [SkippableTheory]
    [InlineData("NUL")]
    [InlineData("x.txt:stream")]
    public void ResolveVerdict_FoundFileWithUnclearName_IsRefusedBeforeItIsLookedUp(string name)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has these names.");
        var probe = new RecordingProbe();
        probe.Files.Add(@"C:\root\" + name);
        probe.Files.Add(@"C:\root\ordinary.txt");
        var guard = new SandboxedPathGuard(NullLogger.Instance, [@"C:\root"], null, probe);
        var memo = new Dictionary<string, SandboxedPathGuard.DirectoryVerdict>
        {
            [@"C:\root"] = new(true, @"C:\root"),
        };

        guard.ResolveVerdict(@"C:\root\" + name, memo).IsAllowed.Should().BeFalse();

        guard.ResolveVerdict(@"C:\root\ordinary.txt", memo).IsAllowed.Should().BeTrue("this is the control");
        probe.Reinterpreted.Should().BeEmpty("even asking about a device can have an effect");
    }

    [SkippableTheory]
    [InlineData("long-state.")]
    [InlineData("long-state ")]
    public void ResolveAndValidate_ShortNameOfARealNeighbourOfProtectedState_NeverReachesTheState(string neighbour)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has short names.");
        var state = Directory.CreateDirectory(Path.Combine(_root, "long-state")).FullName;
        File.WriteAllText(Path.Combine(state, "f.txt"), "PROTECTED");
        var shortName = CreateAndGetShortPath(neighbour);
        var ordinary = CreateAndGetShortPath("ordinary-long-name");
        var guard = new SandboxedPathGuard(NullLogger.Instance, [_root], [state]);

        var openFile = () => guard.ResolveAndValidate(Path.Combine(shortName, "f.txt"));
        var openDirectory = () => guard.ResolveAndValidate(shortName);

        File.ReadAllText(guard.ResolveAndValidate(Path.Combine(ordinary, "f.txt"))).Should().Be(
            "ordinary-long-name", "the control must show that a short name reaches its own directory");
        openFile.Should().Throw<UnauthorizedAccessException>();
        openDirectory.Should().Throw<UnauthorizedAccessException>();
    }

    [SkippableFact]
    public async Task Link_ToAnotherNameForAProtectedDirectory_NeverReachesIt()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has this second name for a directory.");
        var state = Directory.CreateDirectory(Path.Combine(_root, "state")).FullName;
        File.WriteAllText(Path.Combine(state, "f.txt"), "needle");
        var link = Path.Combine(_root, "link");
        SandboxLinkFactory.CreateDirectoryLink(link, @"state::$INDEX_ALLOCATION");
        File.ReadAllText(Path.Combine(link, "f.txt")).Should().Be(
            "needle", "the control must show that Windows itself follows this link");
        var sut = new FileSystemService(NullLogger<FileSystemService>.Instance, [_root], [state]);

        var hits = await sut.SearchFilesAsync(_root, "needle");
        var list = () => sut.ListDirectoryAsync(link);

        hits.Should().BeEmpty();
        await list.Should().ThrowAsync<UnauthorizedAccessException>();
        new FileSystemPathCanonicalizer([_root]).CanonicalizeRequest(link, []).Should().BeNull();
    }

    [SkippableFact]
    public void Link_ToAVolumeIdPath_IsReadAsTheRealFolderRatherThanARelativeName()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has volume-id paths.");
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        var workspace = Directory.CreateDirectory(Path.Combine(_root, "workspace")).FullName;
        File.WriteAllText(Path.Combine(outside, "f.txt"), "OUTSIDE");
        var drive = Path.GetPathRoot(outside)!;
        var volume = new StringBuilder(128);
        Skip.IfNot(
            GetVolumeNameForVolumeMountPointW(drive, volume, (uint)volume.Capacity),
            "This drive has no volume id.");
        var link = Path.Combine(workspace, "link");
        SandboxLinkFactory.CreateDirectoryLink(link, volume + outside[drive.Length..]);
        File.ReadAllText(Path.Combine(link, "f.txt")).Should().Be(
            "OUTSIDE", "the control must show that Windows itself follows this link");

        var open = () => new SandboxedPathGuard(NullLogger.Instance, [workspace])
            .ResolveAndValidate(Path.Combine(link, "new.txt"));

        open.Should().Throw<UnauthorizedAccessException>("a misread target looks like a file yet to be created");
        var adapter = new FileSystemPathCanonicalizer([workspace]);
        var realOutside = adapter.Canonicalize(outside);
        realOutside.Should().NotBeNull();
        adapter.Canonicalize(link).Should().Be(realOutside, "a deny rule on the link must cover the real folder");
        adapter.CanonicalizeRequest(Path.Combine(link, "new.txt"), [])
            .Should().Be(Path.Combine(realOutside!, "new.txt"));
        new SandboxedPathGuard(NullLogger.Instance, [_root], [link])
            .IsPathAllowed(Path.Combine(outside, "f.txt")).Should().BeFalse();
        new SandboxedPathGuard(NullLogger.Instance, [_root], [workspace])
            .IsPathAllowed(Path.Combine(outside, "f.txt")).Should().BeTrue("this is the control");
    }

    // Cleaning this path once leaves "x ". Following the link cleans the rest of the path again,
    // which would drop the space and name "x". One clean already drops a single dot before a separator.
    [SkippableTheory]
    [InlineData(@"C:\root\link\x \", false)]
    [InlineData(@"C:\root\link\x.\", true)]
    [InlineData(@"C:\root\link\x\", true)]
    public void ResolveAndValidate_UnclearNameBelowALink_IsNotCleanedTwice(string path, bool isAllowed)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows rewrites paths.");
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(@"C:\root\link\x \")).Should().EndWith(
            "x ", "the control must show that one clean keeps the space");
        Path.GetFullPath(@"C:\root\link\x.\").Should().Be(@"C:\root\link\x\", "a dot there is already gone");
        var probe = new RecordingProbe();
        probe.Links[@"C:\root\link"] = @"C:\root\real";
        var guard = new SandboxedPathGuard(NullLogger.Instance, [@"C:\root"], null, probe);

        var act = () => guard.ResolveAndValidate(path);

        if (isAllowed)
            act().Should().Be(@"C:\root\real\x");
        else
            act.Should().Throw<UnauthorizedAccessException>();
    }

    [SkippableFact]
    public void IsSingleLinked_PathWindowsWouldReadDifferently_IsRefusedWithoutAsking()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows rewrites paths.");
        var probe = new RecordingProbe();
        var guard = new SandboxedPathGuard(NullLogger.Instance, [@"C:\root"], [@"C:\state"], probe);

        guard.IsSingleLinked(@"C:\root\x.txt ").Should().BeFalse("another entry's link count says nothing about it");

        guard.IsSingleLinked(@"C:\root\x.txt").Should().BeTrue("this is the control");
        probe.Reinterpreted.Should().BeEmpty();
    }

    [SkippableFact]
    public void Resolve_FileInANetworkRoot_AsksTheStandInAboutItsHardLinks()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        const string Root = @"\\trusted\share\work";
        var probe = new RecordingProbe();
        var guard = new SandboxedPathGuard(NullLogger.Instance, [Root], [Root + @"\state"], probe);

        guard.ResolveAndValidate(Root + @"\x.txt").Should().Be(Root + @"\x.txt");

        probe.Asked.Should().Contain(
            "links " + Root + @"\x.txt", "the hard-link check must never ask the real network");
    }

    [SkippableFact]
    public void Resolve_UnreadableEntryInsideTheOuterRoot_IsRefusedEvenAboveAnInnerRoot()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Unreadable.Add(@"C:\root\a");
        var guard = new SandboxedPathGuard(NullLogger.Instance, [@"C:\root", @"C:\root\a\b"], null, probe);
        var adapter = new FileSystemPathCanonicalizer([@"C:\root", @"C:\root\a\b"], probe);

        var act = () => guard.ResolveAndValidate(@"C:\root\a\b\x.txt");

        act.Should().Throw<UnauthorizedAccessException>("a tool working in the outer root could have replaced it");
        adapter.CanonicalizeRequest(@"C:\root\a\b\x.txt", []).Should().BeNull();
    }

    [SkippableFact]
    public void Constructor_ProtectedPathThatCannotBeResolved_IsRejected()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\loop"] = @"C:\loop";

        var act = () => new SandboxedPathGuard(NullLogger.Instance, [@"C:\root"], [@"C:\loop\state"], probe);

        act.Should().Throw<ArgumentException>("the deny list would hold a name that its real target never matches");
    }

    private string CreateAndGetShortPath(string name)
    {
        var path = Extended + Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        File.WriteAllText(path + @"\f.txt", name);

        var buffer = new StringBuilder(1024);
        GetShortPathNameW(path, buffer, (uint)buffer.Capacity);
        var leaf = Path.GetFileName(buffer.ToString());
        Skip.IfNot(leaf.Contains('~'), "This volume does not create short names.");
        return Path.Combine(_root, leaf);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string path, StringBuilder buffer, uint length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mount, StringBuilder buffer, uint length);
}
