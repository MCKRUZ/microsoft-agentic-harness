using FluentAssertions;
using Infrastructure.AI.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Infrastructure.AI.Tests.Tools;

/// <summary>
/// Proves that nothing below an entry the process may not inspect is ever asked about. The entry
/// could be a link, and Windows would follow it to answer.
/// </summary>
/// <remarks>Every path question goes to <see cref="RecordingProbe"/>, never to a disk or network.</remarks>
public sealed class SandboxPathUnreadableTests
{
    [SkippableTheory]
    [InlineData("root", @"C:\locked", null)]
    [InlineData("root", @"C:\locked", @"D:\data")]
    [InlineData("root", @"\\trusted\share\locked", null)]
    [InlineData("protected", @"C:\locked", null)]
    [InlineData("protected", @"C:\locked", @"D:\data")]
    [InlineData("protected", @"\\trusted\share\locked", null)]
    [InlineData("denied", @"C:\locked", null)]
    [InlineData("denied", @"C:\locked", @"D:\data")]
    [InlineData("denied", @"\\trusted\share\locked", null)]
    [InlineData("profile", @"C:\locked", null)]
    [InlineData("profile", @"C:\locked", @"D:\data")]
    [InlineData("profile", @"\\trusted\share\locked", null)]
    [InlineData("request", @"C:\locked", null)]
    [InlineData("request", @"C:\locked", @"D:\data")]
    public void AnyPath_BelowAnEntryThatCannotBeInspected_IsRefusedWithoutAskingBelowIt(
        string use, string locked, string? target)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Unreadable.Add(locked);
        if (target is not null)
            probe.Links[locked] = target;

        IsResolved(use, locked + @"\work", probe).Should().BeFalse("the entry could be a link to anywhere");
        probe.Asked.Should().Contain("attributes " + locked, "the walk must have reached it");
        probe.Asked.Should().NotContain(asked => asked.Contains(locked + '\\'));

        probe.Unreadable.Clear();
        IsResolved(use, locked + @"\work", probe).Should().BeTrue("this is the control");
    }

    [SkippableTheory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void Roots_UnreadableLinkInsideARootThatCannotBeLocated_IsNeverCrossed(bool located, bool reversed)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\tenants"] = @"D:\t";
        if (!located)
            probe.Unreadable.Add(@"C:\tenants");
        probe.Links[@"D:\t\work\out"] = @"\\blocked\share";
        probe.Unreadable.Add(@"D:\t\work\out");
        string[] roots = [@"C:\tenants\work", @"D:\t\work\out\deep"];

        _ = new SandboxPathCanonicalizer(reversed ? roots.Reverse() : roots, probe);

        probe.Asked.Should().NotContain(asked => asked.Contains(@"\out\deep") || asked.Contains("blocked"));
    }

    [SkippableTheory]
    [InlineData(@"C:\tenants\work", @"C:\tenants", "unreadable", false)]
    [InlineData(@"C:\tenants\work", @"C:\tenants", "unreadable", true)]
    [InlineData(@"C:\tenants\work", @"C:\tenants", "offline", false)]
    [InlineData(@"C:\tenants\work", @"C:\tenants", "offline", true)]
    [InlineData(@"\\trusted\share\work", @"\\trusted\share\work", "offline", false)]
    [InlineData(@"\\trusted\share\work", @"\\trusted\share\work", "offline", true)]
    [InlineData(@"Z:\work", @"Z:\work", "absent drive", false)]
    [InlineData(@"Z:\work", @"Z:\work", "absent drive", true)]
    [InlineData(@"C:\via-e\work", @"E:\t", "absent drive", false)]
    [InlineData(@"C:\via-e\work", @"E:\t", "absent drive", true)]
    public void Roots_LinkInsideARootThatCannotBeLocated_IsNeverFollowed(
        string outer, string unknown, string state, bool reversed)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        const string Inner = @"D:\t\work\out\deep";
        var probe = new RecordingProbe();
        probe.Drives['E'] = @"\Device\HarddiskVolume5";
        probe.Links[@"C:\tenants"] = @"D:\t";
        probe.Links[@"C:\via-e"] = @"E:\t";
        probe.Links[@"E:\t"] = @"D:\t";
        probe.Links[@"Z:\work"] = @"D:\t\work";
        probe.Links[@"\\trusted\share\work"] = @"D:\t\work";
        probe.Links[@"D:\t\work\out"] = @"\\second\share";
        string[] roots = reversed ? [Inner, outer] : [outer, Inner];
        SandboxRoot FindInner(params string[] settings) =>
            new SandboxPathCanonicalizer(settings, probe).Roots.Single(root => root.Setting == Inner);

        FindInner(roots).Location.Should().BeNull("the outer root is located, and the link is inside it");
        if (state == "absent drive")
            probe.Drives.Remove(unknown[0]);
        (state switch { "unreadable" => probe.Unreadable, "offline" => probe.Offline, _ => probe.Missing }).Add(unknown);

        FindInner(roots).Location.Should().BeNull("a tool working in the outer root could have made the link");
        probe.Asked.Should().NotContain(asked => asked.Contains("second"));

        FindInner([.. roots, @"\\second\share"]).Location.Should().Be(
            @"\\second\share\deep", "the control must show that naming the place works");
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Canonicalize_UnreadableLinkInsideARootUnavailableAtStartup_IsNeverCrossed(bool unavailable)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\alias"] = @"D:\ws";
        if (unavailable)
            probe.Offline.Add(@"D:\ws");
        var sut = new SandboxPathCanonicalizer([@"C:\alias"], probe);
        probe.Offline.Clear();
        probe.Links[@"D:\ws\a"] = @"\\blocked\share";
        probe.Unreadable.Add(@"D:\ws\a");

        sut.Canonicalize(@"D:\ws\a\secret").Should().BeNull();

        probe.Asked.Should().Contain(@"attributes D:\ws\a", "the walk must have reached the link");
        probe.Asked.Should().NotContain(asked => asked.Contains("secret"));
    }

    [SkippableTheory]
    [InlineData("request")]
    [InlineData("denied")]
    [InlineData("profile")]
    [InlineData("protected")]
    [InlineData("root")]
    public void AnyPath_ToolLinkToAnUnreadableLink_NeverCrossesIt(string use)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\ws\private"] = @"C:\ops\nas";
        probe.Links[@"C:\ops\nas"] = @"\\blocked\share";
        probe.Unreadable.Add(@"C:\ops\nas");

        IsResolved(use, @"C:\ws\private\keys", probe).Should().BeFalse();

        probe.Asked.Should().Contain(@"attributes C:\ops\nas", "the walk must have reached the link");
        probe.Asked.Should().NotContain(asked => asked.Contains(@"C:\ops\nas\") || asked.Contains("blocked"));
    }

    [SkippableFact]
    public void Guard_ProtectedPathBelowALinkThatCannotBeInspected_StopsStartup()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\apps"] = @"D:\apps";
        probe.Unreadable.Add(@"C:\apps");
        var create = () => new SandboxedPathGuard(
            NullLogger.Instance, [@"D:\apps\host"], [@"C:\apps\host\state"], probe);

        create.Should().Throw<ArgumentException>("the real location would be left open")
            .WithMessage("*Read attributes*");

        probe.Unreadable.Clear();
        var guard = create();
        guard.IsPathAllowed(@"D:\apps\host\work").Should().BeTrue("this is the control");
        guard.IsPathAllowed(@"D:\apps\host\state\db").Should().BeFalse();
    }

    [SkippableFact]
    public void Guard_RootBelowALinkThatCannotBeInspected_AllowsNothingInItAndLeavesOthersWorking()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\tenants"] = @"D:\t";
        probe.Unreadable.Add(@"C:\tenants");
        SandboxedPathGuard Create() => new(
            NullLogger.Instance, [@"C:\tenants\work", @"C:\ws"], [@"D:\t\work\state"], probe);

        var guard = Create();
        guard.IsPathAllowed(@"C:\tenants\work\x.txt").Should().BeFalse();
        guard.IsPathAllowed(@"D:\t\work\x.txt").Should().BeFalse("nobody knows that the root is there");
        guard.IsPathAllowed(@"C:\ws\x.txt").Should().BeTrue("one unusable root must not stop the others");

        probe.Unreadable.Clear();
        var control = Create();
        control.IsPathAllowed(@"C:\tenants\work\x.txt").Should().BeTrue("this is the control");
        control.IsPathAllowed(@"D:\t\work\x.txt").Should().BeTrue();
        control.IsPathAllowed(@"C:\tenants\work\state\db").Should().BeFalse();
    }

    [SkippableTheory]
    [InlineData(null, true)]
    [InlineData(@"D:\t", false)]
    public void Guard_AccessGrantedAfterStartup_IsEnoughOnlyWhenTheEntryIsNotALink(string? target, bool works)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Unreadable.Add(@"C:\tenants");
        if (target is not null)
            probe.Links[@"C:\tenants"] = target;
        var guard = new SandboxedPathGuard(NullLogger.Instance, [@"C:\tenants\work"], null, probe);

        guard.IsPathAllowed(@"C:\tenants\work\x").Should().BeFalse("this is the control");
        probe.Unreadable.Clear();

        guard.IsPathAllowed(@"C:\tenants\work\x").Should().Be(works, "a new location needs a restart");
    }

    [SkippableFact]
    public void ResolveRequest_ParentOfARootLockedAfterStartup_IsNeverCrossed()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        var sut = new SandboxPathCanonicalizer([@"C:\tenants\work"], probe);

        sut.ResolveRequest(@"C:\tenants\work\x").Should().Be(@"C:\tenants\work\x", "this is the control");
        probe.Links[@"C:\tenants"] = @"\\blocked\share";
        probe.Unreadable.Add(@"C:\tenants");
        probe.Asked.Clear();

        sut.ResolveRequest(@"C:\tenants\work\x").Should().BeNull("it could have been replaced by a link");
        probe.Asked.Should().Equal(@"attributes C:\tenants");
    }

    [SkippableFact]
    public void Canonicalize_UnreadableEntryInsideARoot_NeverAsksWindowsToCrossIt()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Unreadable.Add(@"C:\ws\out");
        var sut = new SandboxPathCanonicalizer([@"C:\ws"], probe);

        sut.Canonicalize(@"C:\ws\out\deep").Should().BeNull("a tool could have made it a link");

        probe.Asked.Should().Contain(@"attributes C:\ws\out", "this is the control");
        probe.Asked.Should().NotContain(asked => asked.Contains("deep"));
    }

    [SkippableTheory]
    [InlineData(@"C:\alias", @"C:\ws\out\deep")]
    [InlineData(@"C:\ws\out\deep", @"C:\alias")]
    public void Roots_UnreadableEntryInsideARootListedByAnotherName_IsNeverCrossed(string first, string second)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\alias"] = @"C:\ws";
        probe.Unreadable.Add(@"C:\ws\out");

        var roots = new SandboxPathCanonicalizer([first, second], probe).Roots;

        roots.Single(root => root.Setting == @"C:\alias").Location.Should().Be(@"C:\ws", "this is the control");
        probe.Asked.Should().NotContain(asked => asked.Contains("deep"));
    }

    [SkippableFact]
    public void ResolveAndValidate_UnreadableEntry_GivesTheSameMessageAsAPathOutsideTheRoots()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Unreadable.Add(@"C:\ws\out");
        var guard = new SandboxedPathGuard(NullLogger.Instance, [@"C:\ws"], probe: probe);

        var unreadable = Record.Exception(() => guard.ResolveAndValidate(@"C:\ws\out\deep"));
        var outside = Record.Exception(() => guard.ResolveAndValidate(@"C:\elsewhere"));

        unreadable.Should().BeAssignableTo<UnauthorizedAccessException>()
            .Which.Message.Should().Be(outside?.Message, "the message must not reveal what exists");
    }

    private static bool IsResolved(string use, string path, RecordingProbe probe)
    {
        switch (use)
        {
            case "root":
                return new SandboxPathCanonicalizer([path, @"C:\ws"], probe).Roots[0].IsResolved;

            case "protected":
                var create = () => new SandboxedPathGuard(NullLogger.Instance, [@"C:\ws"], [path], probe);
                try
                {
                    create();
                    return true;
                }
                catch (ArgumentException)
                {
                    return false;
                }

            case "denied":
                return new FileSystemPathCanonicalizer([@"C:\ws"], probe).Canonicalize(path) is not null;

            case "profile":
                return new FileSystemPathCanonicalizer([@"C:\ws"], probe)
                    .CanonicalizeRequest(path, [path]) is not null;

            case "request":
                return new FileSystemPathCanonicalizer([@"C:\ws"], probe)
                    .CanonicalizeRequest(path, []) is not null;

            default:
                throw new ArgumentOutOfRangeException(nameof(use));
        }
    }
}
