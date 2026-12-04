using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Services.Governance;
using FluentAssertions;
using Moq;
using Xunit;

namespace Application.AI.Common.Tests.Services.Governance;

/// <summary>Tests for <see cref="ScanCut"/>.</summary>
public sealed class ScanCutTests
{
    private const string Marker = "[cut]";

    /// <summary>A chain that reports the first "OPEN" in the text as an opener whose closer is missing.</summary>
    private static Mock<ICompositeResponseSanitizer> OpenerAt(string token = "OPEN")
    {
        var sanitizer = new Mock<ICompositeResponseSanitizer>();
        sanitizer
            .Setup(s => s.FindUnclosedOpener(It.IsAny<string>(), It.IsAny<string?>()))
            .Returns<string, string?>((content, _) => content.IndexOf(token, StringComparison.Ordinal) is var i and >= 0 ? i : null);
        return sanitizer;
    }

    private static Mock<ICompositeResponseSanitizer> ReportingIndex(int? index)
    {
        var sanitizer = new Mock<ICompositeResponseSanitizer>();
        sanitizer.Setup(s => s.FindUnclosedOpener(It.IsAny<string>(), It.IsAny<string?>())).Returns(index);
        return sanitizer;
    }

    [Fact]
    public void Cap_TextWithinTheCeiling_IsReturnedWholeWithoutAskingTheChain()
    {
        // Uncut text cannot have lost a closer to this cut, so it is judged by the chain alone.
        var sanitizer = OpenerAt();

        var (text, truncated) = ScanCut.Cap("abc OPEN def", 50, Marker, sanitizer.Object);

        text.Should().Be("abc OPEN def");
        truncated.Should().BeFalse();
        sanitizer.Verify(s => s.FindUnclosedOpener(It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public void Cap_CutLeavesAnOpenerWithoutItsCloser_CutsAgainJustBeforeTheOpener()
    {
        var input = "kept text OPEN" + new string('b', 100) + "CLOSE";

        var (text, truncated) = ScanCut.Cap(input, 50, Marker, OpenerAt().Object);

        text.Should().Be("kept text " + Marker);
        truncated.Should().BeTrue();
    }

    [Fact]
    public void Cap_CutLeavesNoUnclosedOpener_CutsWhereBoundedTextCuts()
    {
        var input = new string('a', 100);

        var result = ScanCut.Cap(input, 50, Marker, OpenerAt().Object);

        result.Should().Be(BoundedText.Cap(input, 50, Marker));
    }

    [Fact]
    public void Cap_ChainIsAskedAboutTheCutTextAloneWithTheCallersToolName()
    {
        // The marker is not part of the tool's output, so it is not part of what the chain judges.
        var sanitizer = ReportingIndex(null);
        var input = new string('a', 100);

        ScanCut.Cap(input, 50, Marker, sanitizer.Object, "some_tool");

        sanitizer.Verify(s => s.FindUnclosedOpener(new string('a', 50 - Marker.Length), "some_tool"), Times.Once);
    }

    [Fact]
    public void Cap_OpenerAtTheStart_LeavesOnlyTheMarker()
    {
        var (text, truncated) = ScanCut.Cap("OPEN" + new string('b', 100), 50, Marker, OpenerAt().Object);

        text.Should().Be(Marker);
        truncated.Should().BeTrue();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(46)]
    public void Cap_IndexOutsideTheCutText_IsIgnored(int index)
    {
        // A consumer-supplied chain may answer -1 for "none", the IndexOf habit, or an index past the
        // text it was given. Neither names a place in the cut text, so the cut stays where it was.
        var input = new string('a', 100);

        var result = ScanCut.Cap(input, 50, Marker, ReportingIndex(index).Object);

        result.Should().Be(BoundedText.Cap(input, 50, Marker));
    }

    [Fact]
    public void Cap_CeilingNoLargerThanTheMarker_DropsTheMarkerAsBoundedTextDoes()
    {
        var (text, truncated) = ScanCut.Cap("ab OPEN" + new string('b', 100), 5, Marker, OpenerAt("b OP").Object);

        text.Should().Be("a");
        truncated.Should().BeTrue();
    }
}
