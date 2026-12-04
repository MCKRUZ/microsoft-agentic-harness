namespace Infrastructure.AI.Skills;

/// <summary>A configured skill or agent root, and what is known about it.</summary>
/// <param name="Path">
/// The root as an absolute path. Open it only when <paramref name="State"/> is
/// <see cref="ContentRootState.Available"/>. Otherwise even opening it could contact wherever it leads.
/// </param>
/// <param name="State">Whether the root may be opened, and why not.</param>
internal sealed record ContentRoot(string Path, ContentRootState State)
{
    /// <summary>Returns the paths of the only roots that may be opened or watched, in order.</summary>
    /// <param name="roots">Every configured root.</param>
    public static IReadOnlyList<string> AvailablePaths(IEnumerable<ContentRoot> roots) =>
        [.. roots.Where(root => root.State is ContentRootState.Available).Select(root => root.Path)];
}
