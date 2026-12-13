using Application.AI.Common.Middleware;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Application.AI.Common.Tests.Middleware;

/// <summary>
/// A reply cut off at its output-token limit reaches the caller looking like a finished one. The middleware logs a
/// warning for it, on both the streaming and non-streaming paths, so a limit set too low becomes visible.
/// </summary>
public class ObservabilityMiddlewareCutOffTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reply_StoppedAtTheOutputLimit_LogsAWarning(bool streaming)
    {
        var logger = new Mock<ILogger<ObservabilityMiddleware>>();

        await SendAsync(logger, ChatFinishReason.Length, streaming);

        VerifyCutOffWarning(logger, Times.Once());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reply_FinishedNormally_LogsNoWarning(bool streaming)
    {
        var logger = new Mock<ILogger<ObservabilityMiddleware>>();

        await SendAsync(logger, ChatFinishReason.Stop, streaming);

        VerifyCutOffWarning(logger, Times.Never());
    }

    private static async Task SendAsync(
        Mock<ILogger<ObservabilityMiddleware>> logger, ChatFinishReason finishReason, bool streaming)
    {
        var inner = new Mock<IChatClient>();
        inner
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse([new ChatMessage(ChatRole.Assistant, "partial")])
            {
                FinishReason = finishReason,
                ModelId = "test-model"
            });
        inner
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(Updates(finishReason));

        var middleware = new ObservabilityMiddleware(inner.Object, logger.Object);
        var messages = new[] { new ChatMessage(ChatRole.User, "hi") };
        var options = new ChatOptions { MaxOutputTokens = 100 };

        if (streaming)
            await foreach (var _ in middleware.GetStreamingResponseAsync(messages, options)) { }
        else
            await middleware.GetResponseAsync(messages, options);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Updates(ChatFinishReason finishReason)
    {
        yield return new ChatResponseUpdate(ChatRole.Assistant, "part");
        yield return new ChatResponseUpdate { FinishReason = finishReason, ModelId = "test-model" };
        await Task.CompletedTask;
    }

    private static void VerifyCutOffWarning(Mock<ILogger<ObservabilityMiddleware>> logger, Times times) =>
        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((o, _) => o.ToString()!.Contains("output-token limit")),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            times);
}
