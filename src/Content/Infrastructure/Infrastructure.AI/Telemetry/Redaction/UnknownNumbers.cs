namespace Infrastructure.AI.Telemetry.Redaction;

/// <summary>
/// Finds numbers that the rules for known formats do not (#973). It matches what the phone rule matched before #973,
/// almost any four or more digits, but passes over plain numbers in JSON, dates, times and version numbers. The rule that
/// uses it also leaves hexadecimal ids alone.
/// </summary>
/// <remarks>
/// The other number rules still search what this passes over, so a phone number, card or id written there is still
/// found. A plain number in JSON is a value after a name, the first value in a list, or a value after another plain
/// number in a list. Nothing here reads the JSON, so text that looks like JSON counts too.
/// </remarks>
internal static class UnknownNumbers
{
    /// <summary>The phone rule before #973.</summary>
    private const string AnyNumber = @"\+?\d{1,3}[-.\s]?\(?\d{1,4}\)?[-.\s]?\d{1,4}[-.\s]?\d{1,9}";

    /// <summary>
    /// Whitespace in JSON. Indented JSON can put many spaces before a value, so the limit allows deep nesting but still
    /// stops a lookbehind from reading far.
    /// </summary>
    private const string Space = @"[ \t\r\n]{0,200}";

    private const string JsonNumber = @"-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?";

    /// <summary>The number before this one in a list, with limits like <see cref="Space"/>.</summary>
    private const string EarlierNumber = @"-?[0-9]{1,30}(?:\.[0-9]{1,30})?(?:[eE][+-]?[0-9]{1,5})?";

    private const string PlainJsonNumber =
        $@"(?=-?[0-9])(?:(?<=""{Space}:{Space})|(?<=\[{Space})|(?<=[\[,]{Space}{EarlierNumber}{Space},{Space}))" +
        $@"{JsonNumber}(?={Space}[,}}\]])";

    private const string Time = @"(?<![0-9])[0-9]{1,2}:[0-9]{2}(?::[0-9]{2}(?:[.,][0-9]{1,9})?)?(?![0-9])";

    /// <summary>Three to six parts. The first two are short, so a phone number written with dots is not one.</summary>
    private const string Version = @"(?<![0-9.])v?[0-9]{1,3}\.[0-9]{1,2}(?:\.[0-9]{1,5}){1,4}(?!\.?[0-9])";

    /// <summary>Not followed by a digit, or by a sign and a digit, which would make it the start of an id.</summary>
    private static readonly string Date = $"{RuleBoundary.NoDigitBefore}{PhoneNumbers.Date}(?![0-9]|[-+][0-9])";

    /// <summary>
    /// What to search for. A match in the <see cref="DefaultContentRedactionFilter.PassOverGroup"/> group is passed over.
    /// </summary>
    internal static readonly string Pattern =
        $"(?<{DefaultContentRedactionFilter.PassOverGroup}>{PlainJsonNumber}|{Date}|{Time}|{Version})|{AnyNumber}";
}
