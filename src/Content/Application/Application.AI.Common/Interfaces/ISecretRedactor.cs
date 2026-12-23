namespace Application.AI.Common.Interfaces;

/// <summary>
/// Redacts secrets from free-text strings and filters secret config keys.
/// Applied before any content is persisted to disk (traces, snapshots, manifests).
/// </summary>
/// <remarks>
/// <para>
/// The redactor has three uses:
/// <list type="number">
/// <item><description>
/// <strong>Config key filtering</strong> — use <see cref="IsSecretKey"/> when building
/// <c>HarnessSnapshot</c> to exclude keys whose names contain a denylist pattern.
/// </description></item>
/// <item><description>
/// <strong>Free-text redaction</strong> — use <see cref="Redact"/> when writing any
/// string artifact to disk to replace recognizable secret shapes with <c>"[REDACTED]"</c>.
/// </description></item>
/// <item><description>
/// <strong>Named values</strong> — use <see cref="RedactNamedValues"/> before other filters read the
/// text, to replace JSON values whose names say they are secret.
/// </description></item>
/// </list>
/// </para>
/// <para>
/// Implementations must be thread-safe and idempotent: applying <see cref="Redact"/>
/// twice to the same input must produce the same output as applying it once.
/// </para>
/// <para>
/// Both methods that redact must leave everything except the secrets exactly as it was written. Do not
/// parse JSON and write it again: escaping a character such as <c>&lt;</c> would hide an attack from an
/// injection filter that runs afterwards. That alone does not make <see cref="Redact"/> safe to run
/// before other filters, because its text patterns can remove part of something a filter needs to see
/// whole. Use <see cref="RedactNamedValues"/> there.
/// </para>
/// </remarks>
public interface ISecretRedactor
{
    /// <summary>
    /// Scans <paramref name="input"/> for known secret patterns and replaces
    /// matches with <c>"[REDACTED]"</c>. Returns the original string if no patterns match.
    /// Returns <see langword="null"/> or empty unchanged.
    /// </summary>
    /// <param name="input">The string to scan. May be null or empty.</param>
    /// <returns>
    /// The redacted string if any patterns matched; the original <paramref name="input"/>
    /// reference if no patterns matched (no allocation).
    /// </returns>
    string? Redact(string? input);

    /// <summary>
    /// Replaces each whole JSON value whose property name says it is a secret, including in JSON stored
    /// as a string inside other JSON. It changes nothing else, and never matches patterns in text.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A filter can match from a start mark in one value to an end mark in another, such as the first and
    /// last lines of a private key. The replacement must keep those marks, or the filter leaves what is
    /// between them. Keep only fixed text, which cannot be part of a secret. A filter that needs other marks
    /// needs an implementation that keeps them.
    /// </para>
    /// <para>
    /// This is for callers that run other filters first. Those filters read JSON as plain text and can
    /// damage it, and <see cref="Redact"/> can no longer find names in damaged JSON. Run this before
    /// them and <see cref="Redact"/> after them.
    /// </para>
    /// <para>
    /// The default implementation returns <paramref name="input"/> unchanged. Never implement this by
    /// calling <see cref="Redact"/>. Its text patterns can remove part of a secret or an attack, and
    /// the filters then do not recognise the rest. An implementation that keeps the default has no
    /// protection against a filter that damages JSON around a nested secret.
    /// </para>
    /// </remarks>
    /// <param name="input">The string to scan. May be null or empty.</param>
    /// <returns>
    /// The redacted string, or the original <paramref name="input"/> reference if it is not valid JSON
    /// or has no value under a secret name.
    /// </returns>
    string? RedactNamedValues(string? input) => input;

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="configKey"/> matches any entry in the
    /// secrets denylist and should therefore be excluded from config snapshots.
    /// Matching is case-insensitive substring comparison.
    /// </summary>
    /// <param name="configKey">The configuration key name to evaluate.</param>
    /// <returns>
    /// <see langword="true"/> if the key contains a denylist pattern; otherwise <see langword="false"/>.
    /// </returns>
    bool IsSecretKey(string configKey);
}
