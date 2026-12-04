namespace Application.AI.Common.Interfaces.Tools;

/// <summary>
/// Says which allowed base folder an <see cref="IFileSystemService"/> resolves a relative path under, so that code
/// reading a record of its calls can resolve their paths exactly as the service did.
/// </summary>
/// <remarks>
/// <para>
/// An <see cref="IFileSystemService"/> may implement this as well. It is a separate interface so that a consumer's own
/// file service is not required to. Code that needs it checks for it on the registered service, and must treat its
/// absence as "unknown", never fall back to a guess.
/// </para>
/// <para>
/// Answering never reads or changes a file's content, but it may check whether a path exists, because that can decide
/// which base folder wins. It never contacts a place the service itself would refuse.
/// </para>
/// </remarks>
public interface IFileSystemBaseFolderLocator
{
    /// <summary>
    /// Returns the base folder that <paramref name="relativePath"/> would be resolved under now, as an absolute path in
    /// the form it was configured: a relative setting made absolute the way the service made it, links not resolved.
    /// </summary>
    /// <param name="relativePath">A path as a caller gave it, not rooted.</param>
    /// <returns>
    /// The base folder, or null when the path is rooted, blank, refused by the service's path rule, or no base folder
    /// is usable.
    /// </returns>
    string? FindBaseFolder(string relativePath);
}
