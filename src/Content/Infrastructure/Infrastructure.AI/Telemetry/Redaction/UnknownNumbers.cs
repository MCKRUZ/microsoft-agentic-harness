using System.Collections.Immutable;
using Domain.AI.Telemetry.Redaction;

namespace Infrastructure.AI.Telemetry.Redaction;

/// <summary>
/// Finds numbers that the rules for known formats do not (#973). It matches what the phone rule matched before #973,
/// almost any four or more digits, but passes over plain numbers in JSON, dates, times and version numbers. The rule that
/// uses it also leaves hexadecimal ids alone. A plain number in JSON whose name ends in a word for a secret (a PIN, a code,
/// a key) is matched in <see cref="NullGroup"/> instead, to be replaced with <c>null</c>.
/// </summary>
/// <remarks>
/// The other number rules still search what this passes over, so a number in a format they recognise is still found
/// there. That needs all of them switched on (<see cref="IsSearchedElsewhere"/>); otherwise <see cref="AnyNumber"/> is
/// used on its own. A plain number in JSON is a value after a name, the first value in a list, or a value after another
/// plain number in a list.
/// </remarks>
internal static class UnknownNumbers
{
    /// <summary>The group for text the rule passes over. A match in which it took part is not replaced.</summary>
    internal const string PassOverGroup = "passover";

    /// <summary>The group for a plain number in JSON that is replaced with <c>null</c>, so the JSON stays valid.</summary>
    internal const string NullGroup = "jsonnull";

    /// <summary>The phone rule before #973.</summary>
    internal const string AnyNumber = @"\+?\d{1,3}[-.\s]?\(?\d{1,4}\)?[-.\s]?\d{1,4}[-.\s]?\d{1,9}";

    /// <summary>
    /// Whitespace in JSON. Indented JSON can put many spaces before a value, so the limit allows deep nesting but still
    /// stops a lookbehind from reading far.
    /// </summary>
    private const string Space = @"[ \t\r\n]{0,200}";

    private const string JsonNumber = @"-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?";

    /// <summary>A number that is a whole JSON value: a comma or a closing bracket comes after it.</summary>
    private const string JsonValue = $@"{JsonNumber}(?={Space}[,}}\]])";

    /// <summary>The number before this one in a list, with limits like <see cref="Space"/>.</summary>
    private const string EarlierNumber = @"-?[0-9]{1,30}(?:\.[0-9]{1,30})?(?:[eE][+-]?[0-9]{1,5})?";

    private const string PlainJsonNumber =
        $@"(?=-?[0-9])(?:(?<=""{Space}:{Space})|(?<=\[{Space})|(?<=[\[,]{Space}{EarlierNumber}{Space},{Space}))" +
        JsonValue;

    /// <summary>
    /// A word for a secret that ends almost no harmless word, in any case, so it marks a secret however the name is joined
    /// (<c>password</c>, <c>access_token</c>, <c>userpassword</c>, <c>csrftoken</c>).
    /// </summary>
    private const string StrongWord = "(?i:otp|passcode|password|passwd|pwd|secret|token|cvv|cvc)";

    /// <summary>
    /// A word for a secret that also ends harmless words (<c>spin</c>, <c>monkey</c>, <c>zipcode</c>), in any case, so
    /// it marks a secret only after a word boundary or a <see cref="JoinedPrefix"/>.
    /// </summary>
    private const string WeakWord = "(?i:pin|key|code)";

    /// <summary>
    /// A word that names a secret when joined to <see cref="WeakWord"/> with no mark or case change, in any case
    /// (<c>apikey</c>, <c>otpcode</c>, <c>PINCODE</c>). A list, because a joined name has no word boundary to find:
    /// <c>zipcode</c>, <c>barcode</c> and <c>keycode</c> end the same way and are left alone. <c>otp</c>, <c>secret</c>
    /// and <c>pin</c> are also listed here on purpose: as the first word they make <c>otpcode</c>, <c>secretkey</c> and
    /// <c>pincode</c>. <c>totp</c> comes before <c>otp</c> so the longer word is tried first.
    /// </summary>
    private const string JoinedPrefix =
        "(?i:api|app|auth|access|totp|otp|sms|mfa|secret|private|client|session|refresh|security|verification|verify" +
        "|login|reset|pin|master|bearer|signing|encryption|recovery|backup|unlock|confirmation|card|atm|onetime|device)";

    /// <summary>
    /// The end of a name that marks a secret. Either a <see cref="StrongWord"/>, with nothing required before it; or a
    /// <see cref="WeakWord"/>, alone or joined to <see cref="JoinedPrefix"/>, that is the whole name or starts after a
    /// mark that is not a letter, after a small letter followed by a capital, or as the capitalised word after a run of
    /// capitals (<c>pin</c>, <c>apiKey</c>, <c>SMSCode</c>, <c>authcode</c>). Strong words are tried first and the prefix
    /// last, so the common names cost no list search. In JSON stored inside a string, backslashes come before the
    /// closing quote.
    /// </summary>
    private const string SecretName =
        $@"(?:{StrongWord}|(?:[^A-Za-z]|[a-z](?=[A-Z])|[A-Z](?=[A-Z][a-z])){JoinedPrefix}??{WeakWord})\\*""";

    /// <summary>A plain number in JSON with four or more digits, after a name that marks it as a secret.</summary>
    private const string SecretJsonNumber =
        $@"(?=-?[0-9])(?=(?:[-+.eE]{{0,2}}[0-9]){{4}})(?<={SecretName}{Space}:{Space})" +
        JsonValue;

    private const string Time = @"(?<![0-9])[0-9]{1,2}:[0-9]{2}(?::[0-9]{2}(?:[.,][0-9]{1,9})?)?(?![0-9])";

    /// <summary>Three to six parts. The first two are short, so a phone number written with dots is not one.</summary>
    private const string Version = @"(?<![0-9.])v?[0-9]{1,3}\.[0-9]{1,2}(?:\.[0-9]{1,5}){1,4}(?!\.?[0-9])";

    /// <summary>Not followed by a digit, or by a sign and a digit, which would make it the start of an id.</summary>
    private static readonly string Date = $"{RuleBoundary.NoDigitBefore}{PhoneNumbers.Date}(?![0-9]|[-+][0-9])";

    /// <summary>
    /// The categories whose rules search what <see cref="Pattern"/> passes over. A new category of numbers belongs here.
    /// </summary>
    private static readonly ImmutableArray<RedactionCategory> SearchedBy =
    [
        RedactionCategory.Phone, RedactionCategory.Ssn, RedactionCategory.CreditCard, RedactionCategory.IpAddress,
        RedactionCategory.Iban, RedactionCategory.EuNationalId,
    ];

    /// <summary>
    /// What to search for when <see cref="IsSearchedElsewhere"/> holds. A match in the <see cref="PassOverGroup"/> group
    /// is passed over, and one in the <see cref="NullGroup"/> group is replaced with <c>null</c>.
    /// </summary>
    internal static readonly string Pattern =
        $"(?<{NullGroup}>{SecretJsonNumber})|(?<{PassOverGroup}>{PlainJsonNumber}|{Date}|{Time}|{Version})|{AnyNumber}";

    /// <summary>Whether every rule that searches what <see cref="Pattern"/> passes over is switched on.</summary>
    /// <param name="enabled">The categories switched on.</param>
    internal static bool IsSearchedElsewhere(IReadOnlySet<RedactionCategory> enabled)
    {
        foreach (var category in SearchedBy)
        {
            if (!enabled.Contains(category))
                return false;
        }

        return true;
    }
}
