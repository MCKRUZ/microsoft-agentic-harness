using FluentAssertions;
using Infrastructure.AI.Tools;
using Xunit;

namespace Infrastructure.AI.Tests.Tools;

/// <summary>
/// Pins where startup may create an allowed root's directory: only at a location that is already
/// known, so creating it cannot contact a place nobody listed.
/// </summary>
public sealed class SandboxRootDirectoriesTests
{
    private const string Work = @"C:\sandbox\work";
    private const string Link = @"C:\sandbox\link";

    private readonly RecordingProbe _probe = new();

    [SkippableTheory]
    [InlineData(Work, Work)]
    [InlineData(@"\\named\share\work", @"\\named\share\work")]
    [InlineData(@"\\?\C:\sandbox\work", Work)]
    [InlineData(@"D:\", @"D:\")]
    public void TryLocate_RootWhoseLocationIsKnown_ReturnsThatLocation(string setting, string expected)
    {
        RequireWindows();

        Locate(setting, setting).Should().Be(expected);
    }

    [SkippableFact]
    public void TryLocate_RootThatDoesNotExistYet_ReturnsWhereToCreateIt()
    {
        RequireWindows();
        _probe.Missing.Add(Work);

        Locate(Work, Work).Should().Be(Work);
    }

    [SkippableFact]
    public void TryLocate_LinkToAListedLocation_ReturnsTheLocationItLeadsTo()
    {
        RequireWindows();
        _probe.Links[Link] = @"\\named\share";

        Locate(Link, Link, @"\\named\share").Should().Be(@"\\named\share");
    }

    [SkippableTheory]
    [InlineData(Link)]
    [InlineData(Link + @"\NAMEOF~1")]
    public void TryLocate_LinkToAnUnlistedLocation_ReturnsNothingAndNeverAsksAboutIt(string setting)
    {
        RequireWindows();
        _probe.Links[Link] = @"\\blocked\share";

        var location = Locate(setting, setting);

        (location, _probe.Asked.Any(asked => asked.Contains("blocked"))).Should().Be((null, false));
    }

    [SkippableFact]
    public void TryLocate_BehindADirectoryThatCannotBeInspected_ReturnsNothingAndAsksNothingBelowIt()
    {
        RequireWindows();
        _probe.Unreadable.Add(Work);

        var location = Locate(Work + @"\below", Work + @"\below");

        (location, _probe.Asked.Any(asked => asked.Contains("below"))).Should().Be((null, false));
    }

    [SkippableFact]
    public void TryLocate_NotAUsablePath_Throws()
    {
        RequireWindows();

        var act = () => Locate(@"\\.\C:\sandbox\work", @"\\.\C:\sandbox\work");

        act.Should().Throw<InvalidOperationException>("a root that can never work must not be hidden");
    }

    private static void RequireWindows() =>
        Skip.IfNot(OperatingSystem.IsWindows(), "The fake disk uses Windows paths.");

    private string? Locate(string setting, params string[] allowed) =>
        new SandboxRootDirectories(allowed, _probe).TryLocate(setting, out var location) ? location : null;
}
