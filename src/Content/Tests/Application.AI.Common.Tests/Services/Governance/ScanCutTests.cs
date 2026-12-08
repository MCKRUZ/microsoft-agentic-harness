using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Services.Governance;
using FluentAssertions;
using Moq;
using Xunit;

namespace Application.AI.Common.Tests.Services.Governance;

/// <summary>Tests for <see cref="ScanCut"/>.</summary>
public sealed class ScanCutTests
{
    /// <summary>A chain that reports the first <paramref name="token"/> in the text as an opener whose closer is missing.</summary>
    private static Mock<ICompositeResponseSanitizer> OpenerAt(string token = "OPEN")
    {
        var sanitizer = new Mock<ICompositeResponseSanitizer>();
        sanitizer
            .Setup(s => s.FindUnclosedOpener(It.IsAny<string>(), It.IsAny<string?>()))
            .Returns<string, string?>((content, _) => content.IndexOf(token, StringComparison.Ordinal) is var i and >= 0 ? i : null);
        return sanitizer;
    }

    [Fact]
    public void TrimUnclosed_FilteredTextWithNoUnclosedOpener_IsReturnedWhole()
    {
        var text = ScanCut.TrimUnclosed("plain filtered text", OpenerAt().Object);

        text.Should().Be("plain filtered text");
    }

    [Fact]
    public void TrimUnclosed_FilteredTextWithAnUnclosedOpener_EndsJustBeforeIt()
    {
        var text = ScanCut.TrimUnclosed("kept text OPEN and its first half", OpenerAt().Object);

        text.Should().Be("kept text ");
    }

    [Fact]
    public void TrimUnclosed_ChainIsAskedAboutTheFilteredTextWithTheCallersToolName()
    {
        var sanitizer = OpenerAt();

        ScanCut.TrimUnclosed("filtered", sanitizer.Object, "my_tool");

        sanitizer.Verify(s => s.FindUnclosedOpener("filtered", "my_tool"), Times.Once);
    }

    [Fact]
    public void TrimUnclosed_TrimmedTextStillHoldsAnUnclosedOpener_TrimsAgain()
    {
        // The first answer is the earliest the chain sees. Trimming removes closers after that point, so
        // the text is asked again until nothing is left open.
        var sanitizer = new Mock<ICompositeResponseSanitizer>();
        sanitizer.SetupSequence(s => s.FindUnclosedOpener(It.IsAny<string>(), It.IsAny<string?>()))
            .Returns(10)
            .Returns(4)
            .Returns((int?)null);

        var text = ScanCut.TrimUnclosed("abcdefghijklmnop", sanitizer.Object);

        text.Should().Be("abcd");
    }

    [Fact]
    public void TrimUnclosed_OpenerAtTheStart_LeavesNothing()
    {
        var text = ScanCut.TrimUnclosed("OPEN everything after", OpenerAt().Object);

        text.Should().BeEmpty();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(16)]
    [InlineData(99)]
    public void TrimUnclosed_IndexOutsideTheText_IsIgnored(int index)
    {
        var sanitizer = new Mock<ICompositeResponseSanitizer>();
        sanitizer.Setup(s => s.FindUnclosedOpener(It.IsAny<string>(), It.IsAny<string?>())).Returns(index);

        var text = ScanCut.TrimUnclosed("abcdefghijklmnop", sanitizer.Object);

        text.Should().Be("abcdefghijklmnop");
    }

    [Fact]
    public void TrimUnclosed_EmptyText_IsNotJudged()
    {
        var sanitizer = OpenerAt();

        var text = ScanCut.TrimUnclosed(string.Empty, sanitizer.Object);

        text.Should().BeEmpty();
        sanitizer.Verify(s => s.FindUnclosedOpener(It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
    }
}
