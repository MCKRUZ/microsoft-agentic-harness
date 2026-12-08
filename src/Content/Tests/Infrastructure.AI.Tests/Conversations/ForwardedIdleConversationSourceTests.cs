using Application.AI.Common.Interfaces.Compliance;
using Application.AI.Common.Models.Conversations;
using FluentAssertions;
using Infrastructure.AI.Conversations;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests.Conversations;

/// <summary>
/// The idle-conversation holder passes every call to the store unchanged. Its delete takes the conversation and its
/// owner as two strings side by side: swapped, it would compile, match nothing, and expire no conversation.
/// </summary>
public sealed class ForwardedIdleConversationSourceTests : IDisposable
{
    private static readonly DateTimeOffset Cutoff = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private readonly Mock<IIdleConversationSource> _store = new(MockBehavior.Strict);
    private readonly CancellationTokenSource _cancellation = new();

    /// <inheritdoc />
    public void Dispose() => _cancellation.Dispose();

    [Fact]
    public async Task ListIdleAsync_PassesArgumentsAndResultThrough()
    {
        IReadOnlyList<IdleConversation> idle = [new("conversation", "owner", Cutoff)];
        _store.Setup(s => s.ListIdleAsync(Cutoff, 7, _cancellation.Token)).ReturnsAsync(idle);

        var result = await new ForwardedIdleConversationSource(_store.Object).ListIdleAsync(Cutoff, 7, _cancellation.Token);

        result.Should().BeSameAs(idle);
    }

    [Fact]
    public async Task IsIdleAsync_PassesArgumentsAndResultThrough()
    {
        _store.Setup(s => s.IsIdleAsync("conversation", Cutoff, _cancellation.Token)).ReturnsAsync(true);

        var result = await new ForwardedIdleConversationSource(_store.Object)
            .IsIdleAsync("conversation", Cutoff, _cancellation.Token);

        result.Should().BeTrue();
    }

    [Fact]
    public async Task DeleteIfIdleAsync_PassesArgumentsAndResultThrough()
    {
        _store.Setup(s => s.DeleteIfIdleAsync("conversation", "owner", Cutoff, _cancellation.Token)).ReturnsAsync(true);

        var result = await new ForwardedIdleConversationSource(_store.Object)
            .DeleteIfIdleAsync("conversation", "owner", Cutoff, _cancellation.Token);

        result.Should().BeTrue();
    }

    [Fact]
    public void Holder_ImplementsEveryMemberItself()
    {
        typeof(ForwardedIdleConversationSource).GetInterfaceMap(typeof(IIdleConversationSource)).TargetMethods
            .Where(m => m.DeclaringType!.IsInterface)
            .Should().BeEmpty("a default added to the interface later would answer instead of the store");
    }
}
