namespace Infrastructure.AI.Skills;

/// <summary>Everything one scan found or kept, which the next scan needs.</summary>
/// <typeparam name="T">What is read from each manifest.</typeparam>
/// <param name="Entries">
/// The manifests, in the order of the roots and then of the scan. More than one can have the same id.
/// </param>
/// <param name="MissingRoots">
/// The roots that have been missing and not available since. Content is kept the first time only.
/// </param>
internal sealed record ContentScan<T>(
    IReadOnlyList<ContentEntry<T>> Entries, IReadOnlySet<string> MissingRoots)
{
    /// <summary>What is known before the first scan.</summary>
    public static ContentScan<T> Empty { get; } = new([], new HashSet<string>());
}
