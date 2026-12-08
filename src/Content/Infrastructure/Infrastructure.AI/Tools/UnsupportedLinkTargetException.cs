namespace Infrastructure.AI.Tools;

/// <summary>
/// Thrown for a link that was read, but that the sandbox cannot be sure it would follow the way Windows
/// does: its kind is not supported, its data is malformed, or its target could be read in two ways.
/// </summary>
/// <remarks>
/// Separate from other read failures because trying again later cannot help. The link has to be
/// refused, not treated as content that is unavailable for now.
/// </remarks>
internal sealed class UnsupportedLinkTargetException : IOException
{
    /// <summary>Initializes a new instance of the <see cref="UnsupportedLinkTargetException"/> class.</summary>
    public UnsupportedLinkTargetException()
        : base("The link's target is not one the sandbox can follow safely.")
    {
    }
}
