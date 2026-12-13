using System.ClientModel;
using Application.AI.Common.Factories;
using System.Text.Json.Nodes;
using Anthropic.Models.Messages;
using Domain.AI.Caching;
using Domain.Common.Config.AI;
using FluentAssertions;
using Infrastructure.AI.Clients;
using Infrastructure.AI.Helpers;
using Infrastructure.AI.Tests.Caching.Support;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using OpenAI;
using Xunit;

namespace Infrastructure.AI.Tests.Caching;

/// <summary>
/// Pins that the marker showing where an agent's fixed instructions end is never sent to a model or saved with
/// an agent, and that the connections that cache still use it to separate the fixed text from each turn's.
/// </summary>
/// <remarks>
/// Every <see cref="AIAgentFrameworkClientType"/> is covered, so a new one is too. Echo is the only exception,
/// because it sends nothing.
/// </remarks>
public sealed class CacheBoundaryMarkerTests
{
    private const string Marker = PromptCacheConventions.CacheBoundaryMarker;

    /// <summary>The marker without its angle brackets, which some connections escape.</summary>
    private const string MarkerId = "cache-boundary-8f2e6c1a";

    /// <summary>A marker inside another. Removing the inner one makes a new marker.</summary>
    private const string Nested = "<<cache-" + Marker + "boundary-8f2e6c1a>>";

    private static readonly AIAgentFrameworkClientType[] SendingTypes =
        [.. Enum.GetValues<AIAgentFrameworkClientType>().Where(t => t != AIAgentFrameworkClientType.Echo)];

    /// <summary>Each client type, whether caching was on at startup, and whether the call streams.</summary>
    public static TheoryData<AIAgentFrameworkClientType, bool, bool> AgentTurns()
    {
        var data = new TheoryData<AIAgentFrameworkClientType, bool, bool>();
        foreach (var type in SendingTypes)
            foreach (var atStartup in new[] { true, false })
                foreach (var streaming in new[] { false, true })
                    data.Add(type, atStartup, streaming);
        return data;
    }

    /// <summary>
    /// Each client type that gives out a chat client, whether caching is on now, whether the marker is in a
    /// message instead of the instructions, whether the SDK retries, and whether the call streams.
    /// </summary>
    public static TheoryData<AIAgentFrameworkClientType, bool, bool, bool, bool> ChatCalls()
    {
        bool[] both = [false, true];
        var data = new TheoryData<AIAgentFrameworkClientType, bool, bool, bool, bool>();
        foreach (var type in SendingTypes.Where(t => t != AIAgentFrameworkClientType.FoundryResponses))
            foreach (var cachingNow in both)
                foreach (var inMessage in both)
                    foreach (var retry in both)
                        foreach (var streaming in both)
                            data.Add(type, cachingNow, inMessage, retry, streaming);
        return data;
    }

    [Theory]
    [MemberData(nameof(AgentTurns))]
    public async Task AgentTurn_NeverSendsOrSavesTheMarker(
        AIAgentFrameworkClientType clientType, bool cachingAtStartup, bool streaming)
    {
        using var connection = new CapturedConnection(clientType, cachingAtStartup);

        var error = await connection.RunAgentTurnAsync(streaming);

        connection.Bodies.Should().NotBeEmpty("the agent must send a request, but got {0}", error);
        connection.Bodies.Should().OnlyContain(b => !b.Contains(MarkerId));
        connection.Bodies[^1].Should().Contain(CapturedConnection.Stable).And.Contain(CapturedConnection.Turn);
        if (clientType == AIAgentFrameworkClientType.PersistentAgents)
            connection.Bodies.Should().HaveCount(2, "the agent is saved in Azure before its turn runs")
                .And.Subject.First().Should().Contain(CapturedConnection.Stable, "it is saved with its instructions");
    }

    [Theory]
    [MemberData(nameof(ChatCalls))]
    public async Task ChatCall_NeverSendsTheMarker_OrChangesTheCallersObjects(
        AIAgentFrameworkClientType clientType, bool cachingNow, bool inMessage, bool retry, bool streaming)
    {
        // An agent keeps its instructions, so turning caching off later does not take the marker out of them.
        using var connection = new CapturedConnection(clientType);
        connection.Framework.EnablePromptCaching = cachingNow;
        var chat = retry
            ? await connection.Factory.GetChatClientAsync(clientType, CapturedConnection.Model)
            : await connection.Factory.GetChatClientWithoutProviderRetryAsync(clientType, CapturedConnection.Model);
        var prompt = $"{CapturedConnection.Stable}{Marker}\n{CapturedConnection.Turn}";
        var text = new TextContent(prompt);
        var system = new ChatMessage(ChatRole.System, [text]);
        var user = new ChatMessage(ChatRole.User, "hi");
        var options = inMessage ? null : new ChatOptions { Instructions = prompt };

        var error = await SendAsync(chat, inMessage ? [system, user] : [user], options, streaming);

        connection.Bodies.Should().ContainSingle("the call must send one request, but got {0}", error)
            .Which.Should().NotContain(MarkerId)
            .And.Contain(CapturedConnection.Stable).And.Contain(CapturedConnection.Turn);
        (options?.Instructions ?? prompt).Should().Be(prompt);
        system.Contents.Should().ContainSingle().Which.Should().BeSameAs(text);
        text.Text.Should().Be(prompt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AgentTurn_OpenAIWithCachingOnAtStartup_CachesOnlyTheFixedText(bool streaming)
    {
        using var connection = new CapturedConnection(AIAgentFrameworkClientType.OpenAI);

        var error = await connection.RunAgentTurnAsync(streaming);

        connection.Bodies.Should().ContainSingle("the agent must send one request, but got {0}", error);
        AssertOpenAICachesOnlyTheFixedText(connection.Bodies[0], StableInstruction);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ChatCall_OpenAIWithCachingOnAtStartup_CachesOnlyTheFixedText(bool retry, bool streaming)
    {
        // A fallback chain uses the client that does not retry.
        using var connection = new CapturedConnection(AIAgentFrameworkClientType.OpenAI);

        AssertOpenAICachesOnlyTheFixedText(await SendToOpenAIAsync(connection, retry, streaming));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ChatCall_OnlyOneOpenAIClientReplaced_NeverSendsTheMarker_AndTheOtherStillCaches(
        bool replaceRetrying, bool streaming)
    {
        using var connection = new CapturedConnection(
            AIAgentFrameworkClientType.OpenAI,
            replaceClients: (services, url) =>
            {
                var plain = new OpenAIClient(
                    new ApiKeyCredential("fake-key"), AgentFrameworkHelper.GetOpenAIClientOptions(url));
                if (replaceRetrying)
                    services.AddSingleton(plain);
                else
                    services.AddKeyedSingleton(AgentFrameworkHelper.NoProviderRetryClientKey, plain);
            });

        var replaced = await SendToOpenAIAsync(connection, retry: replaceRetrying, streaming);
        var other = await SendToOpenAIAsync(connection, retry: !replaceRetrying, streaming);

        replaced.Should().NotContain(MarkerId).And.NotContain("cache_control")
            .And.Contain(CapturedConnection.Stable).And.Contain(CapturedConnection.Turn);
        AssertOpenAICachesOnlyTheFixedText(other);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AgentTurn_OpenAIClientReplacedWithoutTheCachingStep_NeverSendsTheMarker(bool streaming)
    {
        // Caching was on at startup, so anything that only remembers that would leave the marker in.
        using var connection = new CapturedConnection(
            AIAgentFrameworkClientType.OpenAI,
            replaceClients: (services, url) => services.AddSingleton(new OpenAIClient(
                new ApiKeyCredential("fake-key"), AgentFrameworkHelper.GetOpenAIClientOptions(url))));

        var error = await connection.RunAgentTurnAsync(streaming);

        connection.Bodies.Should().ContainSingle("the agent must send one request, but got {0}", error)
            .Which.Should().NotContain(MarkerId)
            .And.Contain(CapturedConnection.Stable).And.Contain(CapturedConnection.Turn);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AgentTurn_ClaudeDirect_CachesTheFixedText_AndThenTheWholePrompt(bool streaming)
    {
        using var connection = new CapturedConnection(AIAgentFrameworkClientType.AnthropicDirect);

        var error = await connection.RunAgentTurnAsync(streaming);

        connection.Bodies.Should().ContainSingle("the agent must send one request, but got {0}", error);
        SystemBlocks(connection.Bodies[0]).Should().SatisfyRespectively(
            stable =>
            {
                stable.Text.Should().EndWith(StableInstruction).And.NotContain(CapturedConnection.Turn);
                stable.Cached.Should().BeTrue();
            },
            turn =>
            {
                turn.Text.Should().Contain(CapturedConnection.Turn).And.NotContain(CapturedConnection.Stable);
                turn.Cached.Should().BeTrue();
            });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ChatCall_OpenAIClientReplacedWithAnotherThatCaches_CachesOnlyTheFixedText(
        bool replaceRetrying, bool streaming)
    {
        using var connection = new CapturedConnection(
            AIAgentFrameworkClientType.OpenAI,
            cachingAtStartup: false,
            replaceClients: (services, url) =>
            {
                OpenAIClient caching = new PromptCachingOpenAIClient(new ApiKeyCredential("fake-key"), url);
                if (replaceRetrying)
                    services.AddSingleton(caching);
                else
                    services.AddKeyedSingleton(AgentFrameworkHelper.NoProviderRetryClientKey, caching);
            });

        AssertOpenAICachesOnlyTheFixedText(
            await SendToOpenAIAsync(connection, retry: replaceRetrying, streaming));
    }

    /// <summary>The instructions, and each block they should become. A block that starts with * is cached.</summary>
    [Theory]
    [InlineData("A" + Marker + "B", "*A", "*B")]
    [InlineData("A" + Marker, "*A")]
    [InlineData("A" + Marker + " \n", "*A")]
    [InlineData(Marker + "B", "*B")]
    [InlineData(" \n" + Marker + "B", "*B")]
    [InlineData(Marker)]
    [InlineData("A" + Marker + "B" + Marker + "C", "*A", "*BC")]
    [InlineData("A" + Marker + Marker, "*A")]
    [InlineData("A" + Marker + Nested + "B", "*A", "*B")]
    [InlineData("A", "*A")]
    public async Task ChatCall_ClaudeDirect_SplitsAtTheFirstMarker_AndSendsNoBlankText(
        string instructions, params string[] expected)
    {
        foreach (var streaming in new[] { false, true })
        {
            var body = await SendToClaudeDirectAsync(
                [new ChatMessage(ChatRole.User, "hi")],
                new ChatOptions { Instructions = instructions }, streaming);

            Describe(body).Should().Equal(expected);
            JsonNode.Parse(body)!.AsObject().ContainsKey("system").Should().Be(
                expected.Length > 0, "an empty system prompt must be left out");
        }
    }

    [Theory]
    [InlineData("A", false)]
    [InlineData("A", true)]
    [InlineData("A" + Marker + "B", false)]
    [InlineData("A" + Marker + "B", true)]
    public async Task ChatCall_ClaudeDirect_WithTextThatHasItsOwnProperties_DoesNotChangeThem(
        string prompt, bool streaming)
    {
        // Agents reuse their messages, so a cache point added to one would stay there.
        var text = new TextContent(prompt) { AdditionalProperties = new() { ["key"] = "value" } };

        var body = await SendToClaudeDirectAsync(
            [new ChatMessage(ChatRole.System, [text]), new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions(), streaming);

        SystemBlocks(body).Should().OnlyContain(b => b.Cached);
        text.Text.Should().Be(prompt);
        text.AdditionalProperties.Should().ContainSingle().Which.Key.Should().Be("key");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ChatCall_ClaudeDirect_MarkerInTheConversation_IsLeftAlone(bool caching, bool streaming)
    {
        // Someone can type the marker, or a tool can return it. That is conversation, not instructions.
        var body = await SendToClaudeDirectAsync(
            [
                new ChatMessage(ChatRole.User, Marker),
                new ChatMessage(ChatRole.Assistant,
                    [new TextContent(Marker), new FunctionCallContent("call-1", "tool", new Dictionary<string, object?>())]),
                new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call-1", Marker)])
            ],
            new ChatOptions { Instructions = "A" + Marker }, streaming, caching);

        var json = JsonNode.Parse(body)!;
        json["system"]!.ToJsonString().Should().NotContain(MarkerId);
        json["messages"]!.ToJsonString().Split(MarkerId).Should().HaveCount(4, "all three messages must keep it");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatCall_ClaudeDirect_WithALaterSystemMessageAndTools_UsesThreeCachePoints(bool streaming)
    {
        // Claude allows four. Only the end of the fixed text, the end of the prompt and the last tool use one.
        var body = await SendToClaudeDirectAsync(
            [new ChatMessage(ChatRole.User, "hi"), new ChatMessage(ChatRole.System, "C")],
            new ChatOptions
            {
                Instructions = $"A{Marker}B",
                Tools = [AIFunctionFactory.Create(() => "sunny", "weather"), AIFunctionFactory.Create(() => 1, "count")]
            },
            streaming);

        Describe(body).Should().Equal("*A", "B", "*C");
        JsonNode.Parse(body)!["tools"]!.AsArray().Select(t => t!["cache_control"] is not null)
            .Should().Equal(false, true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatCall_ClaudeDirect_WithTheMarkerInALaterMessage_CachesUpToIt(bool streaming)
    {
        var body = await SendToClaudeDirectAsync(
            [new ChatMessage(ChatRole.System, $"B{Marker}C"), new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Instructions = "A" }, streaming);

        Describe(body).Should().Equal("A", "*B", "*C");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatCall_ClaudeDirect_WithMarkersInTwoTexts_SplitsOnlyTheFirst(bool streaming)
    {
        var body = await SendToClaudeDirectAsync(
            [new ChatMessage(ChatRole.System, $"C{Marker}D"), new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Instructions = $"A{Marker}B" }, streaming);

        Describe(body).Should().Equal("*A", "B", "*CD");
    }

    [Theory]
    [InlineData("A" + Marker + "\nB", false, "A\nB")]
    [InlineData("A" + Marker + "\nB", true, "A\nB")]
    [InlineData(Marker, false)]
    [InlineData(Marker, true)]
    public async Task ChatCall_ClaudeDirect_WithCachingOff_RemovesTheMarker_AndCachesNothing(
        string instructions, bool streaming, params string[] expected)
    {
        var body = await SendToClaudeDirectAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Instructions = instructions }, streaming, caching: false);

        Describe(body).Should().Equal(expected);
    }

    [Theory]
    [InlineData("A" + Marker + "\nB", false, "A\nB")]
    [InlineData("A" + Marker + "\nB", true, "A\nB")]
    [InlineData(Marker, false)]
    [InlineData(Marker, true)]
    public async Task ChatCall_ClaudeDirect_WithTheCallersOwnRequest_RemovesTheMarker_AndAddsNoCachePoints(
        string instructions, bool streaming, params string[] expected)
    {
        // The caller may already have used all four.
        var body = await SendToClaudeDirectAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions
            {
                Instructions = instructions,
                RawRepresentationFactory = _ => new MessageCreateParams
                {
                    Model = CapturedConnection.Model, MaxTokens = 100, Messages = []
                }
            },
            streaming);

        Describe(body).Should().Equal(expected);
        ((int?)JsonNode.Parse(body)!["max_tokens"]).Should().Be(100);
    }

    /// <summary>Sends one call, and returns the body of its request.</summary>
    private static async Task<string> SendToOpenAIAsync(CapturedConnection connection, bool retry, bool streaming)
    {
        var before = connection.Bodies.Count;
        var chat = retry
            ? await connection.Factory.GetChatClientAsync(
                AIAgentFrameworkClientType.OpenAI, CapturedConnection.Model)
            : await connection.Factory.GetChatClientWithoutProviderRetryAsync(
                AIAgentFrameworkClientType.OpenAI, CapturedConnection.Model);

        var error = await SendAsync(chat, [new ChatMessage(ChatRole.User, "hi")], new ChatOptions
        {
            Instructions = $"{CapturedConnection.Stable}{Marker}\n{CapturedConnection.Turn}"
        }, streaming);

        return connection.Bodies.Skip(before).Should()
            .ContainSingle("the call must send one request, but got {0}", error).Subject;
    }

    private static async Task<string> SendToClaudeDirectAsync(
        IReadOnlyList<ChatMessage> messages, ChatOptions options, bool streaming, bool caching = true)
    {
        using var connection = new CapturedConnection(AIAgentFrameworkClientType.AnthropicDirect);
        connection.Framework.EnablePromptCaching = caching;
        var chat = await connection.Factory.GetChatClientWithoutProviderRetryAsync(
            AIAgentFrameworkClientType.AnthropicDirect, CapturedConnection.Model);

        var error = await SendAsync(chat, messages, options, streaming);

        return connection.Bodies.Should()
            .ContainSingle("the call must send one request, but got {0}", error).Subject;
    }

    private static Task<Exception?> SendAsync(
        IChatClient chat, IReadOnlyList<ChatMessage> messages, ChatOptions? options, bool streaming) =>
        Record.ExceptionAsync(async () =>
        {
            if (streaming)
                await foreach (var _ in chat.GetStreamingResponseAsync(messages, options)) { }
            else
                await chat.GetResponseAsync(messages, options);
        })!;

    /// <summary>
    /// The agent's fixed instructions as sent: <see cref="CapturedConnection.Stable"/>, then the sentence stating its
    /// turn limits (the probe agent has a skill to load, so it has a tool). Both belong to the cached part.
    /// </summary>
    private static readonly string StableInstruction =
        TurnLimitInstruction.AddTo(
            CapturedConnection.Stable,
            new Domain.AI.Agents.TurnLimits(
                new AgentFrameworkConfig().MaxToolRoundsPerRequest, new AgentFrameworkConfig().DefaultTokenBudget));

    private static void AssertOpenAICachesOnlyTheFixedText(string body, string stableText = CapturedConnection.Stable) =>
        Blocks(JsonNode.Parse(body)!["messages"]![0]!["content"]).Should().SatisfyRespectively(
            stable =>
            {
                stable.Text.Should().EndWith(stableText).And.NotContain(CapturedConnection.Turn);
                stable.Cached.Should().BeTrue();
            },
            turn =>
            {
                turn.Text.Should().Contain(CapturedConnection.Turn).And.NotContain(MarkerId);
                turn.Cached.Should().BeFalse();
            });

    private static IEnumerable<string> Describe(string body) =>
        SystemBlocks(body).Select(b => (b.Cached ? "*" : "") + b.Text);

    private static IReadOnlyList<(string Text, bool Cached)> SystemBlocks(string body) =>
        Blocks(JsonNode.Parse(body)!["system"]);

    private static IReadOnlyList<(string Text, bool Cached)> Blocks(JsonNode? content) => content switch
    {
        null => [],
        JsonArray blocks => [.. blocks.Select(b => ((string)b!["text"]!, b["cache_control"] is not null))],
        _ => [((string)content!, false)]
    };
}
