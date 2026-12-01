namespace Infrastructure.AI.Skills;

/// <summary>One manifest that was found, and how it was reached.</summary>
/// <remarks>
/// This is per manifest and not per id, because each place decides only about its own manifests. A link
/// can make the place it was read from different from how it was reached, so both are kept.
/// </remarks>
/// <typeparam name="T">What was read from the manifest.</typeparam>
/// <param name="Root">The <see cref="ContentRoot.Path"/> it was found under.</param>
/// <param name="Folder">
/// Its folder as reached from the root, without following links. Empty when that is the root itself.
/// </param>
/// <param name="Manifest">The path it was read from.</param>
/// <param name="Item">What was read from the manifest.</param>
internal sealed record ContentEntry<T>(string Root, string Folder, string Manifest, T Item);
