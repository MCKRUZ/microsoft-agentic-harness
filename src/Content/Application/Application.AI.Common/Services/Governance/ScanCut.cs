using Application.AI.Common.Interfaces.Governance;

namespace Application.AI.Common.Services.Governance;

/// <summary>
/// The cut a caller makes to text before sanitizing it, so the sanitizer chain scans a bounded amount
/// of attacker-influenced text, without leaving the first half of a pair the chain's rules need whole.
/// </summary>
/// <remarks>
/// <para>
/// Some sanitizer rules act only on text between an opening and a closing marker: a markdown comment
/// holding a directive word, or a private key from its BEGIN header to its END marker. A cut that
/// lands between the two removes the closer, and the rule then sees nothing to act on, so the first
/// half would pass through. After cutting, this asks the chain
/// (<see cref="ICompositeResponseSanitizer.FindUnclosedOpener"/>) for the earliest opener whose closer
/// is gone, and cuts again just before it.
/// </para>
/// <para>
/// The chain judges the cut text before any sanitizer has changed it, where every closer the cut kept
/// is still intact. Text that was not cut is returned unchanged and never judged here: whatever it
/// holds is left to the chain, exactly as it would be with no cut at all.
/// </para>
/// <para>
/// The second cut is not reported as a finding. It cannot tell a hostile comment or a real key from an
/// ordinary pair the cut happened to split; what it removes lies past a cut the caller already chose to
/// make, and the caller's own truncation marker or flag reports that cut.
/// </para>
/// </remarks>
public static class ScanCut
{
    /// <summary>
    /// Cuts <paramref name="text"/> to at most <paramref name="ceiling"/> characters (marker included),
    /// as <see cref="BoundedText.Cap"/> does, then cuts again before any opener whose closer the cut
    /// removed.
    /// </summary>
    /// <param name="text">The raw text about to be sanitized.</param>
    /// <param name="ceiling">The maximum total length of the result, inclusive of <paramref name="marker"/>.</param>
    /// <param name="marker">
    /// Appended when a cut occurs, after the second cut if there is one. Dropped when
    /// <paramref name="ceiling"/> is not larger than the marker, as <see cref="BoundedText.Cap"/> does.
    /// </param>
    /// <param name="sanitizer">The chain that will sanitize the result, asked where an unclosed opener starts.</param>
    /// <param name="toolName">Optional tool name, passed to the chain to label a regex timeout.</param>
    /// <returns>
    /// The (possibly cut) text, and whether <paramref name="text"/> was cut. An index the chain returns
    /// outside the cut text names no place in it and is ignored.
    /// </returns>
    public static (string Text, bool Truncated) Cap(
        string text, int ceiling, string marker, ICompositeResponseSanitizer sanitizer, string? toolName = null)
    {
        if (text.Length <= ceiling)
            return (text, false);

        var keepsMarker = ceiling > marker.Length;
        var (kept, _) = BoundedText.Cap(text, keepsMarker ? ceiling - marker.Length : ceiling, string.Empty);
        if (sanitizer.FindUnclosedOpener(kept, toolName) is int opener && opener >= 0 && opener < kept.Length)
            kept = kept[..opener];

        return (keepsMarker ? kept + marker : kept, true);
    }
}
