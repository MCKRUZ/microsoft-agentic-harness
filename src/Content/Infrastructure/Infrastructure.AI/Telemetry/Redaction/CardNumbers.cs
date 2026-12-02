using System.Globalization;
using static Infrastructure.AI.Telemetry.Redaction.RuleBoundary;

namespace Infrastructure.AI.Telemetry.Redaction;

/// <summary>
/// Finds card numbers in their usual groups, whatever separates the groups. Digits with only spaces or
/// hyphens between them have their own rule, which does not need a check digit.
/// </summary>
internal static class CardNumbers
{
    private const int MinDigits = 13;

    /// <summary>What a candidate looks like: groups of 4, with 3 more digits in a 19-digit card, or 4-6-4 or 4-6-5.</summary>
    internal static readonly string Pattern =
        $"{NoDigitBefore}(?:" +
        GroupedNumber.Separated(@"\d{4}", @"\d{4}", @"\d{4}", @"\d{1,4}") + $"(?:{GroupedNumber.Separator}{GroupedNumber.Group(@"\d{3}")})?" +
        "|" + GroupedNumber.Separated(@"\d{4}", @"\d{6}", @"\d{4,5}") +
        @")(?!\d)";

    /// <summary>Whether <paramref name="digits"/> is long enough to be a card number, and its check digit is right.</summary>
    internal static bool IsGenuine(string digits)
    {
        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var digit = CharUnicodeInfo.GetDecimalDigitValue(digits[^(i + 1)]);
            var doubled = i % 2 == 0 ? digit : digit * 2;
            sum += doubled > 9 ? doubled - 9 : doubled;
        }

        return digits.Length >= MinDigits && sum % 10 == 0;
    }
}
