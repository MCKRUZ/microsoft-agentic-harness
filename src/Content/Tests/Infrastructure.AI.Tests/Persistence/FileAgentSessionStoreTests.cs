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
    private readonly TempDirectory _temp = new();
    private readonly AIAgent _agent = new ChatClientAgent(Mock.Of<IChatClient>());

    private readonly string _root;

    // A folder that does not exist yet, as on a session's first turn: the store must create it, not assume it.
    public FileAgentSessionStoreTests() => _root = Path.Combine(_temp.Path, "sessions");

    public void Dispose() => _temp.Dispose();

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
    public async Task DeleteSessionAsync_SavedSessionDeletedTwice_RemovesItWithoutError()
    {
        var store = new FileAgentSessionStore(_root);
        await store.SaveSessionAsync(_agent, Key("conv-1"), await SessionWithConversation("remote-1"));

        await store.DeleteSessionAsync(_agent, Key("conv-1"));
        var again = async () => await store.DeleteSessionAsync(_agent, Key("conv-1"));

        await again.Should().NotThrowAsync();
        (await store.GetSessionAsync(_agent, Key("conv-1"))).Should().BeNull();
    }

    [Fact]
    public async Task DeleteSessionAsync_BeforeAnySave_Succeeds()
    {
        // A conversation can be deleted before it was ever saved, when the store's folder does not exist yet. The
        // AgentSessionStore contract treats a missing session as a no-op.
        var store = new FileAgentSessionStore(_root);

        var delete = async () => await store.DeleteSessionAsync(_agent, Key("never-saved"));

        await delete.Should().NotThrowAsync();
    }

    [Fact]
    public async Task DeleteSessionsNotSavedSince_OldSession_IsDeletedAndARecentOneKept()
    {
        var store = new FileAgentSessionStore(_root);
        await store.SaveSessionAsync(_agent, Key("old"), await SessionWithConversation("old"));
        File.SetLastWriteTimeUtc(Directory.GetFiles(_root).Single(), DateTime.UtcNow.AddDays(-100));
        await store.SaveSessionAsync(_agent, Key("recent"), await SessionWithConversation("recent"));

        var result = store.DeleteSessionsNotSavedSince(DateTimeOffset.UtcNow.AddDays(-90), CancellationToken.None);

        result.Should().Be(new FileAgentSessionStore.SweepResult(Deleted: 1, Skipped: 0));
        (await store.GetSessionAsync(_agent, Key("old"))).Should().BeNull();
        Marker(await store.GetSessionAsync(_agent, Key("recent"))).Should().Be("recent");
    }

    [Fact]
    public void DeleteSessionsNotSavedSince_OldFilesItDidNotWrite_AreKept_AndAnOldLeftoverTempFileGoes()
    {
        // The root may hold other content: only names this store gives its files are ever deleted.
        Directory.CreateDirectory(_root);
        var hash = new string('b', 64);
        var leftover = Path.Combine(_root, $"{hash}.json.{new string('c', 32)}.tmp");
        var foreign = new[] { Path.Combine(_root, "notes.json"), Path.Combine(_root, hash + ".txt") };
        foreach (var file in foreign.Append(leftover))
        {
            File.WriteAllText(file, "{}");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-100));
        }

        var result = new FileAgentSessionStore(_root).DeleteSessionsNotSavedSince(DateTimeOffset.UtcNow.AddDays(-90), CancellationToken.None);

        result.Deleted.Should().Be(1);
        File.Exists(leftover).Should().BeFalse();
        foreign.Should().OnlyContain(f => File.Exists(f));
    }

    [Fact]
    public void DeleteSessionsNotSavedSince_OneFileCannotBeDeleted_TheOthersStillGo()
    {
        // A reader holding one expired file open (on Windows, without FileShare.Delete) must not stop the sweep: the
        // file it could not delete waits for the next one, the rest go now.
        Directory.CreateDirectory(_root);
        var held = Path.Combine(_root, new string('d', 64) + ".json");
        var free = Path.Combine(_root, new string('e', 64) + ".json");
        foreach (var file in new[] { held, free })
        {
            File.WriteAllText(file, "{}");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-100));
        }

        using var reader = new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read);
        var result = new FileAgentSessionStore(_root).DeleteSessionsNotSavedSince(DateTimeOffset.UtcNow.AddDays(-90), CancellationToken.None);

        File.Exists(free).Should().BeFalse();
        // Elsewhere an open file can be deleted, so only Windows shows the skip; there it must be counted, not lost.
        result.Should().Be(OperatingSystem.IsWindows()
            ? new FileAgentSessionStore.SweepResult(Deleted: 1, Skipped: 1)
            : new FileAgentSessionStore.SweepResult(Deleted: 2, Skipped: 0));
    }

    [Fact]
    public void DeleteSessionsNotSavedSince_RootNotCreatedYet_DeletesNothing()
    {
        new FileAgentSessionStore(_root).DeleteSessionsNotSavedSince(DateTimeOffset.UtcNow, CancellationToken.None).Should().Be(default(FileAgentSessionStore.SweepResult));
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
