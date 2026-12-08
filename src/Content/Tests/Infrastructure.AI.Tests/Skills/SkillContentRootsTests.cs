using FluentAssertions;
using Infrastructure.AI.Skills;
using Xunit;

namespace Infrastructure.AI.Tests.Skills;

/// <summary>Pins how a configured content path is made absolute.</summary>
public sealed class SkillContentRootsTests
{
    [SkippableFact]
    public void Resolve_RelativePathWithAShortName_DoesNotLookItUp()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has short names.");
        var drive = Path.GetPathRoot(AppContext.BaseDirectory)!;
        Skip.IfNot(Directory.Exists(drive + "PROGRA~1"), "This drive has no such short name.");
        var relative = Path.Join(Path.GetRelativePath(AppContext.BaseDirectory, drive), "PROGRA~1");

        SkillContentRoots.Resolve(relative).Should().Be(
            drive + "PROGRA~1", "looking a name up can contact a place nobody has checked yet");
    }
}
