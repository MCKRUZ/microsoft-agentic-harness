using System.Runtime.CompilerServices;
using FluentAssertions;
using Infrastructure.AI.Resilience;
using Microsoft.Extensions.AI;
using Xunit;

namespace Infrastructure.AI.Tests.Resilience;

/// <summary>
/// Tests when the stand-in for a chain member that could not be created owns a client, and so must dispose it.
/// </summary>
/// <remarks>
/// <see cref="FallbackChainFailureTests"/> covers how it creates the client, and which errors stop the chain.
/// </remarks>
public sealed class DeferredChatClientTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private int _creations;

    [Fact]
    public async Task Dispose_AfterTheClientIsCreated_DisposesItOnce_AndRefusesLaterCalls()
    {
        var client = new TrackedChatClient();
        var deferred = Create(() => Task.FromResult<IChatClient>(client));
        await deferred.GetResponseAsync([]);

        deferred.Dispose();
        deferred.Dispose();

        client.DisposeCount.Should().Be(1);
        await AssertRefusesCallsAsync(deferred);
        client.CallCount.Should().Be(1);
        _creations.Should().Be(1);
    }

    [Fact]
    public async Task Dispose_BeforeTheClientIsCreated_NeverCreatesIt()
    {
        var deferred = Create(() => Task.FromResult<IChatClient>(new TrackedChatClient()));

        deferred.Dispose();

        await AssertRefusesCallsAsync(deferred);
        _creations.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispose_WhileTheClientIsBeingCreated_DisposesIt_AndFailsTheCall(bool streaming)
    {
        var client = new TrackedChatClient();
        var created = new TaskCompletionSource<IChatClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deferred = Create(() => created.Task);
        var call = CallAsync(deferred, streaming);

        deferred.Dispose();
        created.SetResult(client);

        (await Record.ExceptionAsync(() => call.WaitAsync(Timeout))).Should().BeOfType<ObjectDisposedException>();
        client.DisposeCount.Should().Be(1);
        client.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task GetService_NeverCreatesTheClient_AndAsksItOnceItExists()
    {
        var client = new TrackedChatClient();
        using var deferred = Create(() => Task.FromResult<IChatClient>(client));

        deferred.GetService(typeof(TrackedChatClient)).Should().BeNull();
        deferred.GetService(typeof(IChatClient)).Should().BeSameAs(deferred);
        _creations.Should().Be(0);

        await deferred.GetResponseAsync([]);

        deferred.GetService(typeof(TrackedChatClient)).Should().BeSameAs(client);
    }

    private static async Task AssertRefusesCallsAsync(IChatClient client)
    {
        foreach (var streaming in new[] { false, true })
        {
            (await Record.ExceptionAsync(() => CallAsync(client, streaming)))
                .Should().BeOfType<ObjectDisposedException>();
        }
    }

    private static async Task CallAsync(IChatClient client, bool streaming)
    {
        if (streaming)
            await client.GetStreamingResponseAsync([]).ToChatResponseAsync();
        else
            await client.GetResponseAsync([]);
    }

    private DeferredChatClient Create(Func<Task<IChatClient>> createClient) =>
        new(() =>
        {
            _creations++;
            return createClient();
        }, ResilienceTestSupport.CreateClassifier());

    private sealed class TrackedChatClient : IChatClient
    {
        public int CallCount { get; private set; }

        public int DisposeCount { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "answer")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            CallCount++;
            yield return new ChatResponseUpdate(ChatRole.Assistant, "answer");
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(TrackedChatClient) ? this : null;

        public void Dispose() => DisposeCount++;
    }
}
