using System.Text.RegularExpressions;

namespace Infrastructure.AI.Telemetry.Redaction;

/// <summary>
/// Finds phone numbers without treating every id, date, version or URL as one (#973). Dates are skipped.
/// Any other candidate is matched by its shape, then rejected if it reads as an IP address, a decimal, a
/// Unix timestamp, or part of a hexadecimal id.
/// </summary>
/// <remarks>
/// <para>
/// Letters may touch a number on either side (<c>phone4155550132</c>, or text in a script written
/// without spaces). Only a digit directly beside it rules a number out. Some shapes also cannot follow
/// a digit and then a dot or hyphen.
/// <c>\d</c> is left to match digits in any script, because numbers are written in those too.
/// </para>
/// <para>
/// <strong>The shapes that can be any length have no maximum.</strong> With one, a number beside the
/// phone number could use part of it up and leave its last group behind.
/// </para>
/// <para>
/// <strong>Dates are skipped by the pattern instead of being rejected afterwards,</strong> and so are
/// timestamps at the start of a number. A rejected match is tried again from its next character, so in
/// a long list of dates each try would read to the end of the list.
/// </para>
/// <para>
/// <strong>What can come between the groups depends on the shape.</strong> A number that starts with a
/// plus sign or a 0, or has the groups of a North American number or of a Chinese, Brazilian or Indian
/// mobile, can have most marks there (<see cref="RuleBoundary.GroupSeparator"/>). A number such as
/// <c>0221 4567</c>, <c>612 34 56 78</c> or <c>93 123 45 67</c> can only have one space, hyphen or dot.
/// Any other number of 10 or more digits can have at most two spaces, dots, brackets, dashes or invisible
/// characters in each gap. <c>555-0132</c> must have its hyphen.
/// </para>
/// <para>
/// <strong>Known limits.</strong> These look the same as ordinary numbers, so they are kept:
/// </para>
/// <list type="bullet">
/// <item>7 or 8 digits with nothing between them, and 9 that do not start with one 0 (the SSN rule removes
/// those).</item>
/// <item>Numbers of up to 9 digits with no plus sign, leading 0 or area code in brackets, whatever their
/// separator, such as <c>555 0132</c>, <c>555/0132</c>, <c>612 345 678</c>, <c>501-234-567</c>,
/// <c>71 234 567</c>, <c>6123-4567</c> and <c>22 12 34 56</c>. Only <c>555-0132</c>, <c>612 34 56 78</c>
/// and <c>93 123 45 67</c> are removed.</item>
/// <item>10 or 13 digits that read as a Unix timestamp (<c>1701234567</c>), digits with nothing between
/// them that follow a digit and a dot (<c>1.4155550132</c> reads as a decimal), and an area code followed
/// only by what reads as a year (<c>0221 2026</c>).</item>
/// <item>Other marks than a shape allows between the groups, such as <c>44/20/7946/0958</c>,
/// <c>1030/1234567</c>, <c>0221_4567</c> or <c>+49;221;1234567</c>.</item>
/// </list>
/// </remarks>
internal static class PhoneNumbers
{
    /// <summary>
    /// What may come between two digits of a number in no set shape. Never two dots, which separate the
    /// hashes in a git range.
    /// </summary>
    private const string Gap = @"(?!\.\.)[-.()\u2212\u30FB\u30FC\uFF70\uFF08\uFF09\uFF0E\p{Zs}\p{Pd}\p{Cf}]{0,2}";

    private const string Separator = @"[-.\p{Zs}]";

    private const string AnySeparator = RuleBoundary.GroupSeparator;

    /// <summary>A Unix timestamp, in seconds or milliseconds, from 2017 to 2033.</summary>
    private const string Timestamp = "1[5-9][0-9]{8}(?:[0-9]{3})?";

    /// <summary>
    /// A leading 0 that is not the rest of a path such as <c>2026/01/15</c>, or of a number in code such as
    /// <c>1_000_000</c>. No area code starts with three zeros.
    /// </summary>
    private const string LeadingZero = @"(?<!\d_|(?:19|20)\d\d/(?:\d\d/)?)0(?!00)";

    /// <summary>
    /// A date or Unix timestamp. Dates are written out once for each separator. A backreference would be
    /// shorter, but a lookbehind reads backwards, so it would reach the backreference before its group.
    /// </summary>
    private static readonly string DateOrTimestamp =
        $@"(?:{DateWith("")}|{DateWith("-")}|{DateWith(@"\.")}|{DateWith(" ")}|{DateWith("/")}|{Timestamp})(?!\d)";

    /// <summary>
    /// What candidates look like. Each shape is a rule of its own. In one pattern, a shape that matches only
    /// the start of a number could win and leave the rest. <see cref="GenuineLength"/> confirms a match.
    /// </summary>
    internal static readonly IReadOnlyList<string> Shapes =
    [
        // These stand out, so anything but a digit may come before them.
        Shape($@"[+\uFF0B]\(?\d(?:(?:{AnySeparator})?\d){{6,}}"),                // plus sign, 7 or more digits
        Shape($@"[(\uFF08]\d{{2,5}}[)\uFF09][-.\s]?\d(?:{Gap}\d){{4,}}"),       // area code in brackets
        Standalone($@"(?:1{AnySeparator})?\d{{3}}{AnySeparator}\d{{3}}{AnySeparator}\d{{4}}"), // 3-3-4
        Standalone(@"[2-9]\d{2}-\d{4}"),                                         // 555-0132
        Standalone(@"0\d{2,4}/ ?\d{4,9}"),                                       // leading 0, with a slash
        Standalone($@"{NotAfterADigitAnd(".")}(?:\d{{10,}}|0[1-9]\d{{7}})"),       // nothing between the digits
        Standalone($@"1[3-9]\d{AnySeparator}\d{{4}}{AnySeparator}\d{{4}}"),       // China, mobile
        Standalone($@"[1-9]\d{AnySeparator}9\d{{4}}{AnySeparator}\d{{4}}"),       // Brazil, mobile
        Standalone($@"[6-9]\d{{4}}{AnySeparator}\d{{5}}"),                        // India, mobile

        // These do not, so they must not be a date or the end of a longer number.
        NotADate($@"\d(?:{Gap}\d){{9,}}"),                                       // any other 10 or more digits

        // 3-2-2-2 (612 34 56 78) and 2-3-2-2 (93 123 45 67)
        NotADate($@"(?:[6-9]\d{{2}}{Separator}\d{{2}}|[1-9]\d{Separator}\d{{3}}){Separator}\d{{2}}{Separator}\d{{2}}"),

        NotADate($@"00[1-9]\d{{0,2}}(?:{Separator}?\d{{2,4}}){{2,4}}"),           // 00 prefix
        NotADate($@"0\d{{1,4}}(?:{Separator}\d{{2,4}}){{2,4}}"),                  // leading 0, in groups

        // With any separator, three or more groups need 9 digits, which rules out 05/10/26.
        NotADate($@"(?=\d(?:(?:{AnySeparator})?\d){{8}}){LeadingZero}\d{{1,4}}(?:{AnySeparator}\d{{2,4}}){{2,4}}"),

        // A leading 0 and only 4 more digits (0221 4567), unless those are a year
        NotADate($@"(?<!\d:)0[1-9]\d{{1,3}}{Separator}(?!(?:19|20)\d\d(?!\d))\d{{4}}"),

        // A leading 0 in two groups
        NotADate($@"(?<!\d:){LeadingZero}(?:\d{{2,4}}{AnySeparator}(?!{DateOrTimestamp})\d{{5,9}}|\d{AnySeparator}(?!{DateOrTimestamp})\d{{7,9}})"),
    ];

    /// <summary>0 to 255, with no extra zeros in front.</summary>
    private const string IpByte = "(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])";

    private const string NotAPhonePattern =
        "^(?:" +
        $@"{IpByte}(?:\.{IpByte}){{3}}" +                               // IPv4
        @"|(?![0-9]{3}\.[0-9]{7}$|[6-9][0-9]{4}\.[0-9]{5}$|0[0-9])[0-9]+\.[0-9]+" + // decimal
        $"|{Timestamp}" +
        ")$";

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(2);

    private static readonly Regex NotAPhone =
        new(NotAPhonePattern, RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout);

    /// <summary>Returns the length of <paramref name="match"/> when it is a phone number, or 0.</summary>
    internal static int GenuineLength(string text, Match match) =>
        NotAPhone.IsMatch(match.Value) || HexIds.Contains(text, match) ? 0 : match.Length;

    private static string Shape(string pattern) => $@"{pattern}(?!\d)";

    private static string Standalone(string pattern) => Shape(RuleBoundary.NoDigitBefore + pattern);

    private static string NotADate(string pattern) =>
        Standalone($"{NotAfterADigitAnd("-.")}(?!{DateOrTimestamp}){pattern}");

    /// <summary>
    /// Not directly after a digit and then one of <paramref name="marks"/>, which would make this the end
    /// of a longer number. A complete date or timestamp there is not part of the number.
    /// </summary>
    private static string NotAfterADigitAnd(string marks) =>
        $@"(?:(?<!\d[{marks}])|(?<={RuleBoundary.NoDigitBefore}{DateOrTimestamp}[{marks}]))";

    private static string DateWith(string separator)
    {
        const string month = "(?:0[1-9]|1[0-2])";
        const string day = "(?:0[1-9]|[12][0-9]|3[01])";
        var yearFirst = $"(?:19|20)[0-9]{{2}}{separator}{month}{separator}{day}";

        return separator.Length == 0
            ? yearFirst
            : $"{yearFirst}|[0-3]?[0-9]{separator}[0-3]?[0-9]{separator}(?:19|20)[0-9]{{2}}";
    }
}
