using FluentAssertions;
using Infrastructure.AI.Persistence;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests.Persistence;

/// <summary>
/// Tests for <see cref="FileAgentSessionStore"/>: FoundryHost keeps conversation state in the Foundry session's own
/// <c>$HOME</c> through it, so that deleting the session erases the state and the session files API exports it.
/// </summary>
public sealed class FileAgentSessionStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "file-session-store-" + Guid.NewGuid().ToString("N"));
    private readonly AIAgent _agent = new ChatClientAgent(Mock.Of<IChatClient>());

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static AgentSessionStoreKey Key(string sessionId, string user = "user-a") =>
        new AgentSessionStoreKey(sessionId).WithPartition(AgentSessionStoreKey.AgentIdPartitionName, "agent").WithPartition("user", user);

    private async Task<AgentSession> SessionWithConversation(string marker)
    {
        var session = await _agent.CreateSessionAsync();
        session.StateBag.SetValue("marker", marker);
        return session;
    }

    private static string? Marker(AgentSession? session) => session?.StateBag.GetValue<string>("marker");

    [Fact]
    public async Task GetSessionAsync_AfterSave_ReturnsTheSavedSession()
    {
        var store = new FileAgentSessionStore(_root);
        await store.SaveSessionAsync(_agent, Key("conv-1"), await SessionWithConversation("remote-1"));

        var loaded = await store.GetSessionAsync(_agent, Key("conv-1"));

        Marker(loaded).Should().Be("remote-1");
    }

    [Fact]
    public async Task SaveSessionAsync_SameKeyTwice_KeepsTheLatest()
    {
        var store = new FileAgentSessionStore(_root);
        await store.SaveSessionAsync(_agent, Key("conv-1"), await SessionWithConversation("first"));
        await store.SaveSessionAsync(_agent, Key("conv-1"), await SessionWithConversation("second"));

        var loaded = await store.GetSessionAsync(_agent, Key("conv-1"));

        Marker(loaded).Should().Be("second");
    }

    [Fact]
    public async Task GetSessionAsync_NothingSaved_ReturnsNull()
    {
        var store = new FileAgentSessionStore(_root);

        var loaded = await store.GetSessionAsync(_agent, Key("never-saved"));

        loaded.Should().BeNull();
    }

    [Fact]
    public async Task GetSessionAsync_SameConversationIdForAnotherUser_ReturnsNull()
    {
        // The user partition is part of the file name: a caller who knows another person's conversation id still
        // reaches only their own file.
        var store = new FileAgentSessionStore(_root);
        await store.SaveSessionAsync(_agent, Key("conv-1", user: "user-a"), await SessionWithConversation("remote-1"));

        var loaded = await store.GetSessionAsync(_agent, Key("conv-1", user: "user-b"));

        loaded.Should().BeNull();
    }

    [Fact]
    public async Task DeleteSessionAsync_SavedSession_RemovesIt_AndASecondDeleteSucceeds()
    {
        var store = new FileAgentSessionStore(_root);
        await store.SaveSessionAsync(_agent, Key("conv-1"), await SessionWithConversation("remote-1"));

        await store.DeleteSessionAsync(_agent, Key("conv-1"));
        var again = async () => await store.DeleteSessionAsync(_agent, Key("conv-1"));

        await again.Should().NotThrowAsync();
        (await store.GetSessionAsync(_agent, Key("conv-1"))).Should().BeNull();
    }

    [Fact]
    public async Task SaveSessionAsync_KeyWithPathCharacters_WritesOneFileDirectlyUnderTheRoot()
    {
        // The file name is a hash, so neither a conversation id with path separators nor a user id ends up in the
        // file system, and no temporary file is left behind.
        var store = new FileAgentSessionStore(_root);
        await store.SaveSessionAsync(_agent, Key("../../escape", user: "someone@example.com"), await SessionWithConversation("remote-1"));

        var files = Directory.GetFiles(_root, "*", SearchOption.AllDirectories);

        files.Should().ContainSingle().Which.Should().MatchRegex(@"[\\/][0-9a-f]{64}\.json$")
            .And.StartWith(Path.GetFullPath(_root));
    }
}
