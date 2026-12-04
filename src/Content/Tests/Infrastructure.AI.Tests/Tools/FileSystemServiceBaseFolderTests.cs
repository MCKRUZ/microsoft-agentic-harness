using FluentAssertions;
using Infrastructure.AI.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Infrastructure.AI.Tests.Tools;

/// <summary>
/// Code that reads a record of the file tool's calls asks the service which base folder a relative path went under.
/// The answer is only worth having if it is the folder the service really uses, so each test checks it against what the
/// service reads or writes.
/// </summary>
public sealed class FileSystemServiceBaseFolderTests : IDisposable
{
    private readonly string _parent = Directory.CreateTempSubdirectory("base-folder-").FullName;
    private readonly string _first;
    private readonly string _second;
    private readonly FileSystemService _sut;

    public FileSystemServiceBaseFolderTests()
    {
        _first = Directory.CreateDirectory(Path.Combine(_parent, "first")).FullName;
        _second = Directory.CreateDirectory(Path.Combine(_parent, "second")).FullName;
        _sut = new FileSystemService(NullLogger<FileSystemService>.Instance, [_first, _second]);
    }

    public void Dispose() => Directory.Delete(_parent, recursive: true);

    [Fact]
    public async Task FindBaseFolder_FileOnlyInTheSecondFolder_IsTheFolderTheServiceReads()
    {
        File.WriteAllText(Path.Combine(_second, "only.txt"), "second");

        var chosen = _sut.FindBaseFolder("only.txt");

        (chosen, await _sut.ReadFileAsync("only.txt")).Should().Be((_second, "second"));
    }

    [Fact]
    public async Task FindBaseFolder_FileInBothFolders_IsTheFirst()
    {
        File.WriteAllText(Path.Combine(_first, "both.txt"), "first");
        File.WriteAllText(Path.Combine(_second, "both.txt"), "second");

        var chosen = _sut.FindBaseFolder("both.txt");

        (chosen, await _sut.ReadFileAsync("both.txt")).Should().Be((_first, "first"));
    }

    [Fact]
    public async Task FindBaseFolder_NewFile_IsTheFolderAWriteGoesTo()
    {
        var chosen = _sut.FindBaseFolder("new.txt");
        await _sut.WriteFileAsync("new.txt", "x");

        (chosen, File.Exists(Path.Combine(_first, "new.txt"))).Should().Be((_first, true));
    }

    // A reader resolves the record later, perhaps from another working folder, so it needs the absolute folder the
    // service settled on, not the setting's text.
    [Fact]
    public async Task FindBaseFolder_RelativeSetting_IsTheAbsoluteFolderTheServiceWritesTo()
    {
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, _first);
        var sut = new FileSystemService(NullLogger<FileSystemService>.Instance, [relative]);

        var chosen = sut.FindBaseFolder("new.txt");
        await sut.WriteFileAsync("new.txt", "x");

        (chosen, File.Exists(Path.Combine(_first, "new.txt"))).Should().Be((_first, true));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../outside.txt")]
    [InlineData("a/../../outside.txt")]
    public void FindBaseFolder_PathTheServiceRefusesOrBlank_IsNull(string path) =>
        _sut.FindBaseFolder(path).Should().BeNull();

    [Fact]
    public void FindBaseFolder_RootedPath_IsNull() =>
        _sut.FindBaseFolder(Path.Combine(_first, "a.txt")).Should().BeNull();

    [Fact]
    public void FindBaseFolder_NoBaseFolders_IsNull() =>
        new FileSystemService(NullLogger<FileSystemService>.Instance, []).FindBaseFolder("a.txt").Should().BeNull();
}
