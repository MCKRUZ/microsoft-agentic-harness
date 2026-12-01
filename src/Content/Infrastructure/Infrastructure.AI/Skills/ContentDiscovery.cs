using Application.AI.Common.Exceptions;
using Application.AI.Common.Interfaces.Skills;
using Domain.Common.Helpers;
using Microsoft.Extensions.Logging;

namespace Infrastructure.AI.Skills;

/// <summary>
/// Scans configured roots for manifests. Skills and agents share this, so a rule about what to keep or
/// remove cannot reach only one of them.
/// </summary>
/// <remarks>
/// <para>
/// <b>What happens at a place decides only about the content at that place.</b> When a root or folder
/// cannot be checked right now, or cannot be listed, what was found there last time is put back in its
/// place in the scan. One that is gone or refused is never visited, so nothing there is put back. A
/// manifest that can be read but not used is never replaced by its old version.
/// </para>
/// <para>
/// <b>Two paths.</b> A listing gives real paths, which are the ones opened. Each folder is also
/// remembered as it was reached from its root. Before anything is put back, both are checked again,
/// because either could lead outside the sandbox by now. A refusal always wins.
/// </para>
/// </remarks>
/// <typeparam name="T">What is read from each manifest.</typeparam>
internal abstract class ContentDiscovery<T>
    where T : class
{
    private const int MaxSearchDepth = 3;

    private readonly string _manifestName;

    /// <summary>Initializes a new instance of the <see cref="ContentDiscovery{T}"/> class.</summary>
    /// <param name="reader">Sandboxed reader that every question about a path goes through.</param>
    /// <param name="logger">Receives everything that is skipped, refused or kept.</param>
    /// <param name="manifestName">The file that marks a folder as one item.</param>
    private protected ContentDiscovery(ISkillFileReader reader, ILogger logger, string manifestName)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(logger);

        Reader = reader;
        Logger = logger;
        _manifestName = manifestName;
    }

    /// <summary>Sandboxed reader that every question about a path goes through.</summary>
    private protected ISkillFileReader Reader { get; }

    /// <summary>Receives everything that is skipped, refused or kept.</summary>
    private protected ILogger Logger { get; }

    /// <summary>Scans the roots. Changes nothing but the result, so a failed scan has no effect.</summary>
    /// <param name="roots">The configured roots, in order. Repeated ones are scanned once.</param>
    /// <param name="previous">The last scan that worked.</param>
    /// <exception cref="SkillPathRefusedException">
    /// A path is refused, and <see cref="StopsAtRefusal"/> is <see langword="true"/>.
    /// </exception>
    public ContentScan<T> Scan(IEnumerable<ContentRoot> roots, ContentScan<T> previous)
    {
        var entries = new List<ContentEntry<T>>();
        var missing = new HashSet<string>(PathScope.Comparer);
        foreach (var (path, state) in roots.DistinctBy(root => root.Path, PathScope.Comparer))
        {
            var wasMissing = previous.MissingRoots.Contains(path);
            var root = new RootScan(
                path, [.. previous.Entries.Where(entry => PathScope.Comparer.Equals(entry.Root, path))], entries);

            if (state is ContentRootState.Available)
                ScanFolder(root, "", path, depth: 0);
            else if (state is ContentRootState.Unavailable || (state is ContentRootState.Missing && !wasMissing))
                KeepAllIn(root, "");

            if (state is ContentRootState.Missing || (state is ContentRootState.Unavailable && wasMissing))
                missing.Add(path);
        }

        return new ContentScan<T>(entries, missing);
    }

    /// <summary>Whether a refused path ends the whole scan, or only leaves out the content there.</summary>
    protected abstract bool StopsAtRefusal { get; }

    /// <summary>Reads one item. Returns <see langword="null"/> when the manifest has no id.</summary>
    /// <param name="manifest">The manifest's path.</param>
    /// <param name="directory">The folder to read from.</param>
    /// <param name="spelledDirectory">The same folder, as it was reached from its root. Never open it.</param>
    /// <exception cref="SkillPathUnavailableException">
    /// Part of the item cannot be read right now, so the last good version is kept.
    /// </exception>
    protected abstract T? Read(string manifest, string directory, string spelledDirectory);

    /// <summary>
    /// Returns any paths besides its own manifest's that an item depends on, as they were read and as they
    /// were reached. The item is put back only when neither these nor its manifest's paths are refused.
    /// </summary>
    /// <param name="item">The item that could be put back.</param>
    /// <param name="spelledDirectory">As for <see cref="Read"/>.</param>
    protected virtual IEnumerable<string> OtherPathsTo(T item, string spelledDirectory) => [];

    /// <summary>Whether an item would still be read the same way, as far as can be told without reading it.</summary>
    /// <param name="item">The item that could be put back.</param>
    /// <param name="spelledDirectory">As for <see cref="Read"/>.</param>
    protected virtual bool IsCurrent(T item, string spelledDirectory) => true;

    /// <param name="Path">The root being scanned.</param>
    /// <param name="Previous">What the last scan found or kept under it.</param>
    /// <param name="Entries">Receives what this scan finds or keeps.</param>
    private sealed record RootScan(
        string Path, IReadOnlyList<ContentEntry<T>> Previous, List<ContentEntry<T>> Entries);

    private void ScanFolder(RootScan root, string folder, string directory, int depth)
    {
        if (depth > MaxSearchDepth)
            return;

        var manifest = Path.Combine(directory, _manifestName);
        if (HasManifest(root, folder, manifest) is not { } hasManifest)
            return;

        // A folder with a manifest is one item, so nothing below it is scanned.
        if (hasManifest)
        {
            Add(root, folder, directory, manifest);
            return;
        }

        foreach (var child in List(root, folder, directory))
            ScanFolder(root, Path.Join(folder, Path.GetFileName(child)), child, depth + 1);
    }

    /// <summary>Returns <see langword="null"/> when the folder must be skipped.</summary>
    private bool? HasManifest(RootScan root, string folder, string manifest)
    {
        try
        {
            return Reader.FileExists(manifest);
        }
        catch (ArgumentException ex)
        {
            LogRejected(ex, manifest);
        }
        catch (SkillPathRefusedException ex) when (!StopsAtRefusal)
        {
            LogRefused(ex, manifest);
        }
        catch (Exception ex) when (ex is not SkillPathRefusedException)
        {
            Logger.LogError(ex, "Skipping a folder that cannot be checked right now: {Path}", manifest);
            KeepAllIn(root, folder);
        }

        return null;
    }

    private void Add(RootScan root, string folder, string directory, string manifest)
    {
        try
        {
            if (Read(manifest, directory, Path.Join(root.Path, folder)) is not { } item)
                return;

            root.Entries.Add(new ContentEntry<T>(root.Path, folder, manifest, item));
            Logger.LogDebug("Discovered {Path}", manifest);
        }
        catch (SkillPathUnavailableException ex)
        {
            Logger.LogError(ex, "Skipping content that cannot be checked right now: {Path}", manifest);
            Keep(root, entry => PathScope.Comparer.Equals(entry.Folder, folder), manifest);
        }
        catch (SkillPathRefusedException ex) when (!StopsAtRefusal)
        {
            LogRefused(ex, manifest);
        }
        catch (Exception ex) when (ex is not SkillPathRefusedException)
        {
            Logger.LogWarning(ex, "Failed to parse {Path}", manifest);
        }
    }

    // The reader leaves out every child the sandbox refuses, so a link cannot lead the scan outside it.
    private IReadOnlyList<string> List(RootScan root, string folder, string directory)
    {
        try
        {
            return Reader.EnumerateDirectories(directory);
        }
        catch (ArgumentException ex)
        {
            LogRejected(ex, directory);
        }
        catch (SkillPathRefusedException ex) when (!StopsAtRefusal)
        {
            LogRefused(ex, directory);
        }
        catch (Exception ex) when (ex is not SkillPathRefusedException)
        {
            Logger.LogWarning(ex, "Could not enumerate directory: {Path}", directory);
            KeepAllIn(root, folder);
        }

        return [];
    }

    private void KeepAllIn(RootScan root, string folder) =>
        Keep(
            root,
            entry => folder.Length == 0 || PathScope.IsSameOrUnderNormalized(entry.Folder, folder),
            Path.Join(root.Path, folder));

    private void Keep(RootScan root, Func<ContentEntry<T>, bool> isThere, string place)
    {
        var kept = root.Previous.Where(isThere).Where(CanKeep).ToList();
        if (kept.Count == 0)
            return;

        Logger.LogWarning(
            "Keeping {Count} item(s) from the last scan, because they have not been shown to be deleted: {Path}",
            kept.Count, place);
        root.Entries.AddRange(kept);
    }

    private bool CanKeep(ContentEntry<T> entry)
    {
        var directory = Path.Join(entry.Root, entry.Folder);
        string[] manifestPaths = [Path.Join(directory, _manifestName), entry.Manifest];
        return !manifestPaths.Concat(OtherPathsTo(entry.Item, directory)).Any(IsRefused)
            && IsCurrent(entry.Item, directory);
    }

    // Asked only to find out whether the path is refused. Whether the file is there does not matter.
    private bool IsRefused(string path)
    {
        try
        {
            Reader.FileExists(path);
            return false;
        }
        catch (SkillPathUnavailableException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            // One bad setting can make every path look like this, so on its own it removes nothing.
            return false;
        }
        catch (SkillPathRefusedException ex)
        {
            LogRefused(ex, path);
            return true;
        }
    }

    // The sandbox rejects a path with traversal sequences or shell metacharacters ("R;D", "v1..2"). Its
    // answer never changes, so keeping anything because of it would stop real deletions being recorded.
    private void LogRejected(Exception ex, string path) =>
        Logger.LogWarning(ex, "Skipping a path the sandbox cannot validate: {Path}", path);

    // An error, because a path that leads outside the content roots is a boundary violation to
    // investigate, not an ordinary bad entry.
    private void LogRefused(Exception ex, string path) =>
        Logger.LogError(ex, "Discovery refused a path outside the skill content roots: {Path}", path);
}
