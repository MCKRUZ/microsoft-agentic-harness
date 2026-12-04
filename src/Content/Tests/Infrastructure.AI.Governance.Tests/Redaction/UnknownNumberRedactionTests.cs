using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Domain.AI.Telemetry.Redaction;
using Infrastructure.AI.Telemetry.Redaction;
using Xunit;

namespace Infrastructure.AI.Governance.Tests.Redaction;

/// <summary>
/// Numbers that no rule in <see cref="DefaultContentRedactionFilter"/> recognises (#973). They are removed as the phone
/// rule before #973 removed them, except plain numbers in JSON, dates, times, version numbers and hexadecimal ids.
/// Each case also runs on JSON, and on JSON stored as a string inside other JSON.
/// </summary>
public sealed class UnknownNumberRedactionTests
{
    /// <summary>The phone rule before #973. It matched almost any four or more digits.</summary>
    private static readonly Regex OldPhoneRule =
        new(@"\+?\d{1,3}[-.\s]?\(?\d{1,4}\)?[-.\s]?\d{1,4}[-.\s]?\d{1,9}", RegexOptions.CultureInvariant);

    /// <summary>Writes a quote inside a string as a backslash and a quote, not as a hex code.</summary>
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly JsonSerializerOptions[] Encoders = [JsonSerializerOptions.Default, Relaxed];

    /// <summary>Shared, as in the app, because a new filter compiles every rule on its first use.</summary>
    private static readonly DefaultContentRedactionFilter _filter = new();

    /// <summary>
    /// Every part of a number the old phone rule matched, with four or more digits, is removed. These have none of the
    /// exceptions.
    /// </summary>
    [Theory]
    [InlineData("a 123 456 782 b")]
    [InlineData("a 130 692 544 b")]
    [InlineData("a 12.345.678-Z b")]
    [InlineData("a 19811218-9876 b")]
    [InlineData("a 19811218+9876 b")]
    [InlineData("ip-172-31-45-67.ec2.internal")]
    [InlineData("ec2-203-0-113-42.compute")]
    [InlineData("a %2B44%2020%207946%200958 b")]
    [InlineData("a (0221) 4567 b")]
    [InlineData("a 02214567 b")]
    [InlineData("a 08-123456 b")]
    [InlineData("a 44 20\n7946 0958 b")]
    [InlineData("a 612\t34\t56\t78 b")]
    [InlineData("a 41111111\n11111111 b")]
    [InlineData("call 555-0132")]
    [InlineData("a 1701234567 b")]
    [InlineData("a 1.4155550132 b")]
    [InlineData("a 0123_4567 b")]
    [InlineData("order 12345")]
    [InlineData("John,Smith,12345678,")]
    [InlineData("a 1234.56.789 b")]
    [InlineData("a 415.555.0132 b")]
    [InlineData("a 1.12.4155550132 b")]
    [InlineData("""{"id":"1234"}""")]
    public void Redact_NumberTheOldPhoneRuleMatched_IsRemoved(string text) =>
        AssertOldRuleMatchesRemoved(text, RedactionCategories.All);

    [Theory]
    [InlineData("codes 1234, 5678, 9012", "1234")]
    [InlineData("codes 1234, 5678, 9012", "5678")]
    [InlineData("codes 1234, 5678, 9012", "9012")]
    public void Redact_NumbersInOrdinaryText_AreRemoved(string text, string hidden) => AssertRemoved(text, hidden);

    [Theory]
    [InlineData("""{"id":1234}""")]
    [InlineData("""{"id" : -12345678.5e3 , "next":1084}""")]
    [InlineData("[1234,5678]")]
    [InlineData("[ 1234 , 5678 , 9012 ]")]
    [InlineData("[[1234,5678],[9012,3456]]")]
    [InlineData("""{"rows":[1084,2048,4096,8192,16384,32768]}""")]
    [InlineData("2026-11-30")]
    [InlineData("30.11.2026")]
    [InlineData("11/30/2026")]
    [InlineData("20261130")]
    [InlineData("2026-11-30T12:30:45.123Z")]
    [InlineData("2026-10-27T11:12:29Z")]
    [InlineData("api-version=2024-10-21")]
    [InlineData("1.2.3.4567")]
    [InlineData("build 10.0.26200")]
    [InlineData("version 10.2.3")]
    [InlineData("v2.1.1024")]
    [InlineData("trace 4bf92f3577b34da6a3ce929d0e0e4736")]
    [InlineData("span ab12cd3456ef7890")]
    [InlineData("id 550e8400-e29b-41d4-a716-446655440000")]
    [InlineData("12345678-1234-1234-1234-123456789012")]
    [InlineData("1,234,567")]
    [InlineData("""{"usage":{"input_tokens":1234,"max_tokens":4096}}""")]
    [InlineData("""{"keyCount":1234,"shipping":5678,"token_cost":0.0012}""")]
    [InlineData("""{"monkey":1234,"pinned":5678}""")]
    [InlineData("""{"barcode":12345678,"Turkey":1234}""")]
    [InlineData("""{"zipcode":12345,"keycode":4821,"statuscode":5000,"hockey":1234,"spin":1234}""")]
    public void Redact_PlainJsonNumberDateTimeVersionOrHexId_IsKept(string text) => AssertKept(text);

    /// <summary>Indented JSON puts many spaces and a line break before each value in a list.</summary>
    [Fact]
    public void Redact_NumbersInIndentedJson_AreKept()
    {
        var value = new { a = new { b = new { c = new { d = new { e = new[] { 1234, 5678, 9012 }, f = 3456 } } } } };

        AssertKept(JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>A number could start at every character of a long run of signs; the search must stay fast.</summary>
    [Theory]
    [InlineData('-')]
    [InlineData('+')]
    [InlineData('.')]
    public void Redact_LongRunOfSigns_FinishesWithoutATimeout(char sign)
    {
        var text = """{"pin":""" + new string(sign, 300_000) + "}";
        var clock = System.Diagnostics.Stopwatch.StartNew();

        Filter(text);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
    }

    /// <summary>A number in the digits of another script, or an IPv6 address with no digits, is still searched.</summary>
    [Theory]
    [InlineData("call \u0664\u0661\u0665\u0665\u0665\u0665\u0660\u0661\u0663\u0662 now", "\u0664\u0661\u0665\u0665")]
    [InlineData("addr dead:beef:cafe:babe:dead:beef:cafe:babe end", "dead:beef")]
    public void Redact_NumberWithoutAsciiDigits_IsRemoved(string text, string hidden) => AssertRemoved(text, hidden);

    /// <summary>A lookbehind that reads back over long runs of spaces must not make the search slow.</summary>
    [Fact]
    public void Redact_LongSpacesInAList_FinishesWithoutATimeout()
    {
        var unit = "[" + new string(' ', 150) + "1," + new string(' ', 150);
        var text = string.Concat(Enumerable.Repeat(unit, 300_000 / unit.Length));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        Filter(text);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
    }

    /// <summary>Other rules still look inside the exceptions, so a phone number or card there is removed.</summary>
    [Theory]
    [InlineData("""{"phone":4155550132}""", "4155550132")]
    [InlineData("[4155550132,5678]", "4155550132")]
    [InlineData("[1234,4111111111111111]", "4111111111111111")]
    [InlineData("2026-11-30 +1 415 555 0132", "555 0132")]
    [InlineData("12:30:45 415-555-0132", "555-0132")]
    [InlineData("1.2.3 (020) 7946 0958", "7946")]
    [InlineData("44.20.7946.0958", "7946")]
    [InlineData("""{"date":"2026-11-30","ssn":"219-09-9999"}""", "9999")]
    public void Redact_PersonalNumberBesideAnException_IsRemoved(string text, string hidden) =>
        AssertRemoved(text, hidden);

    /// <summary>
    /// A number in JSON whose name ends in a word for a secret becomes <c>null</c>, so the JSON around it stays valid.
    /// </summary>
    [Theory]
    [InlineData("""{"pin":4821}""", """{"pin":null}""")]
    [InlineData("""{"otp":839201,"id":1234}""", """{"otp":null,"id":1234}""")]
    [InlineData("""{"Passcode" : 48213917 }""", """{"Passcode" : null }""")]
    [InlineData("""{"card":{"cvv":4821},"n":2}""", """{"card":{"cvv":null},"n":2}""")]
    [InlineData("""{"apiKey":12345678}""", """{"apiKey":null}""")]
    [InlineData("""{"pin":-4821.5}""", """{"pin":null}""")]
    [InlineData("""{"password":12345678}""", """{"password":null}""")]
    [InlineData("""{"access_token":87654321}""", """{"access_token":null}""")]
    [InlineData("""{"client-secret":12345678}""", """{"client-secret":null}""")]
    [InlineData("""{"cardPin":4821,"API_KEY":56781234}""", """{"cardPin":null,"API_KEY":null}""")]
    [InlineData("""{"pin":219099999}""", """{"pin":null}""")]
    [InlineData("""{"payment.instrument.card.verification.value.cvv": 4821}""", """{"payment.instrument.card.verification.value.cvv": null}""")]
    [InlineData("""{"SMSCode":482193}""", """{"SMSCode":null}""")]
    [InlineData("""{"APIKey":219099999}""", """{"APIKey":null}""")]
    [InlineData("""{"ATMPin":4821,"MFAToken":56781234}""", """{"ATMPin":null,"MFAToken":null}""")]
    [InlineData("""{"oauth/token":87654321,"auth:pin":4821}""", """{"oauth/token":null,"auth:pin":null}""")]
    [InlineData("""{"apikey":12345678,"APIKEY":56781234}""", """{"apikey":null,"APIKEY":null}""")]
    [InlineData("""{"otpcode":482913,"smscode":4829}""", """{"otpcode":null,"smscode":null}""")]
    [InlineData("""{"authcode":123456,"pincode":4821}""", """{"authcode":null,"pincode":null}""")]
    [InlineData("""{"x.accesstoken":87654321,"userApikey":12345678}""", """{"x.accesstoken":null,"userApikey":null}""")]
    [InlineData("""{"refreshtoken":87654321,"ACCESSTOKEN":12345678}""", """{"refreshtoken":null,"ACCESSTOKEN":null}""")]
    [InlineData("""{"userpassword":12345678,"csrftoken":87654321}""", """{"userpassword":null,"csrftoken":null}""")]
    [InlineData("""{"adminsecret":12345678,"dbpwd":56781234}""", """{"adminsecret":null,"dbpwd":null}""")]
    public void Redact_SecretNumberInJson_BecomesNull(string text, string expected)
    {
        foreach (var form in Forms(text))
            Assert.Equal(expected, ReadBack(Filter(form)));
    }

    /// <summary>Each word that names a secret when joined to a secret word, so none can be dropped from the rule unseen.</summary>
    [Theory]
    [InlineData("api")]
    [InlineData("app")]
    [InlineData("auth")]
    [InlineData("access")]
    [InlineData("otp")]
    [InlineData("sms")]
    [InlineData("mfa")]
    [InlineData("totp")]
    [InlineData("secret")]
    [InlineData("private")]
    [InlineData("client")]
    [InlineData("session")]
    [InlineData("refresh")]
    [InlineData("security")]
    [InlineData("verification")]
    [InlineData("verify")]
    [InlineData("login")]
    [InlineData("reset")]
    [InlineData("pin")]
    [InlineData("master")]
    [InlineData("bearer")]
    [InlineData("signing")]
    [InlineData("encryption")]
    [InlineData("recovery")]
    [InlineData("backup")]
    [InlineData("unlock")]
    [InlineData("confirmation")]
    [InlineData("card")]
    [InlineData("atm")]
    [InlineData("onetime")]
    [InlineData("device")]
    public void Redact_SecretNumberUnderJoinedName_BecomesNull(string first) =>
        Redact_SecretNumberInJson_BecomesNull($$"""{"{{first}}key":12345678}""", $$"""{"{{first}}key":null}""");

    /// <summary>Each word that marks a secret however the name is joined, so none can be dropped from the rule unseen.</summary>
    [Theory]
    [InlineData("otp")]
    [InlineData("passcode")]
    [InlineData("password")]
    [InlineData("passwd")]
    [InlineData("pwd")]
    [InlineData("secret")]
    [InlineData("token")]
    [InlineData("cvv")]
    [InlineData("cvc")]
    public void Redact_SecretNumberUnderNameEndingInStrongWord_BecomesNull(string last) =>
        Redact_SecretNumberInJson_BecomesNull($$"""{"user{{last}}":12345678}""", $$"""{"user{{last}}":null}""");

    /// <summary>
    /// With any other number rule switched off, every number the phone rule before #973 matched is removed, as it was.
    /// </summary>
    [Theory]
    [MemberData(nameof(NumbersWithARuleOff))]
    public void Redact_NumberWithARuleOff_IsRemovedAsBefore(RedactionCategory off, string text) =>
        AssertOldRuleMatchesRemoved(text, [.. RedactionCategories.All.Except([off])]);

    /// <summary>Every other number category, each with numbers that an exception would otherwise keep.</summary>
    public static TheoryData<RedactionCategory, string> NumbersWithARuleOff()
    {
        RedactionCategory[] off =
        [
            RedactionCategory.Ssn, RedactionCategory.CreditCard, RedactionCategory.IpAddress, RedactionCategory.Iban,
            RedactionCategory.EuNationalId,
        ];
        string[] texts = ["""{"ssn":219099999}""", "ip 10.0.0.5", """{"id":1234}""", "2026-11-30", "v1.2.3456"];
        var data = new TheoryData<RedactionCategory, string>();
        foreach (var category in off)
            foreach (var text in texts)
                data.Add(category, text);
        return data;
    }

    /// <summary>A name in code can look like part of a compressed IPv6 address.</summary>
    [Theory]
    [InlineData("AWS::EC2::*")]
    [InlineData("Foo::B2C::A1")]
    [InlineData("Ns::DB2::(x)")]
    public void Redact_ScopedNameInCode_IsKept(string text) => AssertKept(text);

    [Theory]
    [InlineData("addr 2001:db8::5", "db8::5")]
    [InlineData("ip:2001:db8::5", "db8::5")]
    [InlineData("fe80::1ff:fe23:4567:890a", "fe23")]
    public void Redact_CompressedIpv6NextToText_IsRemoved(string text, string hidden) => AssertRemoved(text, hidden);

    private string Filter(string text) => _filter.Redact(text, RedactionCategories.All);

    /// <summary>Each shortest piece of <paramref name="run"/> that holds four digits.</summary>
    private static IEnumerable<string> FourDigitPieces(string run)
    {
        for (var start = 0; start < run.Length; start++)
        {
            if (!char.IsDigit(run[start]))
                continue;

            var digits = 0;
            for (var end = start; end < run.Length; end++)
            {
                if (char.IsDigit(run[end]) && ++digits == 4)
                {
                    yield return run[start..(end + 1)];
                    break;
                }
            }
        }
    }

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

    private void AssertRemoved(string text, string hidden)
    {
        Assert.Contains(hidden, text);
        var left = Forms(text)
            .Select(form => ReadBack(Filter(form)))
            .Where(result => result.Contains(hidden, StringComparison.Ordinal));

        Assert.Empty(left);
    }

    /// <summary>
    /// Every part of what the phone rule before #973 matches in <paramref name="text"/>, with four or more digits, is
    /// removed in every form.
    /// </summary>
    private static void AssertOldRuleMatchesRemoved(string text, IReadOnlyList<RedactionCategory> categories)
    {
        var pieces = OldPhoneRule.Matches(text).SelectMany(match => FourDigitPieces(match.Value)).ToArray();
        Assert.NotEmpty(pieces);

        var left = Forms(text)
            .Select(form => ReadBack(_filter.Redact(form, categories)))
            .SelectMany(result => pieces.Where(piece => result.Contains(piece, StringComparison.Ordinal)));

        Assert.Empty(left);
    }

    private void AssertKept(string text)
    {
        foreach (var form in Forms(text))
            Assert.Equal(form, Filter(form));
    }
}
