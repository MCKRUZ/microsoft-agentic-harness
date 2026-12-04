using FluentAssertions;
using Infrastructure.AI.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Infrastructure.AI.Tests.Tools;

/// <summary>
/// Proves that a network or device path the sandbox does not allow is refused before any
/// file-system question is asked about it, because asking is what contacts the host.
/// </summary>
/// <remarks>
/// No test here hands a network-shaped path to the operating system. <see cref="RecordingProbe"/>
/// answers from memory and records each question instead.
/// </remarks>
public sealed class SandboxPathContactOrderTests
{
    private const string Root = @"C:\sandbox\work";

    [SkippableTheory]
    [InlineData(@"\\blocked\share\x.txt")]
    [InlineData("//blocked/share/x.txt")]
    [InlineData(@"\/blocked\share\x.txt")]
    [InlineData(@"\\blocked\share\NAMEOF~1\x.txt")]
    [InlineData(@"\\?\UNC\blocked\share\x.txt")]
    [InlineData(@"//?/UNC/blocked/share/x.txt")]
    [InlineData(@"\\.\UNC\blocked\share\NAMEOF~1")]
    [InlineData(@"\??\UNC\blocked\share\x.txt")]
    [InlineData(@"\\.\pipe\blocked")]
    [InlineData(@"\\?\C:\sandbox\work\x.txt")]
    [InlineData(@"Z:\blocked\NAMEOF~1")]
    [InlineData(@"Z:blocked")]
    public void ResolveAndValidate_DisallowedNetworkOrDevicePath_AsksNothingAboutIt(string path)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has network and device path forms.");
        var probe = new RecordingProbe();
        var guard = new SandboxedPathGuard(NullLogger.Instance, [Root], null, probe);
        probe.Asked.Clear();

        var act = () => guard.ResolveAndValidate(path);

        act.Should().Throw<UnauthorizedAccessException>();
        probe.Asked.Should().BeEmpty("the refusal must come before anything can contact a host");
    }

    [SkippableTheory]
    [InlineData(@"\\blocked\share")]
    [InlineData(@"Z:\blocked")]
    [InlineData(@"\\?\UNC\blocked\share")]
    public void ResolveAndValidate_LinkInsideRootToDisallowedPlace_NeverAsksAboutItsTarget(string target)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has network and device path forms.");
        var probe = new RecordingProbe();
        probe.Links[Root + @"\link"] = target;
        var guard = new SandboxedPathGuard(NullLogger.Instance, [Root], null, probe);
        probe.Asked.Clear();

        var act = () => guard.ResolveAndValidate(Root + @"\link\NAMEOF~1\x.txt");

        act.Should().Throw<UnauthorizedAccessException>();
        probe.Asked.Should().NotBeEmpty("the control must show the link itself was examined");
        probe.Asked.Should().NotContain(
            asked => asked.Contains("blocked") || asked.Contains(Root + @"\link\"),
            "anything below the link would be looked up at its target");
    }

    [SkippableTheory]
    [InlineData(@"\Device\HarddiskVolume7", true)]
    [InlineData(@"\Device\LanmanRedirector\;X:0\blocked\share", false)]
    [InlineData(@"\Device\Mup\;LanmanRedirector\;X:0\blocked\share", false)]
    [InlineData(@"\??\UNC\blocked\share", false)]
    [InlineData(@"\??\C:\sandbox", false)]
    [InlineData(@"\Device\HarddiskVolume3\work\link", false)]
    [InlineData(@"\Device\HarddiskVolumeShadowCopy1", false)]
    [InlineData(@"\Device\HarddiskVolume", false)]
    [InlineData(@"\Device\LanmanRedirect7", false)]
    [InlineData(null, false)]
    public void UnconfiguredDrive_IsAskedAboutOnlyWhenWindowsListsItAsALocalDisk(string? device, bool isLocal)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has drive letters.");
        var probe = new RecordingProbe();
        if (device is not null)
            probe.Drives['X'] = device;

        var guard = new SandboxedPathGuard(NullLogger.Instance, [Root], null, probe);
        var adapter = new FileSystemPathCanonicalizer([Root], probe);

        guard.IsPathAllowed(@"X:\x.txt").Should().BeFalse("it is outside the root either way");
        adapter.CanonicalizeRequest(@"X:\x.txt", []).Should().Be(isLocal ? @"X:\x.txt" : null);

        probe.Asked.Any(asked => asked.Contains("X:")).Should().Be(isLocal);
    }

    [SkippableFact]
    public void GetDriveDevice_SystemDrive_IsListedAsALocalDisk()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has drive letters.");
        var system = Environment.SystemDirectory[0];

        SandboxFileProbe.Default.GetDriveDevice(system).Should().MatchRegex(@"^\\Device\\HarddiskVolume[0-9]+$");
    }

    [SkippableFact]
    public void ResolveAndValidate_RootThatLinksToTheNetwork_WorksOnlyWhenThatPlaceIsAlsoNamed()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has network path forms.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\sandbox"] = @"\\trusted\share";
        string Resolve(string path, params string[] roots) =>
            new SandboxedPathGuard(NullLogger.Instance, roots, null, probe).ResolveAndValidate(path);
        var withoutName = () => Resolve(Root + @"\x.txt", Root);

        withoutName.Should().Throw<UnauthorizedAccessException>();
        probe.Asked.Should().NotContain(asked => asked.Contains("trusted"));

        Resolve(Root + @"\x.txt", Root, @"\\trusted\share\work").Should().Be(@"\\trusted\share\work\x.txt");
        var elsewhere = () => Resolve(@"\\trusted\share\other\x.txt", Root, @"\\trusted\share\work");
        elsewhere.Should().Throw<UnauthorizedAccessException>();
        probe.Asked.Should().NotContain(
            asked => asked.Contains("other"), "only the named place is trusted, not everything on its share");
    }

    [SkippableFact]
    public void ResolveAndValidate_ProtectedNetworkPath_DoesNotMakeItsHostReachable()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has network path forms.");
        var probe = new RecordingProbe();
        var guard = new SandboxedPathGuard(
            NullLogger.Instance, [Root], [@"\\blocked\share"], probe);
        probe.Asked.Clear();

        var act = () => guard.ResolveAndValidate(@"\\blocked\share\x.txt");

        act.Should().Throw<UnauthorizedAccessException>();
        probe.Asked.Should().BeEmpty();
    }

    [SkippableTheory]
    [InlineData(@"\\blocked\share\NAMEOF~1", true)]
    [InlineData(@"\\blocked\share\NAMEOF~1", false)]
    [InlineData(@"\\?\UNC\blocked\share", false)]
    [InlineData(@"Z:\blocked\NAMEOF~1", true)]
    [InlineData(@"Z:\blocked\NAMEOF~1", false)]
    public void CanonicalizeRequest_PathNotConfigured_IsRefusedAndNeverAskedAbout(string path, bool hasAllowList)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has network and device path forms.");
        var probe = new RecordingProbe();
        var sut = new FileSystemPathCanonicalizer([Root], probe);

        sut.CanonicalizeRequest(path, hasAllowList ? [Root] : []).Should().BeNull();

        probe.Asked.Should().NotContain(asked => asked.Contains("blocked"));
    }

    [SkippableTheory]
    [InlineData(@"\\blocked\share")]
    [InlineData(@"Z:\blocked")]
    public void CanonicalizeRequest_LinkToUnconfiguredHost_IsRefusedAndNeverFollowed(string target)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has network path forms.");
        var probe = new RecordingProbe();
        probe.Links[Root + @"\link"] = target;
        var sut = new FileSystemPathCanonicalizer([Root], probe);

        sut.CanonicalizeRequest(Root + @"\link\x", []).Should().BeNull();

        probe.Asked.Should().Contain("link " + Root + @"\link", "the control must show the link was examined");
        probe.Asked.Should().NotContain(asked => asked.Contains("blocked") || asked.Contains(@"\link\"));
    }

    [SkippableTheory]
    [InlineData(@"\\trusted\share", "")]
    [InlineData(@"C:\other", @"\\trusted\share")]
    public void CanonicalizeRequest_NetworkPathConfiguredEitherWay_IsResolved(string sandboxRoot, string allowed)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has network path forms.");
        var sut = new FileSystemPathCanonicalizer([sandboxRoot], new RecordingProbe());

        sut.CanonicalizeRequest(@"\\trusted\share\x", allowed.Length == 0 ? [] : [allowed])
            .Should().Be(@"\\trusted\share\x");
    }

    [SkippableTheory]
    [InlineData(@"\\trusted\share\work")]
    [InlineData(@"C:\link")]
    public void CanonicalizeRequest_NetworkRootUnavailableAtFirst_WorksOnceItRecovers(string sandboxRoot)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has network path forms.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\link"] = @"\\trusted\share\work";
        probe.Offline.Add(@"\\trusted\share\work");
        var sut = new FileSystemPathCanonicalizer([sandboxRoot, @"\\trusted\share\work"], probe);

        sut.CanonicalizeRequest(sandboxRoot + @"\x", []).Should().BeNull("the control must really be unavailable");
        probe.Offline.Clear();

        sut.CanonicalizeRequest(sandboxRoot + @"\x", []).Should().Be(@"\\trusted\share\work\x");
    }

    [SkippableFact]
    public void CanonicalizeRequest_OutageHidesASecondLinkToANamedPlace_WorksOnceItRecovers()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has network path forms.");
        var probe = new RecordingProbe();
        probe.Links[@"C:\link"] = @"\\trusted\share\next";
        probe.Links[@"\\trusted\share\next"] = @"\\second\share\work";
        probe.Offline.Add(@"\\trusted\share\next");
        var sut = new FileSystemPathCanonicalizer(
            [@"C:\link", @"\\trusted\share", @"\\second\share"], probe);

        sut.CanonicalizeRequest(@"C:\link\x", []).Should().BeNull("the control must really be unavailable");
        probe.Offline.Clear();

        sut.CanonicalizeRequest(@"C:\link\x", []).Should().Be(@"\\second\share\work\x");
    }

    [SkippableFact]
    public void ResolveAndValidate_NetworkRootUnavailableAtStartup_WorksOnceItRecovers()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has network path forms.");
        const string networkRoot = @"\\trusted\share\work";
        var probe = new RecordingProbe();
        probe.Offline.Add(networkRoot);
        var guard = new SandboxedPathGuard(NullLogger.Instance, [networkRoot], null, probe);
        var act = () => guard.ResolveAndValidate(networkRoot + @"\x.txt");

        act.Should().Throw<UnauthorizedAccessException>("the control must really be unavailable");
        probe.Offline.Clear();

        act().Should().Be(networkRoot + @"\x.txt");
    }

    [SkippableTheory]
    [InlineData(@"\\trusted\share\work", @"\\trusted\share\work\x.txt")]
    [InlineData(@"\\trusted\share\work", "//trusted/share/work/x.txt")]
    [InlineData(@"\\trusted\share\work", "x.txt")]
    [InlineData(@"\\trusted\share", @"\\trusted\share\x.txt")]
    public void ResolveAndValidate_ConfiguredNetworkRoot_StillWorks(string root, string path)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has network path forms.");
        var guard = new SandboxedPathGuard(NullLogger.Instance, [root], null, new RecordingProbe());

        guard.ResolveAndValidate(path).Should().Be(root + @"\x.txt");
    }

    [SkippableTheory]
    [InlineData(@"\\trusted\share\other\x.txt")]
    [InlineData(@"\\trusted\share\work-copy\x.txt")]
    [InlineData(@"\\trusted\other\work\x.txt")]
    [InlineData(@"\\trusted.blocked\share\work\x.txt")]
    public void ResolveAndValidate_OutsideConfiguredNetworkRoot_AsksNothingAboutIt(string path)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows has network path forms.");
        var probe = new RecordingProbe();
        var guard = new SandboxedPathGuard(
            NullLogger.Instance, [@"\\trusted\share\work"], null, probe);
        probe.Asked.Clear();

        var act = () => guard.ResolveAndValidate(path);

        act.Should().Throw<UnauthorizedAccessException>();
        probe.Asked.Should().BeEmpty();
    }
}
