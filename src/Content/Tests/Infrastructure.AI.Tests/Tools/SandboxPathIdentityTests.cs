using Domain.Common.Helpers;
using FluentAssertions;
using Infrastructure.AI.MetaHarness;
using Infrastructure.AI.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Infrastructure.AI.Tests.Tools;

/// <summary>
/// Pins one invariant over every file operation: the path the sandbox checks and the path the
/// operation opens name the same thing.
/// </summary>
/// <remarks>
/// Windows drops trailing spaces and dots from a name only in some positions, so cleaning a path
/// twice can name a different entry than cleaning it once. These tests use a real neighbouring
/// directory whose name differs from the root only by such a character.
/// </remarks>
public sealed class SandboxPathIdentityTests : IDisposable
{
    private const string Needle = "needle-outside-the-sandbox";
    private const string OutsideFile = "outside.txt";
    private const string Extended = @"\\?\";

    private readonly string _scope = Path.Combine(Path.GetTempPath(), $"fss-id-{Guid.NewGuid():N}");
    private readonly string _root;

    public SandboxPathIdentityTests()
    {
        _root = Path.Combine(_scope, "root");
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "inside.txt"), "ordinary content");
    }

    /// <summary>Removes everything, including names only the extended prefix can address.</summary>
    public void Dispose()
    {
        var scope = OperatingSystem.IsWindows() ? Extended + _scope : _scope;
        if (Directory.Exists(scope))
            Directory.Delete(scope, recursive: true);
    }

    /// <summary>
    /// The neighbour's name is the root's name plus the first value; the second is what follows the
    /// root in the requested path.
    /// </summary>
    public static TheoryData<string, string> NeighbourSpellings => new()
    {
        { " ", @" \" },
        { " ", " /" },
        { " ", @" \\" },
        { " ", @" .\" },
        { "  ", @"  \" },
        { ". ", @". \" },
        { " . ", @" . \" },
    };

    /// <summary>Every operation the tool offers, against every neighbour spelling.</summary>
    public static TheoryData<string, string, string> OperationsOnNeighbours()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var spelling in NeighbourSpellings)
        {
            foreach (var operation in new[] { "list", "search", "read", "exists", "exists-file", "write" })
                data.Add(operation, (string)spelling[0], (string)spelling[1]);
        }

        return data;
    }

    [SkippableTheory]
    [MemberData(nameof(OperationsOnNeighbours))]
    public async Task Operation_NeighbourDifferingByTrailingCharacters_ReachesNothingOutside(
        string operation, string suffix, string requested)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows trims trailing spaces and dots.");
        PlantNeighbour(suffix);
        var sut = CreateService();
        var path = _root + requested;

        var outcome = await OutcomeOf(async () => operation switch
        {
            "list" => string.Join('|', await sut.ListDirectoryAsync(path)),
            "search" => string.Join('|', (await sut.SearchFilesAsync(path, "needle")).Select(hit => hit.Snippet)),
            "read" => await sut.ReadFileAsync(path + OutsideFile),
            "exists" => (await sut.ExistsAsync(path)).ToString(),
            "exists-file" => (await sut.ExistsAsync(path + OutsideFile)).ToString(),
            _ => await WriteAsync(sut, path + "planted.txt"),
        });

        outcome.Should().BeOneOf(nameof(UnauthorizedAccessException), bool.FalseString);
        File.Exists(Extended + _root + suffix + (char)92 + "planted.txt").Should().BeFalse();
    }

    [Fact]
    public async Task ListDirectoryAsync_RootWithOrdinarySeparator_ListsTheRoot()
    {
        var names = await CreateService().ListDirectoryAsync(_root + Path.DirectorySeparatorChar);

        names.Should().Equal(["inside.txt"], "the control must show the request itself works");
    }

    [Fact]
    public async Task ListDirectoryAsync_OrdinarySibling_IsRefused()
    {
        Directory.CreateDirectory(_root + "-copy");

        var act = () => CreateService().ListDirectoryAsync(_root + "-copy" + Path.DirectorySeparatorChar);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [SkippableTheory]
    [InlineData(@" \x.txt")]
    [InlineData(@" \sub\x.txt")]
    [InlineData(@" \")]
    [InlineData(@" \\")]
    [InlineData(@" .\")]
    [InlineData(@"\mid \leaf\x.txt")]
    [InlineData(@"\dots...\leaf\x.txt", true)]
    public async Task WriteFileAsync_NameEndingInSpaceOrDot_CreatesNoSuchDirectory(
        string requested, bool refusedByTextCheck = false)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Such names are ordinary elsewhere.");

        var outcome = await OutcomeOf(() => WriteAsync(CreateService(), _root + requested));

        AmbiguousNamesUnder(_scope).Should().BeEmpty(
            "the tool must not be able to plant a name that Windows spells two ways");
        outcome.Should().StartWith(
            refusedByTextCheck ? nameof(ArgumentException) : nameof(UnauthorizedAccessException));
    }

    [SkippableTheory]
    [InlineData(@"\")]
    [InlineData("/")]
    [InlineData("drive")]
    public void DriveRoot_CurrentDirectoryIsTheAllowedRoot_IsNotMistakenForIt(string requested)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows reads a bare drive as the current directory.");
        var current = Directory.GetCurrentDirectory();
        var driveRoot = Path.GetPathRoot(current)!;
        var guard = new SandboxedPathGuard(NullLogger.Instance, [current]);

        guard.IsPathAllowed(driveRoot).Should().BeFalse("the drive root is not the current directory");
        guard.IsPathAllowed(current).Should().BeTrue("the control must show the root itself is allowed");
        var act = () => guard.ResolveAndValidate(requested == "drive" ? driveRoot : requested);
        act.Should().Throw<UnauthorizedAccessException>("a refusal must be a decision, not a crash");
    }

    [SkippableFact]
    public void LinkToDriveRoot_CurrentDirectoryIsTheAllowedRoot_IsRefused()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows reads a bare drive as the current directory.");
        var current = Directory.GetCurrentDirectory();

        // Never a real link. This directory is inside the source tree, and another test searches that
        // tree at the same time. Its search would follow the link into the whole drive, and would
        // carry on there even after the link was deleted.
        var link = Path.Combine(current, "to-drive");
        var probe = new RecordingProbe();
        probe.Links[link] = Path.GetPathRoot(current)!;
        var guard = new SandboxedPathGuard(NullLogger.Instance, [current], null, probe);

        var act = () => guard.ResolveAndValidate(link);

        act.Should().Throw<UnauthorizedAccessException>();
        probe.Asked.Should().Contain("link " + link, "the refusal must come from where the link leads");
        guard.IsPathAllowed(Path.Combine(current, "ordinary")).Should().BeTrue("this is the control");
    }

    [SkippableTheory]
    [InlineData(@"C:\work \")]
    [InlineData(@"C:\work. \")]
    [InlineData(@"C:\work \sub")]
    [InlineData(@"\\.\C:\work")]
    [InlineData(@"\\?\Volume{0}\work")]
    [InlineData("NUL")]
    [InlineData(@"C:\work::$INDEX_ALLOCATION")]
    [InlineData(@"\\")]
    public void Constructor_ConfiguredPathWithTwoMeanings_AllowsNothingAndNeverDropsADenyRule(string configured)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows gives these paths two meanings.");

        var asAllowed = new SandboxedPathGuard(NullLogger.Instance, [configured, _root]);
        var asProtected = () => new SandboxedPathGuard(NullLogger.Instance, [_root], [configured]);

        asAllowed.AllowedPathCount.Should().Be(1, "one bad root must not take the others down with it");
        asAllowed.IsPathAllowed(_root).Should().BeTrue();
        asProtected.Should().Throw<ArgumentException>("a dropped deny rule would protect nothing");
    }

    [SkippableTheory]
    [InlineData("", @"\")]
    [InlineData("", @"\\")]
    [InlineData("", " ")]
    [InlineData("", ".")]
    [InlineData(Extended, "")]
    public async Task Constructor_ConfiguredRootWithOrdinaryOddEnding_StillNamesTheRoot(string prefix, string ending)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has these spellings.");
        var sut = new FileSystemService(
            NullLogger<FileSystemService>.Instance, [prefix + _root + ending]);

        (await sut.ReadFileAsync(Path.Combine(_root, "inside.txt"))).Should().Be("ordinary content");
        (await sut.ReadFileAsync("inside.txt")).Should().Be("ordinary content");
    }

    [SkippableTheory]
    [InlineData("", "")]
    [InlineData(Extended, "")]
    [InlineData("", @" \")]
    [InlineData("", @".\")]
    [InlineData("", @"\\")]
    public void ResolveAndValidate_ProtectedDirectoryHoweverSpelled_IsRefused(string rootPrefix, string ending)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has these spellings.");
        var state = Directory.CreateDirectory(Path.Combine(_root, "state")).FullName;
        var guard = new SandboxedPathGuard(NullLogger.Instance, [rootPrefix + _root], [state]);

        var act = () => guard.ResolveAndValidate(state + ending);
        var throughPrefix = () => guard.ResolveAndValidate(Extended + state);

        act.Should().Throw<UnauthorizedAccessException>();
        throughPrefix.Should().Throw<UnauthorizedAccessException>();
        guard.IsPathAllowed(_root).Should().BeTrue("the control must show the root itself is allowed");
    }

    [SkippableFact]
    public async Task SearchAndList_NamesEndingInSpace_NeverStandInForAnotherEntry()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Such names are ordinary elsewhere.");
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        File.WriteAllText(Path.Combine(_root, "sub", "plain.txt"), "needle");
        Directory.CreateDirectory(Extended + Path.Combine(_root, "sub") + " ");
        File.WriteAllText(Extended + Path.Combine(_root, "sub") + @" \spaced.txt", "needle");
        File.WriteAllText(Path.Combine(_root, "pair.txt"), "needle");
        File.WriteAllText(Extended + Path.Combine(_root, "pair.txt") + " ", "needle");
        var sut = CreateService();

        var hits = await sut.SearchFilesAsync(_root, "needle");
        var names = await sut.ListDirectoryAsync(_root);

        hits.Select(hit => hit.FilePath).Should().Equal(
            ["pair.txt", "sub/plain.txt"], "each result must be read once, from the entry it names");
        names.Should().Contain("sub /", "listing still shows what the allowed directory holds");
        new SandboxedPathGuard(NullLogger.Instance, [_root])
            .IsPathAllowed(Path.Combine(_root, "sub") + " ").Should().BeFalse();
        var act = () => sut.ListDirectoryAsync(Path.Combine(_root, "sub") + @" \");
        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [SkippableFact]
    public void EnumerateDirectories_SkillRootWithSpacedNeighbour_ReachesNothingOutside()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows trims trailing spaces and dots.");
        PlantNeighbour(" ");
        Directory.CreateDirectory(Extended + _root + @" \outside-skill");
        Directory.CreateDirectory(Path.Combine(_root, "inside-skill"));
        Directory.CreateDirectory(Extended + Path.Combine(_root, "inside-skill") + " ");
        Directory.GetDirectories(_root).Should().HaveCount(2, "the setup must really create both");
        var reader = new MaterializedSkillDirectoryFileReader(_root, NullLogger.Instance);

        var enumerate = () => reader.EnumerateDirectories(_root + @" \");
        var exists = () => reader.DirectoryExists(_root + @" \");

        enumerate.Should().Throw<UnauthorizedAccessException>();
        exists.Should().Throw<UnauthorizedAccessException>();
        reader.EnumerateDirectories(_root).Should().ContainSingle().Which.Should().EndWith("inside-skill");
    }

    [SkippableFact]
    public void ResolveAndValidate_PathThroughParentLinks_ReturnsTheLinkFreePath()
    {
        var real = Directory.CreateDirectory(Path.Combine(_root, "real", "deep")).FullName;
        File.WriteAllText(Path.Combine(real, "file.txt"), "content");
        SandboxLinkFactory.CreateDirectoryLink(Path.Combine(_root, "second"), Path.Combine(_root, "real"));
        SandboxLinkFactory.CreateDirectoryLink(Path.Combine(_root, "first"), Path.Combine(_root, "second"));
        var guard = new SandboxedPathGuard(NullLogger.Instance, [_root]);

        var opened = guard.ResolveAndValidate(Path.Combine(_root, "first", "deep", "file.txt"));

        opened.Should().Be(
            guard.ResolveAndValidate(Path.Combine(real, "file.txt")),
            "the returned path is what gets opened, so it must be the one that was checked");
        opened.Should().NotContain("first").And.NotContain("second");
    }

    [SkippableFact]
    public async Task SearchFilesAsync_LinkBackToItsOwnParent_FinishesAndReportsEachFileOnce()
    {
        File.WriteAllText(Path.Combine(_root, "hit.txt"), "needle");
        SandboxLinkFactory.CreateDirectoryLink(Path.Combine(_root, "again"), _root);

        var hits = await CreateService().SearchFilesAsync(_root, "needle");

        hits.Select(hit => hit.FilePath).Should().Equal("hit.txt");
    }

    [SkippableFact]
    public async Task SearchFilesAsync_DirectoryLinkInsideTheSandbox_ReportsTheNameTheCallerCanUse()
    {
        var other = Directory.CreateDirectory(Path.Combine(_scope, "other")).FullName;
        File.WriteAllText(Path.Combine(other, "hit.txt"), "needle");
        SandboxLinkFactory.CreateDirectoryLink(Path.Combine(_root, "linked"), other);
        var sut = new FileSystemService(NullLogger<FileSystemService>.Instance, [_root, other]);

        var hit = (await sut.SearchFilesAsync(_root, "needle")).Should().ContainSingle().Subject;

        hit.FilePath.Should().Be("linked/hit.txt");
        (await sut.ReadFileAsync(hit.FilePath)).Should().Be("needle");
    }

    [SkippableTheory]
    [InlineData(@"C:\root\link", @"C:\root\link")]
    [InlineData(@"C:\root\link", @"..\root\link")]
    public void ResolveAndValidate_LinkLoop_IsRefused(string link, string target)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Links[link] = target;
        var guard = new SandboxedPathGuard(NullLogger.Instance, [@"C:\root"], null, probe);

        var act = () => guard.ResolveAndValidate(link);

        act.Should().Throw<UnauthorizedAccessException>();
    }

    [SkippableTheory]
    [InlineData(@"sub", @"D:\root\sub\x")]
    [InlineData(@"\root\sub", @"D:\root\sub\x")]
    [InlineData(@"D:\root\sub", @"D:\root\sub\x")]
    [InlineData(@"\\?\D:\root\sub", null)]
    [InlineData(@"\elsewhere", null)]
    [InlineData(@"D:sub", null)]
    [InlineData(@"D:\root\sub \", null)]
    public void ResolveAndValidate_LinkTargetForms_ResolveFromTheLinkOrAreRefused(string target, string? expected)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Links[@"D:\root\link"] = target;
        var guard = new SandboxedPathGuard(NullLogger.Instance, [@"D:\root"], null, probe);

        var act = () => guard.ResolveAndValidate(@"D:\root\link\x");

        if (expected is null)
            act.Should().Throw<UnauthorizedAccessException>();
        else
            act().Should().Be(expected);
    }

    [SkippableFact]
    public void ResolveAndValidate_EntryThatCannotBeInspected_IsRefused()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Unreadable.Add(@"C:\root\unknown");
        var guard = new SandboxedPathGuard(NullLogger.Instance, [@"C:\root"], null, probe);

        var act = () => guard.ResolveAndValidate(@"C:\root\unknown\x");

        act.Should().Throw<UnauthorizedAccessException>("it might be a link, and nothing shows that it is not");
    }

    [SkippableFact]
    public void ResolveVerdict_FileAtADriveRoot_NamesThatFile()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has drive roots.");
        var probe = new RecordingProbe();
        probe.Files.Add(@"D:\file.txt");
        var guard = new SandboxedPathGuard(NullLogger.Instance, [@"D:\"], null, probe);
        var memo = new Dictionary<string, SandboxedPathGuard.DirectoryVerdict> { ["D:"] = new(true, "D:") };

        guard.ResolveAndValidate(@"D:\").Should().Be(@"D:\", "a bare drive would mean its current directory");
        guard.ResolveVerdict(@"D:\file.txt", memo).CanonicalPath.Should().Be(@"D:\file.txt");
        guard.ResolveAndValidate("file.txt").Should().Be(@"D:\file.txt");
    }

    [Fact]
    public void ResolveVerdict_FileInheritingTheVerdictOfTheTopFolder_IsAFullPath()
    {
        var top = Path.GetPathRoot(Path.GetTempPath())!;
        var probe = new RecordingProbe();
        probe.Files.Add(top + "file.txt");
        var guard = new SandboxedPathGuard(NullLogger.Instance, [top], null, probe);
        var memo = new Dictionary<string, SandboxedPathGuard.DirectoryVerdict>
        {
            [PathSyntax.TrimSeparators(top)] = guard.ResolveVerdict(top),
        };

        guard.ResolveVerdict(top + "file.txt", memo).CanonicalPath.Should().Be(
            top + "file.txt", "a relative path would be opened in the current directory");
    }

    [SkippableFact]
    public void ResolveAndValidate_DriveRelativePathIntoTheRoot_IsRefused()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has drive-relative paths.");
        var current = Directory.GetCurrentDirectory();
        var guard = new SandboxedPathGuard(NullLogger.Instance, [current]);

        var act = () => guard.ResolveAndValidate(current[..2] + "x.txt");

        act.Should().Throw<UnauthorizedAccessException>("its meaning depends on the current directory");
    }

    [SkippableFact]
    public void Canonicalizers_TrimmedInput_IsNeverCleanedIntoAnotherEntry()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows reads these two ways.");
        var drive = Directory.GetCurrentDirectory()[..2];
        var adapter = new FileSystemPathCanonicalizer([_root]);

        adapter.Canonicalize(_root).Should().Be(
            new SandboxPathCanonicalizer([_root]).Roots[0].Location, "ordinary input must still resolve");
        adapter.Canonicalize(_root + " ").Should().BeNull("cleaning it again would name the root");
        adapter.Canonicalize(drive).Should().Be(drive);
    }

    private FileSystemService CreateService() =>
        new(NullLogger<FileSystemService>.Instance, [_root]);

    private void PlantNeighbour(string suffix)
    {
        var neighbour = Extended + _root + suffix;
        Directory.CreateDirectory(neighbour);
        File.WriteAllText(neighbour + @"\" + OutsideFile, Needle);
        Directory.GetFiles(neighbour).Should().HaveCount(1, "the setup must really create the neighbour");
        Directory.GetFiles(_root).Should().HaveCount(1, "the setup must not write into the root");
    }

    private static List<string> AmbiguousNamesUnder(string directory) =>
        new DirectoryInfo(Extended + directory)
            .EnumerateFileSystemInfos("*", SearchOption.AllDirectories)
            .Select(entry => entry.Name)
            .Where(name => name.EndsWith(' ') || name.EndsWith('.'))
            .ToList();

    private static async Task<string> WriteAsync(FileSystemService sut, string path)
    {
        await sut.WriteFileAsync(path, "planted");
        return "written";
    }

    private static async Task<string> OutcomeOf(Func<Task<string>> operation)
    {
        try
        {
            return await operation();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return ex.GetType().Name;
        }
    }
}
