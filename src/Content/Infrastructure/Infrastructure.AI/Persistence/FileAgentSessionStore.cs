using System.Text;
using System.Text.Json;
using Domain.Common.Helpers;
using Microsoft.Agents.AI;

namespace Infrastructure.AI.Persistence;

/// <summary>
/// An <see cref="AgentSessionStore"/> that keeps each serialized <see cref="AgentSession"/> as one JSON file under a
/// root directory, so the conversation state lives wherever that directory lives and goes when it goes.
/// </summary>
/// <remarks>
/// <para>
/// FoundryHost roots it in the Foundry session's own <c>$HOME</c>: deleting the session through Foundry's session API
/// then deletes the conversation state with everything else, and the session files API exports it. Agent Framework's
/// default <c>FoundryAgentSessionStore</c> keeps it in a project-wide state store instead, which session deletion does
/// not reach (items expire 30 days after their last write). Agent Framework 1.29 removed the file-system store it used
/// to ship, so the host keeps this one.
/// </para>
/// <para>
/// Each file is named by a SHA-256 hash of the session id and every partition on the key, including the agent and,
/// in Foundry, the calling user. The name therefore carries no caller-supplied text, cannot leave the root, and differs
/// for the same conversation id under a different user. Saves write a temporary file and rename it over the
/// destination, so a reader never sees a partly written session; the last save wins.
/// </para>
/// </remarks>
public sealed class FileAgentSessionStore : AgentSessionStore
{
    /// <summary>
    /// Initializes a new instance of the <see cref="FileAgentSessionStore"/> class.
    /// </summary>
    /// <param name="rootDirectory">The directory session files are written to; it is created on the first save.</param>
    /// <exception cref="ArgumentException"><paramref name="rootDirectory"/> is null, empty or whitespace.</exception>
    public FileAgentSessionStore(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        RootDirectory = Path.GetFullPath(rootDirectory);
    }

    /// <summary>Gets the full path of the directory session files are written to.</summary>
    public string RootDirectory { get; }

    /// <inheritdoc />
    public override async ValueTask SaveSessionAsync(
        AIAgent agent,
        AgentSessionStoreKey key,
        AgentSession session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(session);

        var serialized = await agent.SerializeSessionAsync(session, cancellationToken: cancellationToken).ConfigureAwait(false);
        var path = GetSessionPath(key);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";

        Directory.CreateDirectory(RootDirectory);
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var writer = new Utf8JsonWriter(stream))
            {
                serialized.WriteTo(writer);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    /// <inheritdoc />
    public override async ValueTask<AgentSession?> GetSessionAsync(
        AIAgent agent,
        AgentSessionStoreKey key,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(key);

        FileStream stream;
        try
        {
            // FileShare.Delete lets a concurrent save rename its file over this one on Windows while it is read.
            stream = new FileStream(GetSessionPath(key), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Never saved, deleted meanwhile, or the folder is not created yet: the contract answers null.
            return null;
        }

        await using (stream.ConfigureAwait(false))
        {
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            return await agent.DeserializeSessionAsync(document.RootElement.Clone(), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public override ValueTask DeleteSessionAsync(
        AIAgent agent,
        AgentSessionStoreKey key,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(key);

        // The contract treats a missing session as a no-op. File.Delete already ignores a missing file, but throws when
        // the folder is missing, as it is until the first save.
        try
        {
            File.Delete(GetSessionPath(key));
        }
        catch (DirectoryNotFoundException)
        {
        }

        return ValueTask.CompletedTask;
    }

    private string GetSessionPath(AgentSessionStoreKey key) => Path.Combine(RootDirectory, HashKey(key) + ".json");

    /// <summary>
    /// Hashes an unambiguous encoding of the key: every part is length-prefixed and the partitions are sorted by name,
    /// so two different keys never encode to the same text.
    /// </summary>
    private static string HashKey(AgentSessionStoreKey key)
    {
        var encoded = new StringBuilder();
        Append(encoded, key.SessionId);
        foreach (var (name, value) in (key.Partitions ?? new Dictionary<string, string>()).OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            Append(encoded, name);
            Append(encoded, value);
        }

        return Sha256HexPrefixHelper.Compute(encoded.ToString(), hexLength: 64);
    }

    private static void Append(StringBuilder encoded, string part) => encoded.Append(part.Length).Append(':').Append(part);
}
