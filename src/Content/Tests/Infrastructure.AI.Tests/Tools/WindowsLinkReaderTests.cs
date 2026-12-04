using System.Buffers.Binary;
using System.Text;
using FluentAssertions;
using Infrastructure.AI.Tools;
using Xunit;

namespace Infrastructure.AI.Tests.Tools;

/// <summary>
/// Proves that a link target is returned only when Windows and the sandbox must read it the same way.
/// </summary>
/// <remarks>
/// The data is built in memory, because several of these forms cannot be created without special
/// rights or a network share. The last test checks the layout against a link Windows made.
/// </remarks>
public sealed class WindowsLinkReaderTests
{
    private const uint SymbolicLink = 0xA000000C;
    private const uint Junction = 0xA0000003;
    private const uint Relative = 1;

    // WindowsVolumePath rewrites this form, because only it can ask where the disk is mounted.
    private const string VolumeTarget = @"\??\Volume{0a1b2c3d-0000-0000-0000-100000000000}\target";

    [SkippableTheory]
    [InlineData(SymbolicLink, 0, @"\??\C:\target", @"C:\target")]
    [InlineData(Junction, 0, @"\??\C:\target", @"C:\target")]
    [InlineData(Junction, 0, @"\??\C:\target\", @"C:\target\")]
    [InlineData(Junction, 0, @"\??\C:\", @"C:\")]
    [InlineData(SymbolicLink, 0, @"\??\UNC\trusted\share", @"\\trusted\share")]
    [InlineData(SymbolicLink, 0, @"\??\unc\trusted\share\x", @"\\trusted\share\x")]
    [InlineData(Junction, 0, VolumeTarget, VolumeTarget)]
    [InlineData(SymbolicLink, 0, VolumeTarget, VolumeTarget)]
    [InlineData(SymbolicLink, Relative, @"sub\target", @"sub\target")]
    [InlineData(SymbolicLink, Relative, @"..\.\target\", @"..\.\target\")]
    [InlineData(SymbolicLink, Relative, @"\target", @"\target")]
    public void ParseTarget_TargetWithOneMeaning_IsReturned(uint tag, uint flags, string stored, string expected)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "These are Windows link formats.");

        WindowsLinkReader.ParseTarget(Build(tag, flags, stored), isOnNetwork: false).Should().Be(expected);
    }

    [SkippableTheory]
    [InlineData(Junction, 0, @"\??\Volume{0}\target")]
    [InlineData(Junction, 0, VolumeTarget + "/x")]
    [InlineData(SymbolicLink, Relative, VolumeTarget)]
    [InlineData(SymbolicLink, 0, @"\??\Volume{0}\target")]
    [InlineData(SymbolicLink, 0, @"\??\GLOBALROOT\Device\HarddiskVolume3\target")]
    [InlineData(SymbolicLink, 0, @"\Device\HarddiskVolume3\target")]
    [InlineData(Junction, 0, @"C:\target")]
    [InlineData(Junction, 0, @"abcdC:\target")]
    [InlineData(SymbolicLink, 0, @"\\?\C:\target")]
    [InlineData(SymbolicLink, 0, @"\??\C:")]
    [InlineData(SymbolicLink, 0, @"\??\C:target")]
    [InlineData(SymbolicLink, 0, @"\??\UNC\?\C:\target")]
    [InlineData(SymbolicLink, 0, @"\??\C:\target ")]
    [InlineData(SymbolicLink, 0, @"\??\C:\target.\x")]
    [InlineData(SymbolicLink, 0, @"\??\C:\a\..\target")]
    [InlineData(SymbolicLink, 0, @"\??\C:\a/target")]
    [InlineData(SymbolicLink, 0, @"\??\C:\target::$INDEX_ALLOCATION")]
    [InlineData(SymbolicLink, 0, "")]
    [InlineData(SymbolicLink, Relative, "")]
    [InlineData(SymbolicLink, Relative, @"C:\target")]
    [InlineData(SymbolicLink, Relative, @"\\blocked\share")]
    [InlineData(SymbolicLink, Relative, @"\??\C:\target:x")]
    [InlineData(SymbolicLink, Relative, "target::$INDEX_ALLOCATION")]
    [InlineData(SymbolicLink, Relative, "sub/target")]
    [InlineData(SymbolicLink, Relative, "target ")]
    [InlineData(SymbolicLink, Relative, @"target.\x")]
    [InlineData(0xA000001D, 0, "other kind of link")]
    public void ParseTarget_TargetThatCouldBeReadTwoWays_Throws(uint tag, uint flags, string stored)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "These are Windows link formats.");

        var act = () => WindowsLinkReader.ParseTarget(Build(tag, flags, stored), isOnNetwork: false);

        act.Should().Throw<UnsupportedLinkTargetException>();
    }

    [SkippableFact]
    public void ParseTarget_OnAnotherMachine_FollowsSymbolicLinksButNotJunctions()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "These are Windows link formats.");
        const string stored = @"\??\C:\target";

        var junction = () => WindowsLinkReader.ParseTarget(Build(Junction, 0, stored), isOnNetwork: true);

        junction.Should().Throw<UnsupportedLinkTargetException>("the server follows it, to its own C: drive");
        WindowsLinkReader.ParseTarget(Build(SymbolicLink, 0, stored), isOnNetwork: true).Should().Be(@"C:\target");
    }

    [Fact]
    public void ParseTarget_CloudOrCompressedFile_IsNotALink()
    {
        const uint cloudFile = 0x9000001A;

        WindowsLinkReader.ParseTarget(Build(cloudFile, 0, "anything"), isOnNetwork: false).Should().BeNull();
    }

    [SkippableFact]
    public void ParseTarget_DataCutShortAnywhere_Throws()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "These are Windows link formats.");
        foreach (var tag in new[] { SymbolicLink, Junction })
        {
            var data = Build(tag, 0, @"\??\C:\target");
            for (var length = 0; length < data.Length; length++)
            {
                var act = () => WindowsLinkReader.ParseTarget(data.AsSpan(0, length), isOnNetwork: false);

                act.Should().Throw<IOException>("{0} of {1} bytes do not hold the whole target", length, data.Length);
            }
        }
    }

    [SkippableFact]
    public void ReadTarget_RealLinkAndRealDirectory_AreToldApart()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "These are Windows link formats.");
        var scope = Path.Combine(Path.GetTempPath(), $"fss-link-{Guid.NewGuid():N}");
        var target = Directory.CreateDirectory(Path.Combine(scope, "target")).FullName;
        var link = Path.Combine(scope, "link");
        try
        {
            SandboxLinkFactory.CreateDirectoryLink(link, target);

            WindowsLinkReader.ReadTarget(link)!.TrimEnd('\\').Should().BeEquivalentTo(target);
            WindowsLinkReader.ReadTarget(target).Should().BeNull();
            var missing = () => WindowsLinkReader.ReadTarget(Path.Combine(scope, "missing"));
            missing.Should().Throw<IOException>();
        }
        finally
        {
            if (Directory.Exists(link))
                Directory.Delete(link, recursive: false);
            Directory.Delete(scope, recursive: true);
        }
    }

    private static byte[] Build(uint tag, uint flags, string target)
    {
        // Windows stores a display name too. It comes first here, so the offset has to be used.
        var shown = Encoding.Unicode.GetBytes("shown");
        var stored = Encoding.Unicode.GetBytes(target);
        var textStart = tag == SymbolicLink ? 20 : 16;
        var data = new byte[textStart + shown.Length + stored.Length];

        BinaryPrimitives.WriteUInt32LittleEndian(data, tag);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), (ushort)(data.Length - 8));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(8), (ushort)shown.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), (ushort)stored.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), (ushort)shown.Length);
        if (tag == SymbolicLink)
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), flags);

        shown.CopyTo(data, textStart);
        stored.CopyTo(data, textStart + shown.Length);
        return data;
    }
}
