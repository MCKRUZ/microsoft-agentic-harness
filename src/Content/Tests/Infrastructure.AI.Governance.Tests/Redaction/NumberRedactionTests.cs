using System.Text.Encodings.Web;
using System.Text.Json;
using Domain.AI.Telemetry.Redaction;
using Infrastructure.AI.Telemetry.Redaction;
using Xunit;

namespace Infrastructure.AI.Governance.Tests.Redaction;

/// <summary>
/// Both directions of the number rules in <see cref="DefaultContentRedactionFilter"/> (#973): numbers that
/// are personal data are removed, and ordinary numbers and the JSON around them are kept. Most cases also
/// run on JSON, and on JSON stored as a string inside other JSON, because that changes how text is written.
/// </summary>
public sealed class NumberRedactionTests
{
    /// <summary>Writes a quote inside a string as a backslash and a quote, not as a hex code.</summary>
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly JsonSerializerOptions[] Encoders = [JsonSerializerOptions.Default, Relaxed];

    /// <summary>Shared, as in the app, because a new filter compiles every rule on its first use.</summary>
    private static readonly DefaultContentRedactionFilter _filter = new();

    // ── Numbers that must be removed ─────────────────────────────────────────

    /// <summary>
    /// A match that has a maximum length can start in a number before the value, use up that length,
    /// and leave the value's last group behind.
    /// </summary>
    [Theory]
    [InlineData("4111 1111 1111 1111")]
    [InlineData("4111-1111-1111-1111")]
    [InlineData("415 555 1111")]
    [InlineData("44 20 7946 1111")]
    [InlineData("020 7946 1111")]
    [InlineData("01 23 45 11 11")]
    [InlineData("+44 20 7946 1111")]
    public void Redact_NumberBesideTheValue_DoesNotLeaveItsLastDigits(string value)
    {
        foreach (var other in new[] { "7", "22", "0022", "123456", "0022 0033", "12345 678 90" })
        {
            AssertRemoved($"{other} {value}", "11");
            AssertRemoved($"{value} {other}", "11");
        }
    }

    /// <summary>Each of these was hidden by the old phone rule, whichever rule now finds it.</summary>
    [Theory]
    [InlineData("+55 11 91234-5678", "55 11")]
    [InlineData("98765 43210 2026-11-30", "98765")]
    [InlineData("%20020 7946 0958", "0958")]
    [InlineData("%2010.0.0.5", "10.0")]
    [InlineData("%2085.07.30-033.28", "85.07")]
    [InlineData("%20255081416802538abc", "2550")]
    [InlineData("%20219-09-9999", "9999")]
    [InlineData("378282246310005abc", "3782")]
    [InlineData("4222222222222abc", "4222")]
    [InlineData("abc4222222222222", "4222")]
    [InlineData("12345678Zx", "1234")]
    [InlineData("12345678-Zx", "1234")]
    [InlineData("X1234567Lx", "1234")]
    [InlineData("ip2001:db8:85a3:0:0:8a2e:370:7334x", "2001")]
    [InlineData("ip2001:db8:85a3:0:0:8a2e:370:7334abc", "7334")]
    [InlineData("030/1234567-7", "1234")]
    [InlineData("555-0132-7", "0132")]
    [InlineData("2026-11-30-555-0132", "0132")]
    [InlineData("1..4155550132", "0132")]
    [InlineData("cafe4155550132", "0132")]
    [InlineData("accountcode4155550132", "0132")]
    [InlineData("550e8400-e29b-41d4-a716-4466554400004155550132", "0132")]
    [InlineData("02 55 51 21", "51 21")]
    [InlineData("(22) 123 456", "456")]
    [InlineData("0221/4567", "4567")]
    [InlineData("0221 4567", "4567")]
    [InlineData("0221-4567", "4567")]
    [InlineData("0221.4567", "4567")]
    [InlineData("612 34 56 78", "78")]
    [InlineData("612-34-56-78", "78")]
    [InlineData("612-34.56 78", "78")]
    [InlineData("93 123 45 67", "67")]
    [InlineData("22-123-45-67", "67")]
    [InlineData("79.923-45 67", "67")]
    [InlineData("089 1234", "1234")]
    [InlineData("040-1234", "1234")]
    [InlineData("\uFF08021\uFF096234-5678", "5678")]
    [InlineData("03\uFF081234\uFF095678", "5678")]
    [InlineData("\uFF0822\uFF09123 456", "456")]
    [InlineData("+81\uFF083\uFF091234-5678", "5678")]
    [InlineData("\uFF0B356 2123", "2123")]
    [InlineData("03\u30FC1234\u30FC5678", "5678")]
    [InlineData("0221\uFF0F4567123", "4567")]
    [InlineData("4111%20%E2%80%93%201111%20%E2%80%93%201111%20%E2%80%93%201111", "1111")]
    [InlineData("219%20%E2%80%93%2009%20%E2%80%93%209999", "9999")]
    [InlineData("44\u30FB20\u30FB7946\u30FB0958", "7946")]
    [InlineData("44\u30FC20\u30FC7946\u30FC0958", "7946")]
    [InlineData("44\uFF7020\uFF707946\uFF700958", "7946")]
    [InlineData("44\uFF0820\uFF087946\uFF080958", "7946")]
    [InlineData("44\uFF0920\uFF097946\uFF090958", "7946")]
    [InlineData("44\uFF0E20\uFF0E7946\uFF0E0958", "7946")]
    public void Redact_ValueTheOldPhoneRuleHid_IsRemoved(string text, string hidden) => AssertRemoved(text, hidden);

    /// <summary>Letters in other scripts can touch a number. In JSON they are often written as codes.</summary>
    [Theory]
    [InlineData("X1234567L")]
    [InlineData("12345678Z")]
    [InlineData("DE89370400440532013000")]
    [InlineData("219-09-9999")]
    [InlineData("4111 1111 1111 1111")]
    [InlineData("192.168.10.20")]
    [InlineData("2001:db8:85a3:0:0:8a2e:370:7334")]
    [InlineData("415-555-0132")]
    public void Redact_ValueBetweenNonAsciiLetters_IsRemoved(string value)
    {
        foreach (var letter in new[] { (char)0x7535, (char)0xE9 })
        {
            AssertRemoved(letter + value + letter, value[^4..]);
            AssertRemoved(letter + value + letter, value[..4]);
        }
    }

    public static TheoryData<string> Phones =>
    [
        "+1 415-555-0132", "+1 415 555 0123", "+14155550132", "415-555-0132", "415.555.0132",
        "415 555 0132", "(415) 555-0132", "(415)555-0132", "1-800-555-0199", "4155550132",
        "14155550132", "555-0132", "+44 20 7946 0958", "+44 (20) 7946 0958", "020 7946 0958",
        "02079460958", "44 20 7946 0958", "+49 30 123456", "0049 30 1234567", "+33 1 23 45 67 89",
        "01 23 45 67 89", "+65 6123 4567", "+91 98765 43210", "98765 43210", "+86 138 0013 8000",
    ];

    [Theory]
    [MemberData(nameof(Phones))]
    public void Redact_RealPhoneNumber_IsRemoved(string phone)
    {
        var lastDigits = phone[^4..];

        foreach (var text in new[] { $"call {phone} today", $"phone={phone}", "text\n" + phone })
            AssertRemoved(text, lastDigits, RedactionCategory.Phone);
    }

    /// <summary>
    /// Each category can be turned on alone, so its rule must remove the whole number without help from
    /// the other number rules.
    /// </summary>
    [Theory]
    [InlineData(RedactionCategory.CreditCard, "1234 4111 1111 1111 1111")]
    [InlineData(RedactionCategory.CreditCard, "0022 411111 1111 111111")]
    [InlineData(RedactionCategory.CreditCard, "0023/4111/1111/1111/1111")]
    [InlineData(RedactionCategory.Phone, "+47/22/12/34/56/22/12/34/56")]
    [InlineData(RedactionCategory.Phone, "12345678 415 555 0132")]
    [InlineData(RedactionCategory.Phone, "+1234567 415 555 0132")]
    [InlineData(RedactionCategory.Phone, "(12) 12345 415 555 0132")]
    [InlineData(RedactionCategory.Phone, "2026-11-30-415.555.0132")]
    [InlineData(RedactionCategory.Phone, "2026-11-30-4155550132")]
    [InlineData(RedactionCategory.Phone, "021234567")]
    [InlineData(RedactionCategory.Phone, "030 123 456")]
    [InlineData(RedactionCategory.Phone, "00683 4002")]
    [InlineData(RedactionCategory.Phone, "415.5550132")]
    public void Redact_OneCategory_RemovesTheEndOfTheNumber(RedactionCategory category, string text) =>
        AssertRemoved(text, text[^3..], category);

    /// <summary>
    /// The old phone rule hid any four digits in a row, so it hid these numbers one group at a time,
    /// whatever came between the groups.
    /// </summary>
    [Theory]
    [InlineData(RedactionCategory.CreditCard, "4111 1111 1111 1111")]
    [InlineData(RedactionCategory.CreditCard, "3782 822463 10005")]
    [InlineData(RedactionCategory.CreditCard, "3056 930902 5904")]
    [InlineData(RedactionCategory.CreditCard, "6304 0000 0000 0000 000")]
    [InlineData(RedactionCategory.Ssn, "219 09 9999")]
    [InlineData(RedactionCategory.Phone, "415 555 0132")]
    [InlineData(RedactionCategory.Phone, "+49 30 1234567")]
    [InlineData(RedactionCategory.Phone, "0171 1234567")]
    [InlineData(RedactionCategory.Phone, "02 5551212")]
    [InlineData(RedactionCategory.Phone, "089 123 456 78")]
    [InlineData(RedactionCategory.Phone, "0049 30 1234 5678")]
    [InlineData(RedactionCategory.Phone, "+44 20 7946 0958")]
    [InlineData(RedactionCategory.Phone, "020 7946 0958")]
    [InlineData(RedactionCategory.Phone, "138 0013 8000")]
    [InlineData(RedactionCategory.Phone, "11 91234 5678")]
    [InlineData(RedactionCategory.Phone, "98765 43210")]
    [InlineData(RedactionCategory.Iban, "DE89 3704 0044 0532 0130 00")]
    [InlineData(RedactionCategory.Iban, "GB82 WEST 1234 5698 7654 32")]
    [InlineData(RedactionCategory.Iban, "NO93 8601 1117 947")]
    [InlineData(RedactionCategory.EuNationalId, "12345678 Z")]
    [InlineData(RedactionCategory.EuNationalId, "X 1234567 L")]
    [InlineData(RedactionCategory.EuNationalId, "X1234567 L")]
    [InlineData(RedactionCategory.EuNationalId, "2 55 08 14 168 025 38")]
    [InlineData(RedactionCategory.EuNationalId, "85 07 30 033 28")]
    [InlineData(RedactionCategory.EuNationalId, "850730 03328")]
    public void Redact_AnySeparatorBetweenGroups_RemovesTheWholeNumber(RedactionCategory category, string number)
    {
        string[] separators =
        [
            " - ", "   ", "\t", "\n", "\r\n", "/", " / ", "_", "+", ".", "..", "--",
            "\u2013", " \u2013 ", "\u2011", "\u2212", "\u00B7", "\u200B", "\u00A0",
            "&nbsp;", "&#160;", "&#xA0;", "%20", "%2D", "%E2%80%93",
            "&#9;", "&nbsp;&ndash;&nbsp;", "%20%E2%80%93%20", "%C2%A0%E2%80%93%C2%A0", "+%E2%80%93+",
            "\uFF08", "\uFF09", "\uFF0D", "\uFF0E", "\uFF0F", "\u30FB", "\u30FC", "\uFF70",
        ];

        var left = separators
            .Select(separator => $"a {number.Replace(" ", separator, StringComparison.Ordinal)} b")
            .Where(text => Forms(text).Any(form => ReadBack(_filter.Redact(form, [category])) != $"a [REDACTED:{category}] b"));

        Assert.Empty(left);
    }

    /// <summary>
    /// Check digits rule out most ordinary numbers, so many more marks can come between the groups of a
    /// number that has them. URL escapes and marks that can separate JSON values have their own tests.
    /// </summary>
    [Theory]
    [InlineData(RedactionCategory.CreditCard, "4111 1111 1111 1111")]
    [InlineData(RedactionCategory.CreditCard, "3782 822463 10005")]
    [InlineData(RedactionCategory.CreditCard, "6304 0000 0000 0000 000")]
    [InlineData(RedactionCategory.Iban, "DE89 3704 0044 0532 0130 00")]
    [InlineData(RedactionCategory.EuNationalId, "X 1234567 L")]
    [InlineData(RedactionCategory.EuNationalId, "2 55 08 14 168 025 38")]
    [InlineData(RedactionCategory.EuNationalId, "85 07 30 033 28")]
    public void Redact_AnyMarkBetweenGroupsWithCheckDigits_RemovesTheWholeNumber(RedactionCategory category, string number)
    {
        string[] marks =
        [
            "!", "#", "$", "&", "'", "*", ":", ";", "<", "=", ">", "?", "@", "\\", "^", "`", "|", "~", "\n",
            "\u0001", "\u007F", "\u00A7", "\u0301", "\u2022", "\u2026", "\u2192", "\u3000", "\u3001", "\u3002", "\u30FC", "\uFF1A", "\uFFFD",
        ];
        string[] longer = ["            ", " | ", "  |  ", "'; '", " = ", " % ", "%0D%0A%20%20", "&nbsp;&bull;&nbsp;", "%E3%80%80%E3%83%BC%E3%80%80"];

        var left = marks.Concat(longer)
            .Where(separator => _filter.Redact(number.Replace(" ", separator, StringComparison.Ordinal), [category]) != $"[REDACTED:{category}]");

        Assert.Empty(left);
    }

    /// <summary>
    /// These marks can separate JSON values. Each part is redacted on its own, so the marks stay and the
    /// JSON is still valid.
    /// </summary>
    [Theory]
    [InlineData("""["4111",["1111","1111","1111"]]""", "1111")]
    [InlineData("""["4111","1111 1111 1111"]""", "1111")]
    [InlineData("""{"rows":[{"a":["3782","822463"]},"10005"]}""", "822463")]
    [InlineData("""["DE89","3704","0044","0532","0130","00"]""", "3704")]
    [InlineData("""["850730","03328"]""", "03328")]
    public void Redact_NumberAcrossJsonValues_KeepsTheJsonValid(string json, string hidden)
    {
        AssertRemoved(json, hidden);

        foreach (var form in Forms(json))
            using (JsonDocument.Parse(ReadBack(Filter(form)))) { }
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("\",\"")]
    [InlineData(",")]
    [InlineData(", ")]
    [InlineData(" [")]
    [InlineData("] ")]
    [InlineData("{")]
    [InlineData("}")]
    public void Redact_MarksThatCanSeparateJsonValues_AreKept(string mark)
    {
        var text = string.Join(mark, "4111", "1111", "1111", "1111");

        foreach (var form in Forms(text))
        {
            var result = ReadBack(_filter.Redact(form, [RedactionCategory.CreditCard]));
            Assert.Equal(string.Join(mark, Enumerable.Repeat("[REDACTED:CreditCard]", 4)), result);
        }
    }

    /// <summary>A list of small numbers can have the check digits of an identifier by chance.</summary>
    [Theory]
    [InlineData("[85,17,30,100,31]")]
    [InlineData("[85, 17, 30, 100, 31]")]
    [InlineData("[1,85,12,75,116,123,49]")]
    [InlineData("""["85","17","30","100","31"]""")]
    [InlineData("[85]\n[17]\n[30]\n[100]\n[31]")]
    public void Redact_ListOfSmallNumbers_IsKept(string text) => AssertKept(text);

    /// <summary>
    /// An identifier's check digits can fit part of a longer number. If that part were redacted first, the
    /// rest would be too short to find.
    /// </summary>
    [Theory]
    [InlineData("4111 85 07 30 033 28", "4111")]
    [InlineData("85 07 30 033 28 4111", "4111")]
    public void Redact_IdentifierInsideALongerNumber_RemovesTheWholeNumber(string text, string hidden) =>
        AssertRemoved(text, hidden);

    /// <summary>In groups of any other size, 10 or more digits are still a phone number.</summary>
    [Theory]
    [InlineData(" ")]
    [InlineData("-")]
    [InlineData(".")]
    [InlineData(") ")]
    [InlineData("\u2013")]
    [InlineData("\u2212")]
    [InlineData("\u200B")]
    [InlineData("\u00A0")]
    public void Redact_TenDigitsInOtherGroups_AreRemoved(string separator)
    {
        var number = string.Join(separator, "41", "55", "55", "01", "32");

        Assert.Equal("[REDACTED:Phone]", _filter.Redact(number, [RedactionCategory.Phone]));
    }

    /// <summary>A plus sign starts another number.</summary>
    [Fact]
    public void Redact_NumberBeforeAPlusSign_StaysSeparate() =>
        Assert.Equal(
            "[REDACTED:Phone] [REDACTED:Phone]",
            _filter.Redact("+44 20 7946 0958 +1 415 555 0132", [RedactionCategory.Phone]));

    /// <summary>Some phone numbers look like an IP address or a decimal, but those never start with an extra zero.</summary>
    [Theory]
    [InlineData("06.12345678")]
    [InlineData("0171.1234567")]
    [InlineData("030.12345678")]
    [InlineData("0049.30123456")]
    [InlineData("02.555.12.12")]
    [InlineData("300.555.120.12")]
    public void Redact_PhoneThatLooksLikeAnAddressOrDecimal_IsRemoved(string text) =>
        Assert.Equal("[REDACTED:Phone]", _filter.Redact(text, [RedactionCategory.Phone]));

    /// <summary>A date or timestamp is skipped, but a phone number joined to the end of it is not part of it.</summary>
    [Theory]
    [InlineData("020 7946 0958")]
    [InlineData("0171 2345958")]
    [InlineData("0044 20 7946 0958")]
    [InlineData("44 20 7946 0958")]
    [InlineData("12 34 56 79 58")]
    [InlineData("4155550958")]
    [InlineData("415 555 0958")]
    public void Redact_PhoneJoinedToADate_IsRemoved(string phone)
    {
        string[] dates = ["2026-11-30", "2026.11.30", "2026/11/30", "2026 11 30", "20261130", "30.11.2026", "30-11-2026", "11/30/2026", "1 2 2026", "1732950000", "1780505739938"];
        string[] joiners = [".", "-", " ", "_", "/", "T", ", "];

        var left = dates.SelectMany(date => joiners, (date, joiner) => date + joiner + phone)
            .Where(text => _filter.Redact(text, [RedactionCategory.Phone]).EndsWith("58", StringComparison.Ordinal));

        Assert.Empty(left);
    }

    /// <summary>
    /// Letters beside a number do not make it part of an id. The whole run has to be as long as a real id
    /// and have enough letters. A URL escape before it is not part of the run.
    /// </summary>
    [Theory]
    [InlineData("219099999B123456", "219099999")]
    [InlineData("4155550132D12345", "4155550132")]
    [InlineData("?x=card%3D30569309025904", "0902")]
    [InlineData("tel=%2B62812345678901", "8123")]
    [InlineData("a1b2c3d4111111111111111", "1111")]
    [InlineData("4111111111111111cafe", "1111")]
    [InlineData("4111111111111111deadbeef", "1111")]
    [InlineData("%204155550132abcd", "0132")]
    [InlineData("xyabcd4155550132", "0132")]
    public void Redact_NumberBesideHexLetters_IsRemoved(string text, string hidden) =>
        AssertRemoved(text, hidden);

    /// <summary>IPv6 addresses are usually written with their zeros left out.</summary>
    [Theory]
    [InlineData("2001:db8::1234")]
    [InlineData("2001:db8::")]
    [InlineData("fe80::1ff:fe23:4567:890a")]
    [InlineData("::1234:5678")]
    [InlineData("2001:db8:1:2::5")]
    [InlineData("2001:db8::192.0.2.33")]
    public void Redact_CompressedIpv6_IsRemoved(string address)
    {
        Assert.Equal("[REDACTED:IpAddress]", _filter.Redact(address, [RedactionCategory.IpAddress]));
        Assert.Equal("at [REDACTED:IpAddress]: timed out", _filter.Redact($"at {address}: timed out", [RedactionCategory.IpAddress]));
        Assert.Equal("[[REDACTED:IpAddress]]:443", _filter.Redact($"[{address}]:443", [RedactionCategory.IpAddress]));
    }

    /// <summary>Phone numbers are often typed with a space that does not break across lines.</summary>
    [Theory]
    [InlineData(0xA0)]
    [InlineData(0x202F)]
    public void Redact_PhoneWithUnusualSpaces_IsRemoved(int space) =>
        Assert.Equal("[REDACTED:Phone]", _filter.Redact("+44 20 7946 0958".Replace(' ', (char)space), [RedactionCategory.Phone]));

    /// <summary>Number rules often match the same digits. The longest match names them, or else the first rule.</summary>
    [Theory]
    [InlineData("4111 1111 1111 1111", "[REDACTED:CreditCard]")]
    [InlineData("219-09-9999 01", "[REDACTED:Phone]")]
    public void Redact_TwoNumberRulesMatch_UsesOneLabel(string text, string expected) =>
        Assert.Equal(expected, Filter(text));

    // ── Ordinary text that must be kept ──────────────────────────────────────

    /// <summary>Allowing letters beside a number must not make every long id look like one.</summary>
    [Theory]
    [InlineData("trace 4bf92f3577b34da6a3ce929d0e0e4736")]
    [InlineData("span 00f067aa0ba902b7")]
    [InlineData("span ab1234567890cdef")]
    [InlineData("id 550e8400-e29b-41d4-a71f-446655440000")]
    [InlineData("id 550e8400-e29b-b234-5678-44665544000a")]
    [InlineData("session-550e8400-e29b-41d4-a716-446655440000")]
    [InlineData("550e8400-e29b-41d4-a716-446655440000-x1")]
    [InlineData("sha256:9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08")]
    [InlineData("trace:feed:added")]
    [InlineData("trace:feed:dead")]
    [InlineData("trace 4bf92f123456789da6a3ce929d0e0e47")]
    [InlineData("logs/2026/01/15/10/30")]
    [InlineData("001_22_33")]
    [InlineData("1_000_000_000L")]
    [InlineData("10_050_000_000")]
    [InlineData("50_000 / 200_000 = 25%")]
    [InlineData("012_20261130")]
    [InlineData("000/123/456")]
    [InlineData("pages 10/20/30/40/50")]
    [InlineData("11/30/2026 10:15")]
    public void Redact_OrdinaryIdOrDate_IsKept(string text) =>
        AssertKept(text, [.. RedactionCategories.All.Except([RedactionCategory.CreditCard])]);

    /// <summary>
    /// Groups of digits with unusual separators are only a card when the check digit is right, there are
    /// at least 13 digits, and no other digit touches them.
    /// </summary>
    [Theory]
    [InlineData("4000/0002/5672/1234")]
    [InlineData("94111/1111/1111/1111")]
    [InlineData("4111/1111/1111/11119")]
    [InlineData("4111/1111/1111/1112")]
    [InlineData("1111_2222_3333_4445")]
    public void Redact_GroupsThatAreNotACard_AreKept(string text) =>
        Assert.Equal(text, _filter.Redact(text, [RedactionCategory.CreditCard]));

    /// <summary>A number after the card can make the longest match fail its check, but the card itself passes.</summary>
    [Fact]
    public void Redact_NumberAfterACardWithUnusualSeparators_RemovesOnlyTheCard() =>
        Assert.Equal("[REDACTED:CreditCard]/124", _filter.Redact("4111/1111/1111/1111/124", [RedactionCategory.CreditCard]));

    /// <summary>With unusual separators, these are also only an id when their check digits are right.</summary>
    [Theory]
    [InlineData("DE88/3704/0044/0532/0130/00")]
    [InlineData("12345678/A")]
    [InlineData("X/1234567/A")]
    [InlineData("2/55/08/14/168/025/39")]
    [InlineData("85/07/30/033/29")]
    public void Redact_WrongIdCheckDigit_IsKept(string text) =>
        Assert.Equal(text, _filter.Redact(text, [RedactionCategory.Iban, RedactionCategory.EuNationalId]));

    [Theory]
    [InlineData("std::vector")]
    [InlineData("Face::Add")]
    [InlineData("dead::beef")]
    [InlineData("a::b::c")]
    [InlineData("DbSet`1::Add")]
    [InlineData("[::1]:443")]
    [InlineData("[::]:80")]
    [InlineData("::add-mask::")]
    public void Redact_DoubleColonThatIsNotAnAddress_IsKept(string text) =>
        Assert.Equal(text, Filter(text));

    /// <summary>A hash can hold enough digits in a row to look like a card.</summary>
    [Fact]
    public void Redact_HashWithThirteenDigitsInARow_IsKept()
    {
        const string text = "trace 4bf92f1234567890123da6a3ce92abcd";

        Assert.Equal(text, Filter(text));
    }

    [Theory]
    [InlineData("""{"id":1234}""")]
    [InlineData("""{"id":12345678,"next":1084}""")]
    [InlineData("""{"date":"2026-01-15","version":"10.0.15"}""")]
    public void Redact_ShortNumbersInJson_AreKept(string json) => AssertKept(json);

    /// <summary>#973 also asks for no copy of the text when a check-digit rule finds nothing.</summary>
    [Theory]
    [InlineData("nothing to redact")]
    [InlineData("code 12345678A")]
    public void Redact_CheckDigitRuleFindsNothing_ReturnsTheSameString(string text) =>
        Assert.Same(text, _filter.Redact(text, [RedactionCategory.Iban, RedactionCategory.EuNationalId]));

    // ── Codes in JSON ────────────────────────────────────────────────────────

    public static TheoryData<string> Numbers =>
    [
        "4155550132", "415-555-0132", "+1 415 555 0132", "(415) 555-0132", "020 7946 0958", "219-09-9999",
        "219099999", "4111 1111 1111 1111", "4111/1111/1111/1111", "DE89370400440532013000",
        "DE89/3704/0044/0532/0130/00", "X1234567L", "12345678Z", "85.07.30-033.28", "2 55 08 14 168 025 38",
        "192.168.10.20", "2001:db8:85a3:0:0:8a2e:370:7334", "2001:db8::1234",
    ];

    /// <summary>
    /// A number can touch a character that JSON writes as a code. The number must go, and the code must
    /// stay whole. If any part of it is removed, the JSON is broken or says something else.
    /// </summary>
    [Theory]
    [MemberData(nameof(Numbers))]
    public void Redact_NumberBetweenJsonCodes_RemovesOnlyTheNumber(string number)
    {
        char[] neighbours = ['"', '<', '&', '\'', '`', '\n', '\t', '\\', (char)1, (char)0xE9, (char)0x7535, (char)0x2019];

        foreach (var neighbour in neighbours)
        {
            var text = $"a{neighbour}{number}{neighbour}b";
            var forms = Forms(text).Skip(1).Where(form => form.Contains('\\')).ToArray();

            Assert.True(forms.Length >= 3, "the JSON must be written with codes");
            foreach (var form in forms)
            {
                var result = ReadBack(Filter(form));

                Assert.StartsWith($"a{neighbour}[REDACTED:", result);
                Assert.EndsWith($"]{neighbour}b", result);
                Assert.DoesNotContain(number[^3..], result);
            }
        }
    }

    /// <summary>
    /// The digits in a code are never part of a number. This tries every code that does not write a digit, next
    /// to its neighbours.
    /// </summary>
    [Theory]
    [InlineData(1, "x4")]
    [InlineData(1, "X4")]
    [InlineData(2, "x4")]
    [InlineData(4, "X4")]
    public void Redact_EveryJsonCode_IsKept(int backslashes, string format)
    {
        var codes = Enumerable.Range(0, char.MaxValue + 1)
            .Where(code => !char.IsDigit((char)code))
            .Select(code => new string('\\', backslashes) + "u" + code.ToString(format));
        var text = string.Concat(codes);

        Assert.Equal(text, Filter(text));
    }

    // ── Long text ────────────────────────────────────────────────────────────

    /// <summary>
    /// URL escapes in a row must be split one way only. 15 of them could be split in 65 ways, and those
    /// multiply at each gap. The number is one digit short, so a rule tries every way before it gives up.
    /// </summary>
    [Fact]
    public void Redact_ManyEscapesBetweenDigits_FinishesWithoutATimeout()
    {
        var escapes = string.Concat(Enumerable.Repeat("%20", 15));
        var text = "+1" + string.Concat(Enumerable.Repeat(escapes + "1", 5));

        Assert.Equal(text, Filter(text));
    }

    /// <summary>
    /// A rejected match is tried again from the next character. If each try could read to the end of
    /// the text, a megabyte of dates would take hours instead of milliseconds.
    /// </summary>
    [Theory]
    [InlineData("2026-11-30 ")]
    [InlineData("01.02.2026 ")]
    [InlineData("20261130 ")]
    [InlineData("1732950000 ")]
    [InlineData("10.0.0.5 ")]
    [InlineData("0123456789abcdef")]
    [InlineData("12 ")]
    [InlineData("(12) ")]
    [InlineData("+1 ")]
    [InlineData("0.1")]
    [InlineData("1-")]
    [InlineData("%20")]
    [InlineData("1234_")]
    [InlineData("1234&nbsp;")]
    [InlineData("1234%20")]
    [InlineData("123/")]
    [InlineData("012 ")]
    [InlineData("+1+")]
    [InlineData("2026/11/30/")]
    [InlineData("1:")]
    [InlineData("1::")]
    [InlineData("a::1")]
    [InlineData("::")]
    [InlineData("4111/1111/1111/1112/")]
    [InlineData("1%E2%80%93")]
    [InlineData("01   ")]
    [InlineData("555-0132-")]
    [InlineData("1234567890.1")]
    [InlineData("1234567890a")]
    [InlineData("550e8400-e29b-41d4-a716-446655440000 ")]
    [InlineData("""\u0022""")]
    [InlineData("""1\u00A0""")]
    [InlineData("""4111\u2013""")]
    [InlineData("""1\n""")]
    [InlineData("\\")]
    [InlineData(", 1234")]
    [InlineData("[1")]
    [InlineData("1.2.3 ")]
    [InlineData("12:30:45 ")]
    [InlineData("\"a\":1,")]
    public void Redact_LongRepetitiveText_FinishesWithoutATimeout(string unit)
    {
        var text = string.Concat(Enumerable.Repeat(unit, 300_000 / unit.Length));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        _filter.Redact(text, [
            RedactionCategory.Ssn, RedactionCategory.CreditCard, RedactionCategory.Phone, RedactionCategory.IpAddress,
            RedactionCategory.Iban, RedactionCategory.EuNationalId]);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
    }

    private string Filter(string text) => _filter.Redact(text, RedactionCategories.All);

    /// <summary>The text on its own, then in JSON and in JSON inside JSON, as each encoder writes it.</summary>
    private static IEnumerable<string> Forms(string text) =>
        Encoders.SelectMany(encoder =>
        {
            var json = JsonSerializer.Serialize(new { text }, encoder);
            return new[] { json, JsonSerializer.Serialize(new { text = json }, encoder) };
        }).Prepend(text);

    /// <summary>What a form says once its JSON is read. This throws if redaction broke the JSON at any level.</summary>
    private static string ReadBack(string form)
    {
        while (form.StartsWith("{\"text\":", StringComparison.Ordinal))
        {
            using var json = JsonDocument.Parse(form);
            form = json.RootElement.GetProperty("text").GetString()!;
        }

        return form;
    }

    private void AssertRemoved(string text, string hidden, params RedactionCategory[] categories)
    {
        Assert.Contains(hidden, text);
        var left = Forms(text)
            .Select(form => ReadBack(_filter.Redact(form, categories.Length == 0 ? RedactionCategories.All : categories)))
            .Where(result => result.Contains(hidden, StringComparison.Ordinal));

        Assert.Empty(left);
    }

    private void AssertKept(string text, params RedactionCategory[] categories)
    {
        foreach (var form in Forms(text))
            Assert.Equal(form, _filter.Redact(form, categories.Length == 0 ? RedactionCategories.All : categories));
    }
}
