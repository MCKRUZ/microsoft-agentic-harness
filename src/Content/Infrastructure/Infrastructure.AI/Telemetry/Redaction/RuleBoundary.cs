namespace Infrastructure.AI.Telemetry.Redaction;

/// <summary>
/// What may come directly before or after a number. Use these instead of <c>\b</c>, which counts letters
/// in every script as part of a word, so that a number written directly after one of them is still found.
/// The rules read JSON escapes as characters (<see cref="JsonCodeText"/>), so there is no escape in between
/// to end the word.
/// </summary>
internal static class RuleBoundary
{
    /// <summary>
    /// Not directly after an ASCII letter, digit or underscore, unless it ends a URL escape such as
    /// <c>%20</c>.
    /// </summary>
    internal const string NoWordBefore = "(?<!(?<!%[0-9A-Fa-f])[A-Za-z0-9_])";

    /// <summary>Not directly before an ASCII letter, digit or underscore.</summary>
    internal const string NoWordAfter = "(?![A-Za-z0-9_])";

    /// <summary>
    /// Not directly after a digit, unless that digit ends a URL escape. In <c>%2010.0.0.5</c> the
    /// address starts after <c>%20</c>.
    /// </summary>
    internal const string NoDigitBefore = @"(?<!(?<!%[0-9A-Fa-f])\d)";

    /// <summary>
    /// What people and programs put between the groups of a number: up to three spaces, line breaks, dashes,
    /// other marks, invisible characters, HTML codes (<c>&amp;nbsp;</c>) or runs of URL escapes
    /// (<c>%20</c>). One character can need several URL escapes. A space directly before a plus sign is left
    /// out, because the plus starts another number.
    /// </summary>
    /// <remarks>
    /// Only for groups of set lengths, or after something that starts a number, such as a plus sign or a
    /// leading 0. Anywhere else, this would join unrelated numbers.
    /// </remarks>
    internal const string GroupSeparator =
        @"(?:[-./_+()\u2212\u00B7\u30FB\u30FC\uFF70\uFF08\uFF09\uFF0E\uFF0F\p{Pd}\p{Cf}]|\s(?!\+)|&#?[A-Za-z0-9]{1,6};|(?>(?:%[0-9A-Fa-f]{2}){1,9})){1,3}";
}
