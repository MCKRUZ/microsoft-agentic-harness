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
        var isPresent = Guard().IsDrivePresent(@"E:\skills\x");

        isPresent.Should().BeTrue();
        _disk.Asked.Should().Equal(@"attributes E:\");
    }

    [SkippableFact]
    public void IsDrivePresent_DriveIsMissing_ReturnsFalse()
    {
        var guard = Guard();
        _disk.Missing.Add(@"E:\");

        guard.IsDrivePresent(@"E:\skills\x").Should().BeFalse();
    }

    [SkippableFact]
    public void IsDrivePresent_DriveCannotBeReached_ReturnsFalse()
    {
        var guard = Guard();
        _disk.Offline.Add(@"E:\");

        guard.IsDrivePresent(@"E:\skills\x").Should().BeFalse();
    }

    [SkippableFact]
    public void IsDrivePresent_DriveMayNotBeRead_ReturnsTrue()
    {
        var guard = Guard();
        _disk.Unreadable.Add(@"E:\");

        guard.IsDrivePresent(@"E:\skills\x").Should().BeTrue(
            "a refusal to read the drive shows that it is there, and deleted content must still be removed");
    }

    [SkippableFact]
    public void IsDrivePresent_NetworkPath_AsksNothing()
    {
        var isPresent = Guard().IsDrivePresent(@"\\trusted\share\team\skills");

        isPresent.Should().BeTrue();
        _disk.Asked.Should().BeEmpty("an operator may have named only part of the share");
    }

    private SandboxedPathGuard Guard()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The fake disk uses Windows paths.");
        var guard = new SandboxedPathGuard(NullLogger.Instance, [@"C:\sandbox"], probe: _disk);
        _disk.Asked.Clear();
        return guard;
    }
}
