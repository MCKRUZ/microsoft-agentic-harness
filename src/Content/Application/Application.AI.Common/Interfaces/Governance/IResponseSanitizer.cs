using Domain.AI.Governance;

namespace Application.AI.Common.Interfaces.Governance;

/// <summary>
/// Sanitizes a single concern category from MCP tool output.
/// Implementations handle one specific threat type (credentials, injection, exfiltration).
/// </summary>
public interface IResponseSanitizer
{
    /// <summary>Gets the category of threats this sanitizer detects.</summary>
    SanitizationCategory Category { get; }

    /// <summary>
    /// Scans content for threats and returns sanitized output with findings.
    /// </summary>
    /// <param name="content">The tool output to scan.</param>
    /// <param name="toolName">Optional tool name for context-aware scanning.</param>
    /// <param name="budget">
    /// The judging allowance of the response <paramref name="content"/> belongs to. Pass the same
    /// instance for every piece of one response; <see langword="null"/> gives this call a fresh one.
    /// </param>
    SanitizationResult Sanitize(string content, string? toolName = null, SanitizationBudget? budget = null);

    /// <summary>
    /// Finds an opening marker that one of this sanitizer's rules pairs with a closing marker, when no
    /// closing marker follows it in <paramref name="content"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For a caller that cut text to a length before sanitizing it. The cut can remove the closing
    /// marker of a pair, and a rule that needs both markers then misses everything between them, so the
    /// caller trims the chain's output just before the returned index
    /// (<see cref="Services.Governance.ScanCut"/>). Text that was not cut is never asked about, and keeps
    /// whatever <see cref="Sanitize"/> does to it.
    /// </para>
    /// <para>
    /// <paramref name="content"/> is the whole chain's output, after every sanitizer has run, so the
    /// answer judges exactly the text that leaves: no rule's rewrite can hide an opener from it or fake a
    /// closer to it. Report an opener whose rule would act on it had its closer arrived. The default
    /// reports nothing, which suits a sanitizer with no paired rule.
    /// </para>
    /// </remarks>
    /// <param name="content">The chain's output for text the caller cut.</param>
    /// <returns>The index of the earliest such opener, or <see langword="null"/> when there is none.</returns>
    int? FindUnclosedOpener(string content) => null;
}
