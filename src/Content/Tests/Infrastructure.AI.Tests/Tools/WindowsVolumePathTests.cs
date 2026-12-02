using FluentAssertions;
using Infrastructure.AI.Tools;
using Xunit;

namespace Infrastructure.AI.Tests.Tools;

/// <summary>
/// Proves that a target naming a disk by its id always becomes the same path for the same folder.
/// </summary>
/// <remarks>
/// The list of mounted disks is made up, because mounting one needs special rights.
/// <see cref="SandboxPathReinterpretationTests"/> follows a real link of this kind.
/// </remarks>
public sealed class WindowsVolumePathTests
{
    private const string Id = "{0a1b2c3d-0000-0000-0000-100000000000}";
    private const string Target = @"\??\Volume" + Id + @"\";

    [SkippableTheory]
    [InlineData(Target + "x", @"C:\link", @"D:\x", @"C:\mounts\data\", @"D:\")]
    [InlineData(Target, @"C:\link", @"D:\", @"D:\", @"C:\mounts\data\")]
    [InlineData(Target + "x", @"C:\link", @"C:\mounts\data\x", @"C:\mounts\data\")]
    [InlineData(Target, @"C:\link", @"C:\mounts\data\", @"C:\mounts\data\")]
    [InlineData(Target, @"c:\Mounts\data", null, @"C:\mounts\data\")]
    [InlineData(Target, @"C:\mounts\data", @"D:\", @"C:\mounts\data\", @"D:\")]
    [InlineData(Target, @"C:\mounts\b", @"C:\mounts\a\", @"C:\mounts\b\", @"C:\mounts\a\")]
    [InlineData(Target, @"C:\mounts\a", null, @"C:\mounts\b\", @"C:\mounts\a\")]
    [InlineData(Target + "x", @"C:\mounts\data", @"C:\mounts\data\x", @"C:\mounts\data\")]
    public void Translate_VolumeId_UsesOnePathForEachVolume(
        string target, string linkPath, string? expected, params string[] mountPaths)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has volume ids.");
        var asked = new List<string>();

        var result = WindowsVolumePath.Translate(target, linkPath, volume =>
        {
            asked.Add(volume);
            return mountPaths;
        });

        result.Should().Be(expected);
        asked.Should().Equal(@"\\?\Volume" + Id + @"\");
    }

    [SkippableFact]
    public void Translate_VolumeNotMounted_ThrowsAnErrorThatMayClear()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has volume ids.");

        var act = () => WindowsVolumePath.Translate(Target + "x", @"C:\link", _ => []);

        act.Should().ThrowExactly<IOException>("the volume may be mounted again, unlike an unsupported target");
    }

    [SkippableTheory]
    [InlineData(Target + "x ", @"D:\")]
    [InlineData(Target + @"a\..\x", @"D:\")]
    [InlineData(Target + @"\x", @"D:\")]
    [InlineData(Target + "x::$INDEX_ALLOCATION", @"D:\")]
    [InlineData(Target + "x", @"C:\mounts \data\")]
    public void Translate_PathNotExact_Throws(string target, params string[] mountPaths)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has volume ids.");

        var act = () => WindowsVolumePath.Translate(target, @"C:\link", _ => mountPaths);

        act.Should().Throw<UnsupportedLinkTargetException>();
        WindowsVolumePath.Translate(Target + "x", @"C:\link", _ => [@"D:\"]).Should().Be(
            @"D:\x", "this is the control");
    }

    [Theory]
    [InlineData(@"C:\target")]
    [InlineData(@"sub\target")]
    [InlineData(@"\??\Volume{0}\target")]
    [InlineData(@"\??\Volume{0a1b2c3d-0000-0000-0000-10000000000g}\x")]
    [InlineData(@"\??\Volume" + Id)]
    [InlineData(@"\??\Volume" + Id + "x")]
    [InlineData(@"\\?\Volume" + Id + @"\x")]
    public void Translate_AnythingElse_IsUnchangedWithoutAsking(string target)
    {
        WindowsVolumePath.HasVolumeId(target).Should().BeFalse();
        WindowsVolumePath.Translate(
            target, @"C:\link", _ => throw new InvalidOperationException("Must not ask.")).Should().Be(target);
        WindowsVolumePath.HasVolumeId(Target).Should().BeTrue("this is the control");
    }
}
