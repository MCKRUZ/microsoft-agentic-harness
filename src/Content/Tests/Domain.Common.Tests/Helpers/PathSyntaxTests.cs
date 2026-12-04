using Domain.Common.Helpers;
using FluentAssertions;
using Xunit;

namespace Domain.Common.Tests.Helpers;

/// <summary>Pins the path rules that must be answered from text alone.</summary>
public sealed class PathSyntaxTests
{
    [Theory]
    [InlineData(@"\\host\share", true, false, false)]
    [InlineData("//host/share", true, false, false)]
    [InlineData(@"\/host\share", true, false, false)]
    [InlineData(@"\\", true, false, false)]
    [InlineData(@"\\.host\share", true, false, false)]
    [InlineData(@"\\?\C:\x", false, true, false)]
    [InlineData("//?/C:/x", false, true, false)]
    [InlineData(@"\\.\NUL", false, true, false)]
    [InlineData(@"\\?", false, true, false)]
    [InlineData(@"\??\C:\x", false, true, false)]
    [InlineData("C:", false, false, true)]
    [InlineData("C:x", false, false, true)]
    [InlineData(@"C:\x", false, false, false)]
    [InlineData("C:/x", false, false, false)]
    [InlineData(@"\x", false, false, false)]
    [InlineData("x", false, false, false)]
    [InlineData("", false, false, false)]
    public void Classification_PathForm_MatchesWindowsMeaning(
        string path, bool network, bool device, bool driveRelative)
    {
        var windows = OperatingSystem.IsWindows();

        (PathSyntax.IsNetwork(path), PathSyntax.IsDevice(path), PathSyntax.IsDriveRelative(path))
            .Should().Be((network && windows, device && windows, driveRelative && windows));
    }

    [Theory]
    [InlineData(@"C:\a \", true)]
    [InlineData(@"C:\a.\b", true)]
    [InlineData(@"C:\a \b", true)]
    [InlineData(@"C:\ a\.b\c d", false)]
    [InlineData(@"C:\", false)]
    [InlineData("", false)]
    public void HasAmbiguousName_TrailingSpaceOrDot_IsTrueOnlyOnWindows(string path, bool expected)
    {
        PathSyntax.HasAmbiguousName(path).Should().Be(expected && OperatingSystem.IsWindows());
    }

    [Fact]
    public void GetFullPathWithoutLookup_ExistingShortName_IsNotExpanded()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // The stand-in keeps short names as text, whether or not this volume creates them.
        PathSyntax.GetFullPathWithoutLookup(@"C:/PROGRA~1\.\x\..\y~").Should().Be(@"C:\PROGRA~1\y~");
    }

    [Fact]
    public void GetFullPathWithoutLookup_ReservedCharacterWithTilde_IsRejected()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var act = () => PathSyntax.GetFullPathWithoutLookup(@"C:\a~" + (char)0xE07E);

        act.Should().Throw<ArgumentException>("swapping it back would change the name");
    }

    [Theory]
    [InlineData(@"PROGRA~1\.\x\..\y~", @"C:\", @"C:\PROGRA~1\y~")]
    [InlineData("y", @"C:\PROGRA~1", @"C:\PROGRA~1\y")]
    [InlineData(@"\PROGRA~1", @"C:\base", @"C:\PROGRA~1")]
    [InlineData("C:PROGRA~1", @"C:\", @"C:\PROGRA~1")]
    [InlineData(@"..\x", @"C:\base\y", @"C:\base\x")]
    public void GetFullPathWithoutLookup_WithBasePath_ExpandsNoShortName(
        string path, string basePath, string expected)
    {
        if (!OperatingSystem.IsWindows())
            return;

        PathSyntax.GetFullPathWithoutLookup(path, basePath).Should().Be(expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GetFullPathWithoutLookup_WithBasePathAndReservedCharacter_IsRejected(bool inBasePath)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var reserved = "a" + (char)0xE07E;
        var act = () => inBasePath
            ? PathSyntax.GetFullPathWithoutLookup("x~", @"C:\" + reserved)
            : PathSyntax.GetFullPathWithoutLookup(reserved, @"C:\x~");

        act.Should().Throw<ArgumentException>("swapping it back would change the name");
    }

    [Fact]
    public void TrimSeparatorsAndRestoreRoot_DriveRoot_NeverBecomesTheCurrentDirectory()
    {
        var root = Path.GetPathRoot(Directory.GetCurrentDirectory())!;

        PathSyntax.RestoreRoot(PathSyntax.TrimSeparators(root)).Should().Be(root);
    }

    [Fact]
    public void RestoreRoot_OrdinaryPath_IsUnchanged()
    {
        PathSyntax.RestoreRoot("folder").Should().Be("folder");
    }

    [Theory]
    [InlineData(@"C:\", true)]
    [InlineData(@"C:\root\x.txt", true)]
    [InlineData(@"C:\root\NAMEOF~1", true)]
    [InlineData(@"\\host\share", true)]
    [InlineData("", false)]
    [InlineData("C:", false)]
    [InlineData("relative", false)]
    [InlineData(@"C:\root\", true)]
    [InlineData(@"C:\root\..\x", false)]
    [InlineData(@"C:\root/x", false)]
    [InlineData(@"C:\root\x ", false)]
    [InlineData(@"C:\root.\x", false)]
    [InlineData(@"C:\root\NUL", false)]
    [InlineData(@"C:\root\x:stream", false)]
    [InlineData(@"C:\root::$INDEX_ALLOCATION\x", false)]
    [InlineData(@"\\?\C:\root", false)]
    [InlineData("C:\\root\\\ue07e", true)]
    [InlineData("C:\\root\\\ue07e~1", false)]
    public void IsExact_OnWindows_IsTrueOnlyForAPathUsedAsWritten(string path, bool expected)
    {
        if (!OperatingSystem.IsWindows())
            return;

        PathSyntax.IsExact(path).Should().Be(expected);
    }

    [Theory]
    [InlineData("C:", true)]
    [InlineData(@"C:\root", true)]
    [InlineData("", false)]
    [InlineData(@"C:\root ", false)]
    public void IsExactTrimmed_OnWindows_AcceptsADriveRootWithoutItsSeparator(string path, bool expected)
    {
        if (!OperatingSystem.IsWindows())
            return;

        PathSyntax.IsExactTrimmed(path).Should().Be(expected);
    }

    [Theory]
    [InlineData(@"\\?\C:\work", @"C:\work")]
    [InlineData(@"\??\C:\work", @"C:\work")]
    [InlineData(@"\\?\unc\host\share", @"\\host\share")]
    [InlineData(@"\\?\Volume{0}\work", @"\\?\Volume{0}\work")]
    [InlineData(@"\\.\C:\work", @"\\.\C:\work")]
    [InlineData(@"\\?\C:", @"\\?\C:")]
    [InlineData(@"C:\work", @"C:\work")]
    public void RemoveExtendedPrefix_OnWindows_RewritesOnlyDriveAndNetworkForms(string path, string expected)
    {
        if (!OperatingSystem.IsWindows())
            return;

        PathSyntax.RemoveExtendedPrefix(path).Should().Be(expected);
    }

    [Theory]
    [InlineData(@"C:\work\", @"C:\work")]
    [InlineData(@"C:\work ", @"C:\work")]
    [InlineData(@"C:\a\..\work", @"C:\work")]
    [InlineData(@"C:\", "C:")]
    [InlineData(@"\\?\C:\work\", @"C:\work")]
    [InlineData(@"\\?\UNC\host\share\work", @"\\host\share\work")]
    [InlineData(@"C:\work \", null)]
    [InlineData(@"\\?\C:\work.", null)]
    [InlineData(@"\\?\C:\work ", null)]
    [InlineData(@"\\?\C:\a\..\work", null)]
    [InlineData(@"\\?\C:\", "C:")]
    [InlineData(@"C:\work::$INDEX_ALLOCATION", null)]
    [InlineData(@"\\?\Volume{0}\work", null)]
    [InlineData(@"\\.\C:\work", null)]
    [InlineData(@"\\", null)]
    [InlineData("NUL", null)]
    [InlineData("", null)]
    [InlineData("C:\\wo\0rk", null)]
    public void ConfiguredPath_OnWindows_HasOneReadingOrIsNotUsable(string path, string? expected)
    {
        if (!OperatingSystem.IsWindows())
            return;

        ConfiguredPath.TryNormalize(path, out var normalized).Should().Be(expected is not null);
        normalized.Should().Be(expected);
    }
}
