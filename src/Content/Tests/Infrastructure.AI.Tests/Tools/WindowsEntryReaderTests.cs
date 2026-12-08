using System.Runtime.InteropServices;
using System.Text;
using FluentAssertions;
using Infrastructure.AI.Tools;
using Xunit;

namespace Infrastructure.AI.Tests.Tools;

/// <summary>
/// Proves on real local files that Windows is asked about one entry itself, never what it links to.
/// </summary>
public sealed class WindowsEntryReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fss-link-{Guid.NewGuid():N}");

    public WindowsEntryReaderTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [SkippableFact]
    public void ReadListedName_ShortName_IsTheLongName()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has short names.");
        var folder = Directory.CreateDirectory(Path.Combine(_root, "a-long-folder-name")).FullName;
        var buffer = new StringBuilder(1024);
        GetShortPathNameW(folder, buffer, (uint)buffer.Capacity);
        var shortName = Path.GetFileName(buffer.ToString());
        Skip.IfNot(shortName.Contains('~'), "Short names are turned off on this drive.");

        WindowsEntryReader.ReadListedName(Path.Combine(_root, shortName)).Should().Be("a-long-folder-name");
        WindowsEntryReader.ReadListedName(folder).Should().Be("a-long-folder-name", "this is the control");
    }

    [SkippableTheory]
    [InlineData("*")]
    [InlineData("fi?e")]
    [InlineData("missing~1")]
    public void ReadListedName_NameThatIsNotOneEntry_Throws(string name)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "This is a Windows question.");
        File.WriteAllText(Path.Combine(_root, "file"), "");
        WindowsEntryReader.ReadListedName(Path.Combine(_root, "file")).Should().Be("file", "this is the control");

        var act = () => WindowsEntryReader.ReadListedName(Path.Combine(_root, name));

        act.Should().Throw<IOException>("another entry's name says nothing about this one");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetShortPathNameW(string path, StringBuilder buffer, uint length);
}
