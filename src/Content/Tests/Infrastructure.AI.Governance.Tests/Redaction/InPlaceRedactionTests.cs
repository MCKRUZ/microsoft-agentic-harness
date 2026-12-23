using System.Text.Json;
using Domain.AI.Telemetry.Redaction;
using Infrastructure.AI.Security;
using Infrastructure.AI.Telemetry.Redaction;
using Xunit;

namespace Infrastructure.AI.Governance.Tests.Redaction;

/// <summary>
/// Redacting JSON must change only what is redacted (#973). Writing an untouched character another way
/// can hide an attack from a later filter, turn escaped text back into live text, or change a marker
/// another component is waiting for.
/// </summary>
public sealed class InPlaceRedactionTests
{
    private const string Secret = "correct-horse-battery";

    /// <summary>The kind of private-use character the audit components put in text before redaction.</summary>
    private const char Marker = (char)0xE000;

    private readonly DefaultContentRedactionFilter _filter = new();
    private readonly PatternSecretRedactor _secrets = new([]);

    private string Filter(string text) => _filter.Redact(text, RedactionCategories.All);

    // ── Everything else stays exactly as written ─────────────────────────────

    public static TheoryData<string> Untouched =>
    [
        """ "\u003Csystem\u003E" """,
        """ "</system> & <b>" """,
        """ "\u200B\u00e9\/\t" """,
        """ { "a" : [ 1.50, -0, 1e5, true, null ] } """,
        "\"caf" + (char)0xE9 + (char)0x200B + Marker + "\"",
        """ "{\"inner\":\"\\u003C\"}" """,
        """ "\ud800 half a pair" """,
    ];

    [Theory]
    [MemberData(nameof(Untouched))]
    public void Redact_SecretInJson_LeavesEverythingElseAsWritten(string other)
    {
        var redacted = _secrets.Redact($$"""{ "password":"{{Secret}}",  "other":{{other}} }""");

        Assert.Equal($$"""{ "password":"[REDACTED]",  "other":{{other}} }""", redacted);
    }

    [Theory]
    [MemberData(nameof(Untouched))]
    public void Redact_EmailInJson_LeavesEverythingElseAsWritten(string other)
    {
        var redacted = Filter($$"""{ "from":"\nana@example.com",  "other":{{other}} }""");

        Assert.Equal($$"""{ "from":"\n[REDACTED:Email]",  "other":{{other}} }""", redacted);
    }

    /// <summary>A rule that keeps part of its match must also keep that part as written.</summary>
    [Fact]
    public void Redact_RuleKeepsItsLabel_LeavesTheLabelAsWritten() =>
        Assert.Equal(
            """{"note":"p\u0061ssword=[REDACTED]"}""",
            _secrets.Redact($$"""{"note":"p\u0061ssword={{Secret}}"}"""));

    [Fact]
    public void Redact_NothingToRedactInJson_ReturnsTheSameString()
    {
        var json = string.Concat("{ \"note\" : ", "\"\\u003Cb\\u003E\" }");

        Assert.Same(json, Filter(json));
        Assert.Same(json, _secrets.Redact(json));
    }

    // ── What the parser used to make difficult ───────────────────────────────

    /// <summary>Duplicate names are valid JSON. They used to send the whole record to the text-only fallback.</summary>
    [Fact]
    public void Redact_DuplicateNames_StillRemovesTheNestedSecret()
    {
        var json = $$"""{"a":1,"a":2,"response":"{\"x-api-key\":\"{{Secret}}\"}"}""";

        Assert.Equal("""{"a":1,"a":2,"response":"{\"x-api-key\":\"[REDACTED]\"}"}""", _secrets.Redact(json));
    }

    [Theory]
    [InlineData("""{"deep":{"token":"x]}\"","list":[1]}}""", """{"deep":{"token":"[REDACTED]","list":[1]}}""")]
    [InlineData("""{"token":{"a":["}",{}]},"b":1}""", """{"token":"[REDACTED]","b":1}""")]
    [InlineData("""{"token":12345 ,"b":1}""", """{"token":"[REDACTED]" ,"b":1}""")]
    [InlineData("""{"token":null}""", """{"token":"[REDACTED]"}""")]
    [InlineData("""{"tok\u0065n" : "abc"}""", """{"tok\u0065n" : "[REDACTED]"}""")]
    [InlineData("""{"token":"[REDACTED]"}""", """{"token":"[REDACTED]"}""")]
    [InlineData("""{"a":"token"}""", """{"a":"token"}""")]
    public void Redact_SecretName_ReplacesItsWholeValue(string json, string expected) =>
        Assert.Equal(expected, _secrets.Redact(json));

    // ── Personal data at any depth ───────────────────────────────────────────

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public void Redact_PersonalDataInNestedJson_IsRemovedAndEveryLevelStaysValid(int depth)
    {
        var json = JsonSerializer.Serialize(new { ssn = "id:\n219-09-9999", card = 4111111111111111 });
        for (var i = 0; i < depth; i++)
            json = JsonSerializer.Serialize(new { body = json });

        var redacted = Filter(json);

        Assert.DoesNotContain("9999", redacted);
        Assert.DoesNotContain("4111", redacted);

        // Past the nesting limit the inner text is redacted as text, so only the outer levels must parse.
        for (var i = 0; i < Math.Min(depth, 2); i++)
            redacted = JsonDocument.Parse(redacted).RootElement.GetProperty("body").GetString()!;
        JsonDocument.Parse(redacted).Dispose();
    }

    [Fact]
    public void Redact_PersonalDataInAPropertyName_IsRemovedAndTheJsonStaysValid()
    {
        var redacted = Filter("""{"\nana@example.com":1,"\"219-09-9999":2}""");

        Assert.Equal("""{"\n[REDACTED:Email]":1,"\"[REDACTED:Ssn]":2}""", redacted);
    }

    // ── Cut-off JSON, and JSON inside other text ─────────────────────────────

    public static TheoryData<string> NotWholeJson
    {
        get
        {
            var data = new TheoryData<string>();
            string[] values = ["219-09-9999", "4111 1111 1111 1111", "192.168.10.20", "+1 415-555-0132", "4155550132",
                "DE89370400440532013000"];
            foreach (var value in values)
            {
                foreach (var escape in new[] { "\n", "\"", "\t", "x: \u0001" })
                {
                    var json = JsonSerializer.Serialize(new { note = escape + value, after = "kept" });
                    var nested = JsonSerializer.Serialize(new { body = json });
                    data.Add(json[..^3]);
                    data.Add(nested[..^3]);
                    data.Add("Response: " + json);
                    data.Add("Response: " + nested);
                }
            }

            return data;
        }
    }

    /// <summary>
    /// A spilled result can be cut off partway through its JSON. The old phone rule hid these values by
    /// accident, because it matched across the escape in front of them.
    /// </summary>
    [Theory]
    [MemberData(nameof(NotWholeJson))]
    public void Redact_CutOffOrEmbeddedJson_RemovesTheValueAfterAnEscape(string text)
    {
        var redacted = Filter(text);

        foreach (var tail in new[] { "9999", "1111", "10.20", "0132", "3000" })
            Assert.DoesNotContain(tail, redacted);
    }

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
            Assert.DoesNotContain("11", Filter($"{other} {value}"));
            Assert.DoesNotContain("11", Filter($"{value} {other}"));
        }
    }

    /// <summary>
    /// The default encoder writes these neighbours as escapes, and the escape's backslash used to end
    /// the word. The rules now read the letter itself, so only an ASCII letter may count as part of it.
    /// </summary>
    [Theory]
    [InlineData("ana@example.com")]
    [InlineData("AKIAIOSFODNN7EXAMPLE")]
    [InlineData("sk-abcdefghijklmnopqrstuvwxyz")]
    [InlineData("ghp_abcdefghijklmnopqrstuvwxyz0123456789")]
    [InlineData("github_pat_abcdefghijklmnopqrstuvwxyz")]
    [InlineData("xoxb-abcdefghijklmnopqrstuvwxyz")]
    [InlineData("xapp-abcdefghijklmnopqrstuvwxyz")]
    [InlineData("RSSMRA85T10A562S")]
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
            var text = letter + value + letter;

            Assert.Equal(1, Filter(text).Split("[REDACTED").Length - 1);
            Assert.DoesNotContain(value[..4], Filter(text));
            Assert.DoesNotContain(value[^4..], Filter(JsonSerializer.Serialize(new { text })));
        }
    }

    /// <summary>Each of these was hidden by the old phone rule, and was found by comparing the two versions.</summary>
    [Theory]
    [InlineData("+55 11 91234-5678", "55 11")]
    [InlineData("98765 43210 2026-11-30", "98765")]
    [InlineData("%20020 7946 0958", "0958")]
    [InlineData("%2010.0.0.5", "10.0")]
    [InlineData("%2085.07.30-033.28", "85.07")]
    [InlineData("%20255081416802538abc", "2550")]
    [InlineData("%20219-09-9999", "9999")]
    [InlineData("%20AKIAIOSFODNN7EXAMPLE", "EXAMPLE")]
    [InlineData("ssn_AKIAIOSFODNN7EXAMPLEabc", "EXAMPLE")]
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
    [InlineData("key%3DAKIAIOSFODNN7EXAMPLE", "EXAMPLE")]
    [InlineData("key%2FAKIAIOSFODNN7EXAMPLE", "EXAMPLE")]
    [InlineData("44\u30FB20\u30FB7946\u30FB0958", "7946")]
    [InlineData("44\u30FC20\u30FC7946\u30FC0958", "7946")]
    [InlineData("44\uFF7020\uFF707946\uFF700958", "7946")]
    [InlineData("44\uFF0820\uFF087946\uFF080958", "7946")]
    [InlineData("44\uFF0920\uFF097946\uFF090958", "7946")]
    [InlineData("44\uFF0E20\uFF0E7946\uFF0E0958", "7946")]
    public void Redact_ValueTheOldPhoneRuleHid_IsRemoved(string text, string hidden) =>
        Assert.DoesNotContain(hidden, Filter(text));

    /// <summary>An email match can only start where its run of allowed characters does, even at a mark.</summary>
    [Theory]
    [InlineData("_bob@example.com")]
    [InlineData("-bob@example.com")]
    [InlineData("...bob@example.com")]
    [InlineData("mailto:%bob@example.com")]
    [InlineData("a,+bob@example.com")]
    public void Redact_EmailAfterAMark_IsRemoved(string text)
    {
        Assert.DoesNotContain("bob", Filter(text));
        Assert.DoesNotContain("bob", Filter(JsonSerializer.Serialize(new { v = text })));
    }

    /// <summary>Text that touches a quoted secret can be part of it.</summary>
    [Theory]
    [InlineData("api_key=\"correct\"horse")]
    [InlineData("api_key='correct'horse")]
    [InlineData("api_key=\"correct battery\"horse")]
    [InlineData("api_key='correct battery'horse")]
    public void Redact_TextTouchingAQuotedSecret_IsRemoved(string text) =>
        Assert.Equal("api_key=[REDACTED]", Filter(text));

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

    /// <summary>Allowing letters beside a number must not make every long id look like one.</summary>
    [Theory]
    [InlineData("trace 4bf92f3577b34da6a3ce929d0e0e4736")]
    [InlineData("span 00f067aa0ba902b7")]
    [InlineData("span ab1234567890cdef")]
    [InlineData("id 550e8400-e29b-41d4-a71f-446655440000")]
    [InlineData("id 550e8400-e29b-b234-5678-44665544000a")]
    [InlineData("session-550e8400-e29b-41d4-a716-446655440000")]
    [InlineData("550e8400-e29b-41d4-a716-446655440000-x1")]
    [InlineData("index 0000000..855405f")]
    [InlineData("sha256:9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08")]
    [InlineData("20261130T111229Z")]
    [InlineData("2026-10-27 1048576 bytes")]
    [InlineData("01.02.2026 1048576 bytes")]
    [InlineData("10485760 Bytes")]
    [InlineData("trace:feed:added")]
    [InlineData("trace:feed:dead")]
    [InlineData("12345678 Zones")]
    [InlineData("trace 4bf92f123456789da6a3ce929d0e0e47")]
    [InlineData("part 555-01327")]
    [InlineData("https://example.com/2026/01/15/1234/")]
    [InlineData("logs/2026/01/15/10/30")]
    [InlineData("logs/2026/11/05/10/30/1234")]
    [InlineData("05/10/26 10:15")]
    [InlineData("001_22_33")]
    [InlineData("id 1780505739938-4vgt8ct")]
    [InlineData("id 1732950000-12")]
    [InlineData("1_000_000_000L")]
    [InlineData("10_050_000_000")]
    [InlineData("50_000 / 200_000 = 25%")]
    [InlineData("index 1d4edf5..88dea04 100644")]
    [InlineData("0001_20260101")]
    [InlineData("20261130_010203")]
    [InlineData("15:05 12345 INFO")]
    [InlineData("15:05 1234567 rows")]
    [InlineData("012_20261130")]
    [InlineData("000/123/456")]
    [InlineData("pages 10/20/30/40/50")]
    [InlineData("11/30/2026 10:15")]
    [InlineData("INV-012-2026")]
    [InlineData("200 15 30 45")]
    [InlineData("10 20 30 45")]
    [InlineData("1 200 30 45")]
    [InlineData("ADR-0123-2026")]
    [InlineData("0123_4567")]
    [InlineData("15:05 1234")]
    [InlineData("15:012 1234")]
    [InlineData("| 2023 | 2024 | 2025 | 2026 |")]
    [InlineData("1024, 2048, 4096, 8192")]
    [InlineData("ticket 0001-1234")]
    [InlineData("part 000 1234")]
    public void Redact_OrdinaryIdOrDate_IsKept(string text) =>
        Assert.Equal(text, _filter.Redact(text, [.. RedactionCategories.All.Except([RedactionCategory.CreditCard])]));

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
    public void Redact_LongRepetitiveText_FinishesWithoutATimeout(string unit)
    {
        var text = string.Concat(Enumerable.Repeat(unit, 300_000 / unit.Length));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        _filter.Redact(text, [RedactionCategory.Ssn, RedactionCategory.CreditCard, RedactionCategory.Phone, RedactionCategory.IpAddress]);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
    }

    /// <summary>
    /// A rule that tries again from each character takes four times as long for twice the text, until it
    /// times out. An email address can contain marks, so a long run of them is enough.
    /// </summary>
    [Theory]
    [InlineData("-")]
    [InlineData(".")]
    [InlineData("+")]
    [InlineData("%")]
    [InlineData("_")]
    [InlineData("a")]
    [InlineData("a.")]
    [InlineData("-a")]
    [InlineData("a@")]
    [InlineData("a@a.")]
    [InlineData("api_key=\"")]
    [InlineData("api_key='a \" ")]
    [InlineData("xoxb-")]
    [InlineData("sk-")]
    public void Redact_LongRunWithoutNumbers_FinishesWithoutATimeout(string unit)
    {
        var categories = RedactionCategories.All.Except(
            [RedactionCategory.Ssn, RedactionCategory.CreditCard, RedactionCategory.Phone, RedactionCategory.IpAddress]).ToArray();
        var text = string.Concat(Enumerable.Repeat(unit, 1_000_000 / unit.Length));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        _filter.Redact(text + "\n@", categories);
        _filter.Redact(text + "@a." + text, categories);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
    }

    /// <summary>
    /// Reading millions of small values one at a time is slow, so very long JSON is read as text. Nothing
    /// may be missed because of that, but the result may not be valid JSON: here the number loses its quotes.
    /// </summary>
    [Fact]
    public void Redact_VeryLongJson_IsReadAsTextAndStillRedacted()
    {
        var values = new { phone = 4155550132, text = "a\nana@example.com", nested = JsonSerializer.Serialize(new { ssn = "x\n219-09-9999" }), filler = new string('a', 256 * 1024) };

        var result = Filter(JsonSerializer.Serialize(values));

        Assert.StartsWith("{\"phone\":[REDACTED:Phone],", result);
        Assert.DoesNotContain("example", result);
        Assert.DoesNotContain("9999", result);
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
        Assert.DoesNotContain(text[^3..], _filter.Redact(text, [category]));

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
            .Select(separator => number.Replace(" ", separator, StringComparison.Ordinal))
            .Where(text => _filter.Redact($"a {text} b", [category]) != $"a [REDACTED:{category}] b");

        Assert.Empty(left);
    }

    /// <summary>
    /// Check digits rule out most ordinary numbers, so a number that has them can have anything but letters
    /// and digits between its groups. This tries every such character in the basic plane except the percent
    /// sign, which starts a URL escape when two digits follow it.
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
        var marks = Enumerable.Range(1, char.MaxValue - 1)
            .Select(code => (char)code)
            .Where(mark => !char.IsLetter(mark) && !char.IsDigit(mark) && mark != '%')
            .Select(mark => mark.ToString());
        string[] longer = ["            ", ", ", " | ", "  |  ", "\",\"", "'; '", " = ", " % ", "%0D%0A%20%20", "&nbsp;&bull;&nbsp;", "%E3%80%80%E3%83%BC%E3%80%80"];

        var left = marks.Concat(longer)
            .Where(separator => _filter.Redact(number.Replace(" ", separator, StringComparison.Ordinal), [category]) != $"[REDACTED:{category}]");

        Assert.Empty(left);
    }

    /// <summary>With letters or too many marks between them, the groups are separate numbers.</summary>
    [Theory]
    [InlineData(" and ")]
    [InlineData("a")]
    [InlineData("\u00E9")]
    [InlineData("             ")]
    public void Redact_CardGroupsThatAreTooFarApart_AreKept(string separator)
    {
        var text = string.Join(separator, "4111", "1111", "1111", "1111");

        Assert.Equal(text, _filter.Redact(text, [RedactionCategory.CreditCard]));
    }

    /// <summary>In groups of any other size, 10 or more digits are still a phone number.</summary>
    [Theory]
    [InlineData(" ")]
    [InlineData("-")]
    [InlineData(".")]
    [InlineData(") ")]
    [InlineData(" - ", false)]
    [InlineData("\u2013")]
    [InlineData("\u2212")]
    [InlineData("\u200B")]
    [InlineData("\u00A0")]
    public void Redact_TenDigitsInOtherGroups_AreRemoved(string separator, bool removed = true)
    {
        var number = string.Join(separator, "41", "55", "55", "01", "32");

        Assert.Equal(removed ? "[REDACTED:Phone]" : number, _filter.Redact(number, [RedactionCategory.Phone]));
    }

    /// <summary>A plus sign starts another number.</summary>
    [Fact]
    public void Redact_NumberBeforeAPlusSign_StaysSeparate() =>
        Assert.Equal(
            "[REDACTED:Phone] [REDACTED:Phone]",
            _filter.Redact("+44 20 7946 0958 +1 415 555 0132", [RedactionCategory.Phone]));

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

    [Theory]
    [InlineData("10.20.30.40")]
    [InlineData("192.168.100.200")]
    [InlineData("3.14159265358")]
    [InlineData("0.12345678901")]
    public void Redact_AddressOrDecimal_IsNotAPhone(string text) =>
        Assert.Equal(text, _filter.Redact(text, [RedactionCategory.Phone]));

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
    public void Redact_NumberBesideHexLetters_IsRemoved(string text, string hidden)
    {
        Assert.DoesNotContain(hidden, Filter(text));
        Assert.DoesNotContain(hidden, Filter(JsonSerializer.Serialize(new { text })));
    }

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

    [Theory]
    [InlineData("std::vector")]
    [InlineData("Face::Add")]
    [InlineData("dead::beef")]
    [InlineData("a::b::c")]
    [InlineData("DbSet`1::Add")]
    [InlineData("[::1]:5000")]
    [InlineData("[::]:8080")]
    [InlineData("::add-mask::")]
    public void Redact_DoubleColonThatIsNotAnAddress_IsKept(string text) =>
        Assert.Equal(text, Filter(text));

    /// <summary>A URL escape before a key ends in a letter or digit, but it is not part of the key.</summary>
    [Theory]
    [InlineData("sk-abcdefghijklmnopqrstuvwxyz")]
    [InlineData("ghp_abcdefghijklmnopqrstuvwxyz0123456789")]
    [InlineData("xoxb-abcdefghijklmnopqrstuvwxyz")]
    [InlineData("RSSMRA85T10A562S")]
    [InlineData("2001:db8::1234")]
    public void Redact_ValueAfterAUrlEscape_IsRemoved(string value)
    {
        foreach (var escape in new[] { "%20", "%3D", "%2f" })
            Assert.StartsWith($"q={escape}[REDACTED", Filter($"q={escape}{value}"));
    }

    /// <summary>Phone numbers are often typed with a space that does not break across lines.</summary>
    [Theory]
    [InlineData(0xA0)]
    [InlineData(0x202F)]
    public void Redact_PhoneWithUnusualSpaces_IsRemoved(int space) =>
        Assert.Equal("[REDACTED:Phone]", _filter.Redact("+44 20 7946 0958".Replace(' ', (char)space), [RedactionCategory.Phone]));

    /// <summary>A hash can hold enough digits in a row to look like a card.</summary>
    [Fact]
    public void Redact_HashWithThirteenDigitsInARow_IsKept()
    {
        const string text = "trace 4bf92f1234567890123da6a3ce92abcd";

        Assert.Equal(text, Filter(text));
    }

    /// <summary>Number rules often match the same digits. The longest match names them, or else the first rule.</summary>
    [Theory]
    [InlineData("4111 1111 1111 1111", "[REDACTED:CreditCard]")]
    [InlineData("219-09-9999 01", "[REDACTED:Phone]")]
    public void Redact_TwoNumberRulesMatch_UsesOneLabel(string text, string expected) =>
        Assert.Equal(expected, Filter(text));

    /// <summary>
    /// A newline in JSON is written as a backslash and an n, and that n hides the start of a key from its
    /// rule. Each level of nesting needs one more reading.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Redact_KeyAfterANewlineInCutOffJson_IsRemoved(int levels)
    {
        var text = "\\nghp_" + new string('a', 36);
        for (var level = 1; level < levels; level++)
            text = text.Replace("\\", "\\\\");

        Assert.DoesNotContain("ghp_", Filter("{\"v\":\"x" + text));
    }

    /// <summary>
    /// A secret can contain a quote, which ends a match in decoded text. Written as an escape, it does not,
    /// so complete JSON must be read both ways. It must also stay valid.
    /// </summary>
    [Theory]
    [InlineData("Password=\"hunter2xyz\";Db=d", "hunter2xyz")]
    [InlineData("Password=hunter'two99x;Db=d", "two99x")]
    [InlineData("pwd=Tr0ub'dor3Horse", "dor3Horse")]
    [InlineData("secret_key=AAAABBBB\nCCCCDDDDEE\nFFFFGGGG", "FFFFGGGG")]
    [InlineData("to andré@example.com", "example")]
    [InlineData("to 中文@example.com", "example")]
    public void Redact_EscapedCharacterInAValue_RemovesWhatFollowsIt(string value, string secret)
    {
        var record = JsonSerializer.Serialize(new { value, after = "kept" });
        foreach (var json in new[] { record, JsonSerializer.Serialize(new { body = record, after = "kept" }), JsonSerializer.Serialize(new Dictionary<string, string> { [value] = "x", ["after"] = "kept" }) })
        {
            var result = Filter(json);

            Assert.DoesNotContain(secret, result);
            Assert.Equal("kept", JsonDocument.Parse(result).RootElement.GetProperty("after").GetString());
        }
    }

    /// <summary>A match that starts partway through an escape must not take the escape, or break it.</summary>
    [Fact]
    public void Redact_EmailAfterAnEscape_KeepsTheEscape() =>
        Assert.Equal("""{"t":"a\n[REDACTED:Email]"}""", Filter("""{"t":"a\nathan@example.com"}"""));

    /// <summary>The rest of a secret after an escaped quote goes too, and the JSON stays valid.</summary>
    [Theory]
    [InlineData("""{"v":"pwd=Tr0ub\u0027dor3Horse","n":1}""", """{"v":"pwd=[REDACTED]","n":1}""")]
    [InlineData("""{"v":"pwd=Tr0ub\"dor3Horse","n":1}""", """{"v":"pwd=[REDACTED]\"dor3Horse","n":1}""")]
    public void RedactSecrets_EscapedQuoteInAValue_KeepsTheJsonValid(string json, string expected) =>
        Assert.Equal(expected, _secrets.Redact(json));

    /// <summary>Nesting a secret more deeply must not stop its name from being read.</summary>
    [Theory]
    [InlineData(40)]
    [InlineData(5000)]
    public void Redact_SecretInDeeplyNestedJson_IsRemoved(int depth)
    {
        var json = string.Concat(Enumerable.Repeat("{\"a\":[", depth))
            + "{\"x-api-key\":[\"abc123\"]}"
            + string.Concat(Enumerable.Repeat("]}", depth));

        Assert.DoesNotContain("abc123", _secrets.Redact(json));
        Assert.DoesNotContain("abc123", _secrets.RedactNamedValues(json));
    }

    /// <summary>The digits of an escape are not part of the number after it.</summary>
    [Fact]
    public void Redact_ShortNumberAfterAnEscape_IsKept()
    {
        const string json = """{"v":"\u201455501329"}""";

        Assert.Equal(json, Filter(json));
    }

    [Fact]
    public void RedactNamedValues_TooLong_ReturnsTheSameString()
    {
        var json = JsonSerializer.Serialize(new { password = "Tr0ub4dor", pad = new string('x', 64 * 1024) });

        Assert.Same(json, _secrets.RedactNamedValues(json));
    }

    /// <summary>A secret can be part of a property name too.</summary>
    [Theory]
    [InlineData("""{"a":1,"a":2,"token=abc123":1}""")]
    [InlineData("""{"note token=abc123":"x"}""")]
    [InlineData("""{"{\"x-api-key\":[\"abc123\"]}":1}""")]
    public void Redact_SecretInAPropertyName_IsRemoved(string json)
    {
        var result = _secrets.Redact(json)!;

        Assert.DoesNotContain("abc123", result);
        JsonDocument.Parse(result);
    }

    /// <summary>
    /// This runs before the sanitizers. They need to see whole secrets and attacks, so it must not change
    /// anything except a value under a secret name.
    /// </summary>
    [Theory]
    [InlineData("password=Tr0ub;dor3Horse")]
    [InlineData("Authorization: Basic dXNlcjpwYXNzd29yZA==")]
    [InlineData("""{"note":"password=hunter2","n":415,"token=abc123":1}""")]
    [InlineData("""{"note":"{\"note\":\"api_key=abc\"}"}""")]
    [InlineData("""{"password":"hunter2" """)]
    [InlineData("""Got: {"password":"hunter2"}""")]
    [InlineData("")]
    public void RedactNamedValues_NoValueUnderASecretName_ReturnsTheSameString(string value)
    {
        var text = string.Concat(value, string.Empty);

        Assert.Same(text, _secrets.RedactNamedValues(text));
    }

    [Theory]
    [InlineData("""{ "password" : "hunter2", "note":"pwd=x--> <b>" }""", """{ "password" : "[REDACTED]", "note":"pwd=x--> <b>" }""")]
    [InlineData("""{"token":{"a":[1,"b"]},"n":1}""", """{"token":"[REDACTED]","n":1}""")]
    [InlineData("""{"body":"{\"x-api-key\":\"abc;def\",\"n\":\"<b>\"}"}""", """{"body":"{\"x-api-key\":\"[REDACTED]\",\"n\":\"<b>\"}"}""")]
    [InlineData("""{"{\"x-api-key\":\"abc;def\"}":1}""", """{"{\"x-api-key\":\"[REDACTED]\"}":1}""")]
    public void RedactNamedValues_ValueUnderASecretName_ReplacesOnlyThatValue(string text, string expected) =>
        Assert.Equal(expected, _secrets.RedactNamedValues(text));

    /// <summary>
    /// A filter that runs later can need these marks to match across values. Only the marks are kept, in
    /// order, and only as they were written. Text that could be part of a secret never is.
    /// </summary>
    [Theory]
    [InlineData("ab<!--cd-->ef", "<!---->")]
    [InlineData("ab-->cd<!--ef", "--><!--")]
    [InlineData("ab<!-->cd", "<!---->")]
    [InlineData("a-----BEGIN PRIVATE KEY-----b-----END PRIVATE KEY-----c", "-----BEGIN PRIVATE KEY----------END PRIVATE KEY-----")]
    [InlineData("a-----END RSA PRIVATE KEY-----b", "-----END RSA PRIVATE KEY-----")]
    [InlineData("a-----BEGIN EC PRIVATE KEY-----b", "-----BEGIN EC PRIVATE KEY-----")]
    [InlineData("a-----BEGIN DSA PRIVATE KEY-----b", "-----BEGIN DSA PRIVATE KEY-----")]
    [InlineData("a-----END OPENSSH PRIVATE KEY-----b", "-----END OPENSSH PRIVATE KEY-----")]
    [InlineData("a-----END ENCRYPTED PRIVATE KEY-----b", "-----END ENCRYPTED PRIVATE KEY-----")]
    [InlineData("a-----BEGIN HUNTER PRIVATE KEY-----b", "")]
    [InlineData("a-----begin private key-----b", "")]
    [InlineData("a--\\u003eb", "")]
    [InlineData("a--b->c<!-d", "")]
    public void RedactNamedValues_ValueWithStartOrEndMarks_KeepsOnlyThose(string value, string marks)
    {
        var expected = $"[REDACTED]{marks}";

        Assert.Equal($$"""{"password":"{{expected}}"}""", _secrets.RedactNamedValues($$"""{"password":"{{value}}"}"""));
        Assert.Equal($$"""{"password":"{{expected}}"}""", _secrets.RedactNamedValues($$"""{"password":"{{expected}}"}"""));
        Assert.Equal($$"""{"token":"{{expected}}","n":1}""", _secrets.RedactNamedValues($$"""{"token":{"a":[1,"{{value}}"]},"n":1}"""));
        Assert.Equal($$"""{"b":"{\"token\":\"{{expected}}\"}"}""", _secrets.RedactNamedValues($$"""{"b":"{\"token\":\"{{value.Replace("\\", "\\\\", StringComparison.Ordinal)}}\"}"}"""));
        Assert.Equal("""{"password":"[REDACTED]"}""", _secrets.Redact($$"""{"password":"{{value}}"}"""));
    }

    /// <summary>A value that is already redacted needs no change, so there is no reason to copy the text.</summary>
    [Fact]
    public void Redact_SecretAlreadyRedacted_ReturnsTheSameString()
    {
        var text = string.Concat("{\"password\":", "\"[REDACTED]\"}");

        Assert.Same(text, _secrets.Redact(text));
    }

    /// <summary>
    /// An escape can also look like the first letter of a name. Decoding it must not stop the name from
    /// being removed whole.
    /// </summary>
    [Fact]
    public void Redact_BackslashBeforeAnEmail_RemovesItsFirstLetterToo() =>
        Assert.Equal("""CORP\[REDACTED:Email]""", Filter("""CORP\nathan@example.com"""));

    /// <summary>Text that only starts like JSON is not read one value at a time, which would split this number.</summary>
    [Fact]
    public void Redact_BracketedTextThatIsNotJson_IsRedactedAsText() =>
        Assert.DoesNotContain("0132", Filter("[415 555 0132]"));
}
