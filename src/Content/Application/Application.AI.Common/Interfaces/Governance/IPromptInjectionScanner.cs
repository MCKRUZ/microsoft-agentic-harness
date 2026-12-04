using Domain.AI.Governance;

namespace Application.AI.Common.Interfaces.Governance;

/// <summary>
/// Deterministic prompt injection detection using pattern matching.
/// Complements the LLM-based <c>ITextContentSafetyService</c> with
/// zero-latency, zero-cost pattern-based detection.
/// </summary>
public interface IPromptInjectionScanner
{
    /// <summary>
    /// Whether <see cref="Scan"/> really inspects its input. <see langword="false"/> for a stand-in registered
    /// when detection is switched off, which reports every input clean; a caller that records whether text
    /// was checked must not count such a result as a check.
    /// </summary>
    /// <remarks>
    /// The implementation answers this rather than the caller reading the detection setting, because the
    /// scanner is chosen once at startup while settings can be reloaded later.
    /// </remarks>
    bool InspectsInput { get; }

    /// <summary>
    /// Scans input text for prompt injection patterns.
    /// </summary>
    /// <param name="input">The text to scan (user message, tool output, etc.).</param>
    /// <returns>Scan result with threat classification and matched patterns.</returns>
    InjectionScanResult Scan(string input);
}
