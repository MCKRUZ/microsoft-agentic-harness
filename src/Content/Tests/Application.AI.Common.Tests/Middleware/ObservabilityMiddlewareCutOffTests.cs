using System.Diagnostics.Metrics;
using Application.AI.Common.Middleware;
using Application.AI.Common.OpenTelemetry.Metrics;
using Domain.AI.Telemetry.Conventions;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Moq;
using Tests.AI.Fakes;
using Tests.Common;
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
        var logger = new CapturingLogger<ObservabilityMiddleware>();

        await SendAsync(logger, ChatFinishReason.Length, streaming, NewModelId());

        logger.Entries.Should().ContainSingle(e =>
            e.Level == LogLevel.Warning && e.Message.Contains("output-token limit") && e.Message.Contains(AgentName));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetResponse_ReplyFinishedNormally_LogsNoWarning(bool streaming)
    {
        var logger = new CapturingLogger<ObservabilityMiddleware>();

        await SendAsync(logger, ChatFinishReason.Stop, streaming, NewModelId());

        logger.Logged(LogLevel.Warning, "output-token limit").Should().BeFalse();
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
        await SendAsync(new CapturingLogger<ObservabilityMiddleware>(), finishReason, streaming: false, modelId);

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
        ILogger<ObservabilityMiddleware> logger, ChatFinishReason finishReason, bool streaming, string modelId)
    {
        var reply = new ChatResponse([new ChatMessage(ChatRole.Assistant, "partial")])
        {
            FinishReason = finishReason,
            ModelId = modelId
        };
        var inner = new Mock<IChatClient>();
        inner
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(reply);
        inner
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() => ChatResponseStreaming.ToUpdatesAsync(reply));

        var middleware = new ObservabilityMiddleware(inner.Object, logger, agentName: AgentName);
        var messages = new[] { new ChatMessage(ChatRole.User, "hi") };
        var options = new ChatOptions { MaxOutputTokens = 100 };

        if (streaming)
            await foreach (var _ in middleware.GetStreamingResponseAsync(messages, options)) { }
        else
            await middleware.GetResponseAsync(messages, options);
    }
}
