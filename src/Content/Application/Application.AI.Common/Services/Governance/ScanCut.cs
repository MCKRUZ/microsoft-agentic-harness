using Application.AI.Common.Interfaces.Governance;

namespace Application.AI.Common.Services.Governance;

/// <summary>
/// Finishes a cut a caller made to text before sanitizing it, so the sanitizer chain scans a bounded
/// amount of attacker-influenced text, without letting the first half of a pair the chain's rules need
/// whole leave in the chain's output.
/// </summary>
/// <remarks>
/// <para>
/// Some sanitizer rules act only on text between an opening and a closing marker: a markdown comment
/// holding a directive word, or a private key from its BEGIN header to its END marker. A cut that lands
/// between the two removes the closer, and the rule then sees nothing to act on, so the first half would
/// pass through. After sanitizing the cut text, the caller passes the chain's output here, which asks
/// the chain (<see cref="ICompositeResponseSanitizer.FindUnclosedOpener"/>) for the earliest opener in
/// that output whose closer is gone, and trims the output just before it.
/// </para>
/// <para>
/// The output is judged, not the raw cut text, because the rules run in sequence and each sees the
/// previous one's rewrite: a stripped invisible character or a redacted key can create a directive word
/// the raw text did not show, and a replacement can swallow a closer the raw text held. Only the output
/// is what actually leaves, so only the output can be judged without predicting what the rules will do.
/// </para>
/// <para>
/// Call this only for text the caller actually cut. Text that was not cut is never judged here: whatever
/// it holds is left to the chain, exactly as it would be with no cut at all. The trim is not reported as
/// a finding: it cannot tell a hostile comment or a real key from an ordinary pair the cut happened to
/// split, and the caller's own truncation marker or flag already reports the cut.
/// </para>
/// </remarks>
public static class ScanCut
{
    /// <summary>
    /// Trims <paramref name="filtered"/> to just before the earliest opener the chain reports as having
    /// lost its closer, and repeats until none is reported.
    /// </summary>
    /// <param name="filtered">The chain's output for text the caller cut before sanitizing.</param>
    /// <param name="sanitizer">The chain that produced <paramref name="filtered"/>.</param>
    /// <param name="toolName">Optional tool name, passed to the chain to label a regex timeout.</param>
    /// <returns>
    /// <paramref name="filtered"/>, trimmed. An index the chain returns outside the text names no place in
    /// it and is ignored.
    /// </returns>
    /// <remarks>
    /// Trimming can remove the closer of a pair that started before the reported opener, so the trimmed
    /// text is asked again. Each pass shortens the text, so the loop ends.
    /// </remarks>
    public static string TrimUnclosed(string filtered, ICompositeResponseSanitizer sanitizer, string? toolName = null)
    {
        while (filtered.Length > 0
            && sanitizer.FindUnclosedOpener(filtered, toolName) is int opener
            && opener >= 0 && opener < filtered.Length)
        {
            filtered = filtered[..opener];
        }

        return filtered;
    }
}
