using FluentAssertions;
using Infrastructure.AI.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Infrastructure.AI.Tests.Tools;

/// <summary>
/// Proves which question <see cref="SandboxedPathGuard.IsDrivePresent"/> asks, and how it reads the
/// answer. The disk is fake, so no test looks for a real drive or contacts a host.
/// </summary>
public sealed class SandboxedPathGuardDriveTests
{
    private readonly RecordingProbe _disk = new();

    [SkippableFact]
    public void IsDrivePresent_DriveIsThere_AsksOnlyAboutTheDrive()
    {
        var isPresent = Guard().IsDrivePresent(@"E:\skills\x", out _);

        isPresent.Should().BeTrue();
        _disk.Asked.Should().Equal(@"attributes E:\");
    }

    [SkippableFact]
    public void IsDrivePresent_DriveIsMissing_ReturnsFalse()
    {
        var guard = Guard();
        _disk.Missing.Add(@"E:\");

        guard.IsDrivePresent(@"E:\skills\x", out _).Should().BeFalse();
    }

    [SkippableFact]
    public void IsDrivePresent_DriveCannotBeReached_ReturnsFalse()
    {
        var guard = Guard();
        _disk.Offline.Add(@"E:\");

        guard.IsDrivePresent(@"E:\skills\x", out _).Should().BeFalse();
    }

    [SkippableFact]
    public void IsDrivePresent_DriveMayNotBeRead_ReturnsTrue()
    {
        var guard = Guard();
        _disk.Unreadable.Add(@"E:\");

        guard.IsDrivePresent(@"E:\skills\x", out _).Should().BeTrue(
            "a refusal to read the drive shows that it is there, and deleted content must still be removed");
    }

    [SkippableFact]
    public void IsDrivePresent_FolderOnAShare_AsksNothing()
    {
        var isPresent = Guard().IsDrivePresent(@"\\trusted\share\team\skills", out _);

        isPresent.Should().BeTrue();
        _disk.Asked.Should().BeEmpty("an operator may have named only part of the share");
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void IsDrivePresent_WholeShare_AsksAboutExactlyThatPath(bool isOffline)
    {
        var guard = Guard();
        if (isOffline)
            _disk.Offline.Add(@"\\trusted\share");

        var isPresent = guard.IsDrivePresent(@"\\trusted\share", out var error);

        (isPresent, error is not null).Should().Be((!isOffline, isOffline));
        _disk.Asked.Should().Equal(
            [@"attributes \\trusted\share"], "another spelling could make a share that is there look missing");
    }

    private SandboxedPathGuard Guard()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The fake disk uses Windows paths.");
        var guard = new SandboxedPathGuard(NullLogger.Instance, [@"C:\sandbox"], probe: _disk);
        _disk.Asked.Clear();
        return guard;
    }
}
