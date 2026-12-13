using System.Diagnostics.Metrics;
using Application.AI.Common.Middleware;
using Application.AI.Common.OpenTelemetry.Metrics;
using Domain.AI.Telemetry.Conventions;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Application.AI.Common.Tests.Middleware;

/// <summary>
/// A reply cut off at its output-token limit reaches the caller looking like a finished one. The middleware logs a
/// warning naming the agent and counts the reply, on both the streaming and non-streaming paths, so a limit set too
/// low becomes visible.
/// </summary>
public class ObservabilityMiddlewareCutOffTests
{
    private const string AgentName = "cut-off-agent";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetResponse_ReplyStoppedAtOutputLimit_LogsWarningNamingTheAgent(bool streaming)
    {
        var logger = new Mock<ILogger<ObservabilityMiddleware>>();

        await SendAsync(logger, ChatFinishReason.Length, streaming, NewModelId());

        VerifyCutOffWarning(logger, Times.Once());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetResponse_ReplyFinishedNormally_LogsNoWarning(bool streaming)
    {
        var logger = new Mock<ILogger<ObservabilityMiddleware>>();

        await SendAsync(logger, ChatFinishReason.Stop, streaming, NewModelId());

        VerifyCutOffWarning(logger, Times.Never());
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task GetResponse_FinishReason_CountsOnlyCutOffReplies(bool cutOff, long expected)
    {
        // The counter is process-wide, so measurements are matched on a model id no other test uses.
        var modelId = NewModelId();
        long counted = 0;
        using var listener = ListenForCutOffs(modelId, value => Interlocked.Add(ref counted, value));

        var finishReason = cutOff ? ChatFinishReason.Length : ChatFinishReason.Stop;
        await SendAsync(new Mock<ILogger<ObservabilityMiddleware>>(), finishReason, streaming: false, modelId);

        Interlocked.Read(ref counted).Should().Be(expected);
    }

    private static string NewModelId() => $"test-model-{Guid.NewGuid():N}";

    private static MeterListener ListenForCutOffs(string modelId, Action<long> onMeasurement)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (ReferenceEquals(instrument, TokenUsageMetrics.OutputLimitReached))
                    l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == TokenConventions.Model && Equals(tag.Value, modelId))
                    onMeasurement(value);
            }
        });
        listener.Start();
        return listener;
    }

    private static async Task SendAsync(
        Mock<ILogger<ObservabilityMiddleware>> logger, ChatFinishReason finishReason, bool streaming, string modelId)
    {
        var inner = new Mock<IChatClient>();
        inner
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse([new ChatMessage(ChatRole.Assistant, "partial")])
            {
                FinishReason = finishReason,
                ModelId = modelId
            });
        inner
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(Updates(finishReason, modelId));

        var middleware = new ObservabilityMiddleware(inner.Object, logger.Object, agentName: AgentName);
        var messages = new[] { new ChatMessage(ChatRole.User, "hi") };
        var options = new ChatOptions { MaxOutputTokens = 100 };

        if (streaming)
            await foreach (var _ in middleware.GetStreamingResponseAsync(messages, options)) { }
        else
            await middleware.GetResponseAsync(messages, options);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Updates(ChatFinishReason finishReason, string modelId)
    {
        yield return new ChatResponseUpdate(ChatRole.Assistant, "part");
        yield return new ChatResponseUpdate { FinishReason = finishReason, ModelId = modelId };
        await Task.CompletedTask;
    }

    private static void VerifyCutOffWarning(Mock<ILogger<ObservabilityMiddleware>> logger, Times times) =>
        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((o, _) =>
                    o.ToString()!.Contains("output-token limit") && o.ToString()!.Contains(AgentName)),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            times);
}
