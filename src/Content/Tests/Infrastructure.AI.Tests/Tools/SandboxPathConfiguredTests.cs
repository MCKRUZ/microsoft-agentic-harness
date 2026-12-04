using FluentAssertions;
using Infrastructure.AI.Tools;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests.Tools;

/// <summary>
/// Proves that a path an operator configured is either resolved to its real location or reported as
/// unresolved, and that its links cannot give a tool a place the operator did not choose.
/// </summary>
/// <remarks>Every path question goes to <see cref="RecordingProbe"/>, never to a disk or network.</remarks>
public sealed class SandboxPathConfiguredTests
{
    [SkippableFact]
    public void Canonicalize_LinkWhoseTargetIsUnavailable_IsNotReportedAsResolved()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\deny"] = @"\\old\share\hr";
        probe.Links[@"\\old\share\hr"] = @"\\trusted\share\hr";
        probe.Offline.Add(@"\\old\share\hr");
        var sut = new FileSystemPathCanonicalizer([@"\\trusted\share", @"\\old\share"], probe);

        sut.Canonicalize(@"C:\deny").Should().BeNull("a deny rule under its link's name would match nothing");
        probe.Offline.Clear();

        sut.Canonicalize(@"C:\deny").Should().Be(@"\\trusted\share\hr", "this is the control");
    }

    [SkippableFact]
    public void ResolveAndValidate_LinkedNetworkRootUnavailableAtStartup_WorksOnceItRecovers()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\link"] = @"\\trusted\share\work";
        probe.Offline.Add(@"\\trusted\share\work");
        var guard = new SandboxedPathGuard(
            NullLogger.Instance, [@"C:\link", @"\\trusted\share\work"], null, probe);
        var absolute = () => guard.ResolveAndValidate(@"C:\link\x.txt");
        var relative = () => guard.ResolveAndValidate("x.txt");

        absolute.Should().Throw<UnauthorizedAccessException>("the control must really be unavailable");
        var root = new SandboxPathCanonicalizer([@"C:\link", @"\\trusted\share\work"], probe).Roots[0];
        (root.Setting, root.Location, root.Status).Should().Be(
            (@"C:\link", @"\\trusted\share\work", SandboxPathStatus.Unreadable), "the link itself was already followed");
        root.Resolution.Steps.Should().Equal(@"C:\link", @"\\trusted\share\work");
        root.Resolution.StoppedAt.Should().Be(@"\\trusted\share\work");
        probe.Offline.Clear();

        absolute().Should().Be(@"\\trusted\share\work\x.txt");
        relative().Should().Be(@"\\trusted\share\work\x.txt");
    }

    [SkippableTheory]
    [InlineData(@"C:\ws\CONFID~1", @"C:\ws\confidential")]
    [InlineData(@"C:\ws\CONFID~1\pay.txt", @"C:\ws\confidential\pay.txt")]
    public void Resolve_ShortNameThatCannotBeExpanded_IsRefusedRatherThanKept(string path, string expanded)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has short names.");
        var probe = new RecordingProbe();
        probe.LongNames[@"C:\ws\CONFID~1"] = @"C:\ws\confidential";
        var guard = new SandboxedPathGuard(NullLogger.Instance, [@"C:\ws"], null, probe);
        var adapter = new FileSystemPathCanonicalizer([@"C:\ws"], probe);
        var act = () => guard.ResolveAndValidate(path);

        act().Should().Be(expanded, "the control must show that an expandable name works");
        probe.Unexpandable.Add(@"C:\ws\CONFID~1");

        act.Should().Throw<UnauthorizedAccessException>("the name may stand for a protected directory");
        adapter.CanonicalizeRequest(path, []).Should().BeNull();
        adapter.Canonicalize(path).Should().BeNull();
    }

    [SkippableTheory]
    [InlineData(@"C:\ws\out", @"\\blocked\share\x")]
    [InlineData(@"C:\ws\out", @"Z:\blocked")]
    [InlineData(@"C:\alias\out", @"\\blocked\share\x")]
    [InlineData(@"C:\WSNAME~1\out", @"\\blocked\share\x")]
    public void Adapter_LinkInsideARootOnAConfiguredPath_EarnsNoTrustAndMakesNoContact(string allowed, string target)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\ws\out"] = target;
        probe.Links[@"C:\alias"] = @"C:\ws";
        probe.LongNames[@"C:\WSNAME~1"] = @"C:\ws";
        var sut = new FileSystemPathCanonicalizer([@"C:\ws"], probe);

        sut.CanonicalizeRequest(@"C:\ws\readme.txt", [allowed]).Should().Be(@"C:\ws\readme.txt", "this is the control");
        sut.CanonicalizeRequest(@"C:\ws\out\a", [allowed]).Should().BeNull("a tool may have made this link");
        sut.Canonicalize(allowed).Should().BeNull();

        probe.Asked.Should().NotContain(asked => asked.Contains("blocked"));
    }

    [SkippableFact]
    public void Guard_LinkInsideARootOnAnotherRootOrProtectedPath_MakesNoContact()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\ws\out"] = @"\\blocked\share\x";

        // Listed inner root first, so the result cannot depend on the order.
        var guard = new SandboxedPathGuard(NullLogger.Instance, [@"C:\ws\out", @"C:\ws"], null, probe);
        var withProtected = () => new SandboxedPathGuard(NullLogger.Instance, [@"C:\ws"], [@"C:\ws\out"], probe);

        guard.IsPathAllowed(@"C:\ws\out\a").Should().BeFalse();
        guard.IsPathAllowed(@"\\blocked\share\x\a").Should().BeFalse();
        withProtected.Should().Throw<ArgumentException>("where the protected path leads is not known");
        guard.IsPathAllowed(@"C:\ws\readme.txt").Should().BeTrue("this is the control");
        probe.Asked.Should().NotContain(asked => asked.Contains("blocked"));
    }

    [SkippableTheory]
    [InlineData(@"C:\ws\out", @"C:\ws")]
    [InlineData(@"C:\ws", @"C:\ws\out")]
    [InlineData(@"C:\ws\out", @"C:\alias")]
    [InlineData(@"C:\alias", @"C:\ws\out")]
    [InlineData(@"C:\alias\out", @"C:\alias")]
    public void Roots_LinkInsideAnotherRoot_IsNotFollowedWhateverTheOrderOrSpelling(string first, string second)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\ws\out"] = @"\\blocked\share\x";
        probe.Links[@"C:\alias"] = @"C:\ws";

        var roots = new SandboxPathCanonicalizer([first, second], probe).Roots;
        var usable = roots.Where(root => root.Location is not null).ToList();

        usable.Should().ContainSingle("only the outer root is usable").Which.Location.Should().Be(@"C:\ws");
        probe.Asked.Should().NotContain(asked => asked.Contains("blocked"));
    }

    [SkippableTheory]
    [InlineData(@"C:\link", null, @"\\second\share")]
    [InlineData(@"C:\link", null, @"Z:\second")]
    [InlineData(@"C:\link", @"C:\next", @"\\second\share")]
    [InlineData(@"C:\link", @"C:\next", @"Z:\second")]
    [InlineData(@"C:\link", @"\\trusted\share\next", @"\\second\share")]
    [InlineData(@"C:\ws\link", null, @"\\second\share")]
    [InlineData(@"C:\ws\link", @"C:\next", @"\\second\share")]
    [InlineData(@"\\trusted\share\link", null, @"\\second\share")]
    [InlineData(@"\\trusted\share\link", @"C:\next", @"\\second\share")]
    public void Roots_LinkToAPlaceNobodyNamed_IsNeverFollowed(string root, string? next, string target)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has network path forms.");
        var probe = new RecordingProbe();
        probe.Links[root] = next ?? target;
        if (next is not null)
            probe.Links[next] = target;
        string[] settings = [root, @"C:\ws", @"\\trusted\share"];
        string[] steps = next is null ? [root] : [root, next];

        var sut = new SandboxPathCanonicalizer(settings, probe);

        sut.Roots[0].Should().BeEquivalentTo(new SandboxRoot(
            root, new SandboxPathResolution(SandboxPathStatus.NotNamed, steps) { Rejected = target }));
        sut.ResolveRequest(root + @"\x").Should().BeNull();
        sut.ResolveRequest(target + @"\x").Should().BeNull("a link earns no trust for the place it leads to");
        probe.Asked.Should().NotContain(asked => asked.Contains("second"));

        new SandboxPathCanonicalizer([.. settings, target], probe).Roots[0].Should().BeEquivalentTo(
            new SandboxRoot(
                root, new SandboxPathResolution(SandboxPathStatus.Resolved, [.. steps, target]) { Location = target }),
            "the control must show that naming it works");
    }

    [SkippableTheory]
    [InlineData(@"\\second\share")]
    [InlineData(@"Z:\second")]
    public void Guard_RootThatLinksToAPlaceNobodyNamed_TellsTheOperatorToNameIt(string target)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has network path forms.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\link"] = target;
        var logger = new Mock<ILogger>();

        _ = new SandboxedPathGuard(logger.Object, [@"C:\link"], null, probe);

        logger.Invocations.Where(call => Equals(call.Arguments[0], LogLevel.Error))
            .Should().ContainSingle().Which.Arguments[2].ToString()
            .Should().Contain(@"C:\link").And.Contain(
                "also be configured in the same list as this root", "skill roots are a separate list");
    }

    [SkippableTheory]
    [InlineData(@"\\blocked\share\hr")]
    [InlineData(@"Z:\blocked")]
    public void Link_OutsideEveryRootOnADeniedOrProtectedPath_EarnsNoTrustAndMakesNoContact(string target)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\deny"] = target;
        var adapter = new FileSystemPathCanonicalizer([@"C:\ws"], probe);
        var guard = () => new SandboxedPathGuard(NullLogger.Instance, [@"C:\ws"], [@"C:\deny"], probe);

        adapter.Canonicalize(@"C:\deny").Should().BeNull("the permission check then refuses every request");
        adapter.CanonicalizeRequest(@"C:\deny\x", [@"C:\deny"]).Should().BeNull();
        guard.Should().Throw<ArgumentException>();
        probe.Asked.Should().NotContain(asked => asked.Contains("blocked"));

        new FileSystemPathCanonicalizer([@"C:\ws", target], probe).Canonicalize(@"C:\deny")
            .Should().Be(target, "the control must show that naming the place works");
    }

    [SkippableFact]
    public void Adapter_LocalOrTrustedLinkInsideARootOnAConfiguredPath_IsStillFollowed()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\ws\packages"] = @"C:\store\packages";
        probe.Links[@"C:\ws\shared"] = @"\\trusted\share\team";
        var sut = new FileSystemPathCanonicalizer([@"C:\ws", @"\\trusted\share"], probe);

        sut.Canonicalize(@"C:\ws\packages").Should().Be(@"C:\store\packages");
        sut.Canonicalize(@"C:\ws\shared").Should().Be(@"\\trusted\share\team");
    }

    [SkippableFact]
    public void Canonicalize_ExpandedNameWindowsWouldReadDifferently_IsNotResolved()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows rewrites paths.");
        var probe = new RecordingProbe();
        probe.LongNames[@"C:\docs\ORDINA~1"] = @"C:\docs\ordinary";
        probe.LongNames[@"C:\docs\LONGNA~1"] = @"C:\docs\long-name ";
        var sut = new SandboxPathCanonicalizer([@"C:\ws"], probe);

        sut.Canonicalize(@"C:\docs\ORDINA~1").Should().Be(@"C:\docs\ordinary", "this is the control");
        sut.Canonicalize(@"C:\docs\LONGNA~1").Should().BeNull("cleaning it would name another folder");
    }

    [SkippableTheory]
    [InlineData("root", "WORKDI~1")]
    [InlineData("root", "work-directory")]
    [InlineData("profile", "WORKDI~1")]
    [InlineData("profile", "work-directory")]
    [InlineData("linked root", "WORKDI~1")]
    [InlineData("linked root", "work-directory")]
    public void ResolveRequest_NetworkPlaceSetByItsShortName_WorksLikeOneSetByItsLongName(string use, string name)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has short names.");
        const string Share = @"\\trusted\share\";
        const string LongName = Share + "work-directory";
        var probe = new RecordingProbe();
        probe.LongNames[Share + "WORKDI~1"] = LongName;
        probe.Links[LongName + @"\link"] = "real";
        probe.Links[@"C:\link"] = Share + name;
        string[] roots = use switch
        {
            "root" => [Share + name],
            "linked root" => [@"C:\link", Share + name],
            _ => [@"C:\ws"],
        };
        var sut = new SandboxPathCanonicalizer(roots, probe);
        string? Resolve(string path) => sut.ResolveRequest(path, use == "profile" ? [Share + name] : []);

        Resolve(LongName + @"\x").Should().Be(LongName + @"\x");
        Resolve(Share + name + @"\x").Should().Be(LongName + @"\x");
        Resolve(Share + name + @"\link\x").Should().Be(LongName + @"\real\x", "the link's text uses the long name");
        probe.Asked.Clear();

        Resolve(Share + @"work-directory2\x").Should().BeNull("nobody named it");
        Resolve(Share + @"other\x").Should().BeNull("nobody named it");
        probe.Asked.Should().NotContain(asked => asked.Contains("other") || asked.Contains("directory2"));
    }

    [SkippableTheory]
    [InlineData(@"\\trusted\share\team", false)]
    [InlineData(@"C:\LOCALD~1", false)]
    [InlineData(@"\\trusted\share\WORKDI~1", true)]
    public void ResolveRequest_ProfilePathElsewhere_IsOnlyAskedAboutWhenItsShortNameMustBeLookedUp(
        string profilePath, bool isAskedAbout)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has network paths and short names.");
        var probe = new RecordingProbe();
        var sut = new SandboxPathCanonicalizer([@"C:\ws"], probe);

        sut.ResolveRequest(@"C:\ws\x", [profilePath]).Should().Be(@"C:\ws\x");

        probe.Asked.Contains("attributes " + profilePath).Should().Be(isAskedAbout);
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResolveRequest_DriveARootLeadsToBecomesANetworkDrive_IsNotTouched(bool presentAtStartup)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has drive letters.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\alias"] = @"E:\ws";
        if (presentAtStartup)
            probe.Drives['E'] = @"\Device\HarddiskVolume5";
        else
            probe.Missing.Add(@"E:\ws");
        var sut = new SandboxPathCanonicalizer([@"C:\alias"], probe);

        sut.ResolveRequest(@"E:\ws\x").Should().Be(
            presentAtStartup ? @"E:\ws\x" : null, "the drive that is present is the control");
        probe.Missing.Clear();
        probe.Drives['E'] = @"\Device\LanmanRedirector\;E:000000000001\blocked\share";
        probe.Asked.Clear();

        sut.ResolveRequest(@"E:\ws\x").Should().BeNull("where a root leads earns no trust for a whole drive");
        sut.ResolveRequest(@"C:\alias\x").Should().BeNull();
        probe.Asked.Should().NotContain(asked => asked.Contains("E:"));
    }

    [SkippableFact]
    public void Constructor_LinkTargetWithAnUnusableName_DoesNotStopTheOtherRoots()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The stand-in uses Windows paths.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\bad"] = "x~" + (char)0xE07E;
        string[] roots = [@"C:\bad", @"C:\good"];

        var guard = new SandboxedPathGuard(NullLogger.Instance, roots, null, probe);
        var adapter = new FileSystemPathCanonicalizer(roots, probe);

        guard.IsPathAllowed(@"C:\good\x").Should().BeTrue();
        guard.IsPathAllowed(@"C:\bad\x").Should().BeFalse();
        adapter.CanonicalizeRequest(@"C:\good\x", []).Should().Be(@"C:\good\x");
    }
}
