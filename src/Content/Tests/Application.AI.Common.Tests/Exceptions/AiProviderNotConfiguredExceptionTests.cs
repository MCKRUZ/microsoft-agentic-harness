using Application.AI.Common.Exceptions;
using FluentAssertions;
using Xunit;

namespace Application.AI.Common.Tests.Exceptions;

/// <summary>Tests finding a settings error wherever it was wrapped on its way up.</summary>
public sealed class AiProviderNotConfiguredExceptionTests
{
    private static readonly AiProviderNotConfiguredException Error = new("Set the key.");

    [Fact]
    public void FindIn_TheErrorItself_ReturnsIt() =>
        AiProviderNotConfiguredException.FindIn(Error).Should().BeSameAs(Error);

    [Fact]
    public void FindIn_WrappedManyTimes_ReturnsIt()
    {
        Exception wrapped = Error;
        for (var i = 0; i < 20; i++)
            wrapped = new InvalidOperationException("wrapper", wrapped);

        AiProviderNotConfiguredException.FindIn(wrapped).Should().BeSameAs(Error);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void FindIn_AnyBranchOfACombinedError_ReturnsIt(int branch)
    {
        var branches = new Exception[] { new TimeoutException(), new TimeoutException(), new TimeoutException() };
        branches[branch] = new AggregateException(new TimeoutException(), new InvalidOperationException("wrapper", Error));
        var combined = new InvalidOperationException("outer", new AggregateException(branches));

        AiProviderNotConfiguredException.FindIn(combined).Should().BeSameAs(Error);
    }

    [Fact]
    public void FindIn_NoSettingsError_ReturnsNull()
    {
        AiProviderNotConfiguredException.FindIn(null).Should().BeNull();
        AiProviderNotConfiguredException.FindIn(new AggregateException()).Should().BeNull();
        AiProviderNotConfiguredException.FindIn(new InvalidOperationException("other", new TimeoutException()))
            .Should().BeNull();
    }
}
