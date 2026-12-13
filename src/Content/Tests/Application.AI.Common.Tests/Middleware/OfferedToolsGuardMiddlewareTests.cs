using Application.AI.Common.Middleware;
using Application.AI.Common.Tests.Fakes;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace Application.AI.Common.Tests.Middleware;

/// <summary>
/// The tool loop runs any call that names a tool in its own list, even one a middleware below it withheld from that
/// model call. The guard sits at the bottom of the pipeline, sees the tools the model was actually offered, and marks
/// every other call informational so the loop does not run it.
/// </summary>
public sealed class OfferedToolsGuardMiddlewareTests
{
    private const string Offered = "offered_tool";
    private const string Withheld = "withheld_tool";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetResponseAsync_ModelCallsAToolItWasNotOffered_MarksTheCallInformational(bool streaming)
    {
        // Arrange
        var guard = new OfferedToolsGuardMiddleware(
            new FakeChatClient().EnqueueResponseWithToolCall(Withheld, "call-1"));

        // Act
        var calls = await CallsAsync(guard, streaming, OptionsOffering(Offered));

        // Assert
        calls.Should().ContainSingle().Which.InformationalOnly.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetResponseAsync_ModelCallsAnOfferedTool_LeavesTheCallToRun(bool streaming)
    {
        // Arrange
        var guard = new OfferedToolsGuardMiddleware(
            new FakeChatClient().EnqueueResponseWithToolCall(Offered, "call-1"));

        // Act
        var calls = await CallsAsync(guard, streaming, OptionsOffering(Offered));

        // Assert
        calls.Should().ContainSingle().Which.InformationalOnly.Should().BeFalse();
    }

    [Fact]
    public async Task GetResponseAsync_NoToolsOffered_MarksEveryCallInformational()
    {
        // Arrange: the call went out with no tools at all, as on the tool loop's last round or past the token ceiling.
        var guard = new OfferedToolsGuardMiddleware(
            new FakeChatClient().EnqueueResponseWithToolCall(Offered, "call-1"));

        // Act
        var calls = await CallsAsync(guard, streaming: false, options: null);

        // Assert
        calls.Should().ContainSingle().Which.InformationalOnly.Should().BeTrue();
    }

    [Fact]
    public async Task GetResponseAsync_ModelCallsAWithheldTool_TheToolLoopDoesNotRunIt()
    {
        // Arrange: the loop holds both tools; the middleware below it offers the model only one.
        var runs = new List<string>();
        var model = new FakeChatClient()
            .EnqueueResponseWithToolCall(Withheld, "call-1")
            .WithDefaultResponse("done");
        var client = model.AsBuilder()
            .UseFunctionInvocation()
            .Use(inner => new WithholdingClient(inner, Withheld))
            .Use(inner => new OfferedToolsGuardMiddleware(inner))
            .Build();
        var options = new ChatOptions
        {
            Tools =
            [
                AIFunctionFactory.Create(() => { runs.Add(Offered); return "ok"; }, Offered),
                AIFunctionFactory.Create(() => { runs.Add(Withheld); return "ok"; }, Withheld)
            ]
        };

        // Act
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "go")], options);

        // Assert
        runs.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetResponseAsync_OneReplyCallsAnOfferedAndAWithheldTool_RunsNeitherAndSendsNoUnansweredCall(
        bool streaming)
    {
        // Arrange: running only the offered call would send the model a call with no result, which providers reject.
        var runs = new List<string>();
        var model = new StrictModel(Offered, Withheld);
        var client = model.AsBuilder()
            .UseFunctionInvocation()
            .Use(inner => new WithholdingClient(inner, Withheld))
            .Use(inner => new OfferedToolsGuardMiddleware(inner))
            .Build();
        var options = new ChatOptions
        {
            Tools =
            [
                AIFunctionFactory.Create(() => { runs.Add(Offered); return "ok"; }, Offered),
                AIFunctionFactory.Create(() => { runs.Add(Withheld); return "ok"; }, Withheld)
            ]
        };

        // Act
        await CallsAsync(client, streaming, options);

        // Assert
        runs.Should().BeEmpty();
    }

    private static ChatOptions OptionsOffering(string toolName) => new()
    {
        Tools = [AIFunctionFactory.Create(() => "ok", toolName)]
    };

    private static async Task<List<FunctionCallContent>> CallsAsync(
        IChatClient client, bool streaming, ChatOptions? options)
    {
        ChatMessage[] messages = [new(ChatRole.User, "go")];
        if (!streaming)
        {
            var response = await client.GetResponseAsync(messages, options);
            return [.. response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()];
        }

        var calls = new List<FunctionCallContent>();
        await foreach (var update in client.GetStreamingResponseAsync(messages, options))
            calls.AddRange(update.Contents.OfType<FunctionCallContent>());
        return calls;
    }

    /// <summary>A middleware that withholds one tool from the call it forwards, as the ceiling and prerequisites do.</summary>
    private sealed class WithholdingClient(IChatClient inner, string withheld) : DelegatingChatClient(inner)
    {
        public override Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var sent = options?.Clone();
            if (sent?.Tools is not null)
                sent.Tools = [.. sent.Tools.Where(t => t.Name != withheld)];
            return base.GetResponseAsync(messages, sent, cancellationToken);
        }

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var sent = options?.Clone();
            if (sent?.Tools is not null)
                sent.Tools = [.. sent.Tools.Where(t => t.Name != withheld)];
            return base.GetStreamingResponseAsync(messages, sent, cancellationToken);
        }
    }

    /// <summary>
    /// A model whose first reply calls each named tool, each streamed as its own update, and which then refuses any
    /// request holding a call with no result, as the OpenAI and Anthropic APIs do.
    /// </summary>
    private sealed class StrictModel(params string[] toolNames) : IChatClient
    {
        private int _requests;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            RefuseUnansweredCalls(messages);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, NextContents())));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            RefuseUnansweredCalls(messages);
            foreach (var content in NextContents())
            {
                await Task.Yield();
                yield return new ChatResponseUpdate(ChatRole.Assistant, [content]) { MessageId = "reply" };
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }

        private List<AIContent> NextContents() =>
            _requests++ == 0
                ? [.. toolNames.Select((name, i) => (AIContent)new FunctionCallContent($"call-{i}", name))]
                : [new TextContent("done")];

        private static void RefuseUnansweredCalls(IEnumerable<ChatMessage> messages)
        {
            var contents = messages.SelectMany(m => m.Contents).ToList();
            var answered = contents.OfType<FunctionResultContent>().Select(r => r.CallId).ToHashSet();
            var unanswered = contents.OfType<FunctionCallContent>().FirstOrDefault(c => !answered.Contains(c.CallId));
            if (unanswered is not null)
                throw new InvalidOperationException($"400: tool call {unanswered.CallId} has no result.");
        }
    }
}
