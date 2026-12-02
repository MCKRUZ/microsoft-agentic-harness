using Domain.AI.Caching;
using FluentAssertions;
using Infrastructure.AI.Clients;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests.Clients;

/// <summary>
/// Tests what <see cref="CacheMarkerRemovingChatClient"/> passes on. <c>CacheBoundaryMarkerTests</c> covers what
/// each connection sends.
/// </summary>
public sealed class CacheMarkerRemovingChatClientTests
{
    private const string Marked = "A" + PromptCacheConventions.CacheBoundaryMarker + "B";

    private IReadOnlyList<ChatMessage> _sent = [];
    private ChatOptions? _sentOptions;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Call_MessageHasTheMarker_DropsOnlyTheRawObjectsThatWouldStillHaveIt(bool streaming)
    {
        var image = new UriContent("https://resource.invalid/a.png", "image/png");
        var text = new TextContent(Marked)
        {
            RawRepresentation = Marked,
            AdditionalProperties = new() { ["key"] = "text" },
            Annotations = [new CitationAnnotation { Title = "source" }]
        };
        var message = new ChatMessage(ChatRole.System, [text, image])
        {
            AuthorName = "author",
            MessageId = "id-1",
            RawRepresentation = Marked,
            AdditionalProperties = new() { ["key"] = "message" }
        };

        await SendAsync([message], null, streaming);

        var sent = _sent.Should().ContainSingle().Subject;
        sent.RawRepresentation.Should().BeNull("a provider could send it instead of the text");
        sent.Should().BeEquivalentTo(
            new { AuthorName = "author", MessageId = "id-1", message.AdditionalProperties });
        var sentText = sent.Contents[0].Should().BeOfType<TextContent>().Subject;
        sentText.RawRepresentation.Should().BeNull("a provider could send it instead of the text");
        sentText.Text.Should().Be("AB");
        sentText.AdditionalProperties.Should().BeEquivalentTo(text.AdditionalProperties);
        sentText.Annotations.Should().Equal(text.Annotations);
        sent.Contents[1].Should().BeSameAs(image);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Call_RemovingAMarkerLeavesAnother_RemovesThatToo(int depth)
    {
        const string marker = PromptCacheConventions.CacheBoundaryMarker;
        var nested = marker;
        for (var i = 0; i < depth; i++)
            nested = marker[..8] + nested + marker[8..];

        await SendAsync(
            [new ChatMessage(ChatRole.System, $"A{nested}B")],
            new ChatOptions { Instructions = $"A{nested}B" }, streaming: false);

        _sent[0].Text.Should().Be("AB");
        _sentOptions!.Instructions.Should().Be("AB");
    }

    [Fact]
    public async Task RemoveMarker_MarkersAreDeeplyNested_DoesNotRereadTheTextForEachOne()
    {
        const string marker = PromptCacheConventions.CacheBoundaryMarker;
        const int depth = 60_000;
        var starts = string.Concat(Enumerable.Repeat(marker[..8], depth));
        var ends = string.Concat(Enumerable.Repeat(marker[8..], depth));
        var text = $"A{starts}{ends}B";

        // Reading the text once takes milliseconds. Reading it again for each marker takes far longer than the limit.
        var result = await Task.Run(() => CacheMarkerRemovingChatClient.RemoveMarker(text))
            .WaitAsync(TimeSpan.FromSeconds(10));

        result.Should().Be("AB");
    }

    [Fact]
    public void RemoveMarker_MarkersAndPartsOfThemAreMixed_GivesTheSameTextAsRemovingThemUntilNoneAreLeft()
    {
        const string marker = PromptCacheConventions.CacheBoundaryMarker;
        var random = new Random(7);
        var remade = 0;
        for (var i = 0; i < 20_000; i++)
        {
            var text = "A";
            for (var pieces = random.Next(1, 7); pieces > 0; pieces--)
            {
                var cut = random.Next(marker.Length + 1);
                string[] choices = [marker, marker, marker[..cut], marker[cut..], "<", ">", "x"];
                text = text.Insert(random.Next(text.Length + 1), choices[random.Next(choices.Length)]);
            }

            var expected = text;
            var passes = 0;
            for (; expected.Contains(marker, StringComparison.Ordinal); passes++)
                expected = expected.Replace(marker, "", StringComparison.Ordinal);
            remade += passes > 1 ? 1 : 0;

            CacheMarkerRemovingChatClient.RemoveMarker(text).Should().Be(expected, "the text was {0}", text);
        }

        remade.Should().BePositive("some texts must make a new marker when one is removed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Call_CopiesWhatItChanges_SoLaterChangesDoNotReachTheCaller(bool streaming)
    {
        var text = new TextContent(Marked) { AdditionalProperties = new(), Annotations = [] };
        var message = new ChatMessage(ChatRole.System, [text]) { AdditionalProperties = new() };
        var options = new ChatOptions { Instructions = Marked, ModelId = "model" };

        await SendAsync([message], options, streaming);
        _sent[0].Contents[0].AdditionalProperties!["key"] = "changed";
        _sent[0].Contents[0].Annotations!.Add(new CitationAnnotation());
        _sent[0].AdditionalProperties!["key"] = "changed";
        _sent[0].Contents.Clear();

        _sentOptions!.Instructions.Should().Be("AB");
        _sentOptions.ModelId.Should().Be("model");
        options.Instructions.Should().Be(Marked);
        message.Contents.Should().ContainSingle().Which.Should().BeSameAs(text);
        message.AdditionalProperties.Should().BeEmpty();
        text.Text.Should().Be(Marked);
        text.AdditionalProperties.Should().BeEmpty();
        text.Annotations.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Call_NoSystemTextHasTheMarker_PassesTheCallersObjectsOn(bool streaming)
    {
        // Someone can type the marker, or a tool can return it. That is conversation, not instructions.
        ChatMessage[] messages =
            [
                new(ChatRole.System, "A"),
                new(ChatRole.User, Marked),
                new(ChatRole.Assistant, Marked),
                new(ChatRole.Tool, Marked)
            ];
        var options = new ChatOptions { Instructions = "A" };

        await SendAsync(messages, options, streaming);

        _sentOptions.Should().BeSameAs(options);
        _sent.Should().HaveCount(4);
        _sent.Zip(messages).Should().OnlyContain(pair => ReferenceEquals(pair.First, pair.Second));
        _sent.Skip(1).Should().OnlyContain(m => m.Text == Marked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Call_MessagesCanBeReadOnlyOnce_ReadsThemOnlyOnce(bool streaming)
    {
        var reads = 0;
        IEnumerable<ChatMessage> ReadOnce()
        {
            reads++;
            yield return new ChatMessage(ChatRole.System, Marked);
            yield return new ChatMessage(ChatRole.User, "hi");
        }

        await SendAsync(ReadOnce(), null, streaming);

        reads.Should().Be(1);
        _sent.Select(m => m.Text).Should().Equal("AB", "hi");
    }

    private async Task SendAsync(IEnumerable<ChatMessage> messages, ChatOptions? options, bool streaming)
    {
        var inner = new Mock<IChatClient>();
        inner.Setup(c => c.GetResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken>(Capture)
            .ReturnsAsync(new ChatResponse());
        inner.Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken>(Capture)
            .Returns(AsyncEnumerable.Empty<ChatResponseUpdate>());
        using var client = new CacheMarkerRemovingChatClient(inner.Object);

        if (streaming)
            await foreach (var _ in client.GetStreamingResponseAsync(messages, options)) { }
        else
            await client.GetResponseAsync(messages, options);
    }

    private void Capture(IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken _) =>
        (_sent, _sentOptions) = (messages.ToList(), options);
}
