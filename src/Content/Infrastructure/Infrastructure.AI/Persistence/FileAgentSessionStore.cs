using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Domain.Common.Compliance;
using Domain.Common.Helpers;
using Infrastructure.AI.Helpers;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;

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
[PersonalDataStore(
    "Agent Framework session state, one JSON file per conversation under the root folder (FoundryHost: $HOME/.checkpoints in the Foundry session). It can hold the conversation's messages, including tool calls and results. Unkeyed: a file name is a one-way hash of the conversation id and the calling user, so one person's files can be found only from their conversation ids. A file nothing has saved for AI:Conversations:AgentSessionRetention (90 days by default) is deleted. The store exports nothing; in Foundry, deleting the session removes its $HOME with the files and the session files API copies them.",
    PersonalDataCategories.ConversationContent | PersonalDataCategories.ToolInputsAndOutputs | PersonalDataCategories.Identifiers,
    PersonalDataKey.Unkeyed,
    RetentionBasis.Configured,
    ErasureSupport.ItemDeleteOnly,
    ExportSupport.NotSupported)]
public sealed class FileAgentSessionStore : AgentSessionStore
{
    /// <summary>The files this store writes: a session file, or a save's temporary file a crash left behind.</summary>
    private static readonly Regex OwnFileName = new(
        @"^[0-9a-f]{64}\.json(\.[0-9a-f]{32}\.tmp)?\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly EnumerationOptions TopLevelNoLinks = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true,
    };

    private readonly ILogger<FileAgentSessionStore> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileAgentSessionStore"/> class.
    /// </summary>
    /// <param name="rootDirectory">The directory session files are written to; it is created on the first save, readable only by its owner on Linux and macOS.</param>
    /// <param name="logger">Warns when a session file is damaged and its conversation starts again.</param>
    /// <exception cref="ArgumentException"><paramref name="rootDirectory"/> is null, empty or whitespace.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="logger"/> is null.</exception>
    public FileAgentSessionStore(string rootDirectory, ILogger<FileAgentSessionStore> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ArgumentNullException.ThrowIfNull(logger);
        RootDirectory = Path.GetFullPath(rootDirectory);
        _logger = logger;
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

        OwnerOnlyDirectoryHelper.Create(RootDirectory);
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
    /// <remarks>
    /// A file that was read but cannot be decoded answers <see langword="null"/> with a warning, so the conversation starts
    /// again and the turn's save replaces the file; otherwise it would fail every turn until the retention sweep removed
    /// it. A file that cannot be opened, or a cancelled read, still throws: that file may hold a good conversation. The
    /// whole file is parsed here, so broken JSON anywhere in it is caught. Each state value inside it, the chat history
    /// among them, is decoded only when the turn first uses it, so a value that is valid JSON of the wrong shape (a hand
    /// edit, or a framework release that changes its format) still fails inside the turn.
    /// </remarks>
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
            try
            {
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

                // The agent rejects any other JSON kind with an ArgumentException, too broad a type to catch safely.
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    LogDamagedFile(stream.Name, $"the file holds a JSON {document.RootElement.ValueKind}, not an object");
                    return null;
                }

                return await agent.DeserializeSessionAsync(document.RootElement.Clone(), cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (JsonException ex)
            {
                LogDamagedFile(stream.Name, ex.LineNumber is { } line
                    ? $"{ex.GetType().Name} at line {line}, byte {ex.BytePositionInLine}"
                    : ex.GetType().Name);
                return null;
            }
        }
    }

    // The reason is built from the error's type and position or the JSON kind, never the exception message, which can
    // quote the file's content; the file name is a hash, not the conversation id or the user.
    private void LogDamagedFile(string path, string reason) =>
        _logger.LogWarning(
            "Session file {SessionFile} could not be read back ({Reason}); the conversation starts again without its earlier state, and the next save replaces the file.",
            Path.GetFileName(path),
            reason);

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

    /// <summary>
    /// Deletes every session file nothing has saved since <paramref name="cutoff"/>, with any temporary file a crashed
    /// save left behind that is as old (#901).
    /// </summary>
    /// <remarks>
    /// Only files this store names, directly in the root folder, and never through a link, so a root that also holds
    /// other content loses none of it. Each file's age is read again just before it is deleted, which narrows, but does
    /// not close, the window in which a save landing at that moment loses its file; the conversation then starts again
    /// without its state, as it would a moment later anyway.
    /// </remarks>
    /// <param name="cutoff">Files last written before this instant are deleted.</param>
    /// <param name="cancellationToken">Stops between files.</param>
    /// <returns>How many expired files were deleted, and how many could not be and wait for the next sweep.</returns>
    public SweepResult DeleteSessionsNotSavedSince(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(RootDirectory))
            return default;

        var deleted = 0;
        var skipped = 0;
        foreach (var file in Directory.EnumerateFiles(RootDirectory, "*", TopLevelNoLinks))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!OwnFileName.IsMatch(Path.GetFileName(file)) || File.GetLastWriteTimeUtc(file) >= cutoff.UtcDateTime)
                continue;

            // Re-read: a save renames a fresh file over this name, and that file must survive.
            if (!File.Exists(file) || File.GetLastWriteTimeUtc(file) >= cutoff.UtcDateTime)
                continue;

            if (TryDelete(file))
                deleted++;
            else
                skipped++;
        }

        return new SweepResult(deleted, skipped);
    }

    /// <summary>What one <see cref="DeleteSessionsNotSavedSince"/> call did.</summary>
    /// <param name="Deleted">Expired files deleted.</param>
    /// <param name="Skipped">
    /// Expired files that could not be deleted (held open by another process, or not deletable by this one); the next
    /// sweep tries them again.
    /// </param>
    public readonly record struct SweepResult(int Deleted, int Skipped);

    // A file another process holds open, or one the process may not delete, waits for the next sweep instead of ending
    // this one.
    private static bool TryDelete(string file)
    {
        try
        {
            File.Delete(file);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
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
