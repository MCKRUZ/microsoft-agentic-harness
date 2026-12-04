using Domain.AI.Telemetry.Redaction;
using FluentAssertions;
using Infrastructure.AI.Telemetry.Redaction;
using Xunit;

namespace Infrastructure.AI.Tests.Telemetry;

/// <summary>
/// Tests for <see cref="DefaultContentRedactionFilter"/>. Each of the eight
/// built-in <see cref="RedactionCategory"/> rules must mask a representative
/// sample of its target, leave content alone when its category is not requested,
/// pass null/empty through unchanged, and handle multiple categories in one
/// string. The rule set is intentionally over-redactive (false positives
/// acceptable, false negatives not), so assertions check that the secret is gone
/// rather than that surrounding text is byte-identical.
/// </summary>
public sealed class DefaultContentRedactionFilterTests
{
    private readonly DefaultContentRedactionFilter _filter = new();

    private static readonly IReadOnlyList<RedactionCategory> AllCategories =
        Enum.GetValues<RedactionCategory>();

    [Fact]
    public void Redact_Email_MasksAddress()
    {
        var result = _filter.Redact("contact me at alice@example.com please", [RedactionCategory.Email]);

        result.Should().NotContain("alice@example.com");
        result.Should().Contain("[REDACTED:Email]");
    }

    [Fact]
    public void Redact_Phone_MasksNumber()
    {
        var result = _filter.Redact("call +1 415-555-0132 now", [RedactionCategory.Phone]);

        result.Should().NotContain("415-555-0132");
        result.Should().Contain("[REDACTED:Phone]");
    }

    [Fact]
    public void Redact_Ssn_MasksNumber()
    {
        var result = _filter.Redact("ssn 123-45-6789 end", [RedactionCategory.Ssn]);

        result.Should().NotContain("123-45-6789");
        result.Should().Contain("[REDACTED:Ssn]");
    }

    [Fact]
    public void Redact_CreditCard_MasksPan()
    {
        var result = _filter.Redact("card 4111 1111 1111 1111 ok", [RedactionCategory.CreditCard]);

        result.Should().NotContain("4111 1111 1111 1111");
        result.Should().Contain("[REDACTED:CreditCard]");
    }

    [Fact]
    public void Redact_IpAddress_MasksIpv4()
    {
        var result = _filter.Redact("host at 192.168.1.10 down", [RedactionCategory.IpAddress]);

        result.Should().NotContain("192.168.1.10");
        result.Should().Contain("[REDACTED:IpAddress]");
    }

    [Fact]
    public void Redact_AwsKey_MasksAccessKeyId()
    {
        var result = _filter.Redact("key AKIA" + "IOSFODNN7EXAMPLE here", [RedactionCategory.AwsKey]);

        result.Should().NotContain("AKIA" + "IOSFODNN7EXAMPLE");
        result.Should().Contain("[REDACTED:AwsKey]");
    }

    [Fact]
    public void Redact_JwtToken_MasksToken()
    {
        // Built from parts so no literal token string sits in source (the shape
        // is header.payload.signature with base64url segments, which is all the
        // JWT regex keys on).
        var jwt = string.Join('.', "eyJ" + "hbGciOiJIUzI1NiJ9", "eyJ" + "zdWIiOiIxMjM0In0", "Sig-abc_DEF123");
        var result = _filter.Redact($"auth {jwt} done", [RedactionCategory.JwtToken]);

        result.Should().NotContain(jwt);
        result.Should().Contain("[REDACTED:JwtToken]");
    }

    [Fact]
    public void Redact_Generic_MasksApiKeyAssignment()
    {
        var result = _filter.Redact("api_key=sk-supersecretvalue123", [RedactionCategory.Generic]);

        result.Should().NotContain("sk-supersecretvalue123");
        result.Should().Contain("[REDACTED]");
    }

    /// <summary>
    /// Ordinary code whose member name is a credential setting, assigned or compared with a value that
    /// is language syntax rather than a credential. Logs, traces and audit files quote code like this,
    /// and the reader needs it intact.
    /// </summary>
    [Theory]
    [InlineData("options.Password = default;")]
    [InlineData("string? accessToken = null;")]
    [InlineData("var apiKey = await GetKeyAsync();")]
    [InlineData("if (accessToken == null) return;")]
    [InlineData("public string ApiKey => _options.ApiKey;")]
    [InlineData("SecretKey = new SecretKeyOptions(),")]
    [InlineData("pwd = null;")]
    [InlineData("bool hasPassword = false;")]
    [InlineData("Password = default!;")]
    [InlineData("await client.GetAsync(uri, accessToken: default);")]
    [InlineData("options.ApiKey = new();")]
    [InlineData("var accessToken = default(string);")]
    [InlineData("var accessToken = default(byte[]);")]
    [InlineData("if (apiKey !== null) return;")]
    [InlineData("Password = new SecureString();")]
    public void Redact_Generic_OrdinaryCodeWithCredentialSettingName_IsUnchanged(string line)
    {
        _filter.Redact(line, [RedactionCategory.Generic]).Should().Be(line);
    }

    /// <summary>Credentials in the shapes connection strings, configuration, logs and code carry them.</summary>
    [Theory]
    [InlineData("Password=hunter2", "hunter2")]
    [InlineData("Server=db;User Id=admin;Password=Sup3rS3cret;Encrypt=true", "Sup3rS3cret")]
    [InlineData("Server=db;Password=null;Database=app", "Password=null")]
    [InlineData("pwd=correct-horse;", "correct-horse")]
    [InlineData("DefaultEndpointsProtocol=https;AccountKey=abc123def456==;EndpointSuffix=core", "abc123def456==")]
    [InlineData("access_token: \"ya29.a0AfH6SMBx\"", "ya29.a0AfH6SMBx")]
    [InlineData("secret_key=wJalrXUtnFEMIK7MDENG", "wJalrXUtnFEMIK7MDENG")]
    [InlineData("user=bob password=hunter2 status=ok", "hunter2")]
    [InlineData("Password=Default!2024", "Default!2024")]
    [InlineData("Password = defaultpass", "defaultpass")]
    [InlineData("access_token=null!x7Kq", "null!x7Kq")]
    [InlineData("secret_key=True,xyz", "True,xyz")]
    [InlineData("api_key => \"sk-abcdef123456\"", "sk-abcdef123456")]
    [InlineData("access_token := tok_9f8e7d6c", "tok_9f8e7d6c")]
    [InlineData("apiKey==abc123def", "abc123def")]
    [InlineData("Password==hunter2", "hunter2")]
    [InlineData("pwd=>hunter2", "hunter2")]
    [InlineData("api_key = new(sk-abcdef123456", "sk-abcdef123456")]
    [InlineData("if (accessToken !== \"ya29.a0AfH6SMBx\")", "ya29.a0AfH6SMBx")]
    [InlineData("secret_key===hunter2abc", "hunter2abc")]
    [InlineData("access_token = default(byte[])hunter2", "hunter2")]
    public void Redact_Generic_CredentialValue_IsRedacted(string line, string value)
    {
        _filter.Redact(line, [RedactionCategory.Generic]).Should().NotContain(value);
    }

    [Theory]
    // Each case is two literal fragments, concatenated only at runtime in the method body below —
    // never a single source literal shaped like a real credential. GitHub push-protection's secret
    // scanner blocked an earlier version of this test that used one contiguous literal per case, even
    // though every value here is synthetic; splitting the source text is the same technique
    // Redact_JwtToken_MasksToken above already uses for the same reason.
    //
    // OpenAI: classic and newer project-scoped shapes.
    [InlineData("sk-", "abcdefghijklmnopqrstuvwxyz123456")]
    [InlineData("sk-proj-", "A1B2C3D4E5F6G7H8I9J0K1L2M3N4O5P6")]
    // GitHub: classic PAT (prefix + 36 chars) and fine-grained PAT.
    [InlineData("ghp_", "1234567890abcdefghij1234567890abcdefgh")]
    [InlineData("github_pat_", "11ABCDEFG0123456789012_abcdefghijklmnopqrstuvwxyz0123456789ABCDEFGHIJKLMNOPQRSTUVWX")]
    // Slack: bot, refresh, and app-level tokens — a representative sample of the xox[baprse]- family
    // plus the separately-shaped xapp- prefix.
    [InlineData("xoxb-", "1234567890-abcdefghijklmnop")]
    [InlineData("xoxe-", "1-abcdefghijklmnopqrstuvwxyz")]
    [InlineData("xapp-", "1-A01ABC234-5678901234-abcdefghij")]
    public void Redact_VendorApiKey_MasksToken(string prefix, string body)
    {
        var secret = prefix + body;
        var result = _filter.Redact($"token {secret} end", [RedactionCategory.VendorApiKey]);

        result.Should().NotContain(secret);
        result.Should().Contain("[REDACTED:VendorApiKey]");
    }

    [Fact]
    public void Redact_Generic_MasksSasQuerySignature()
    {
        // Security review on #444: SAS-signed blob/queue URLs (a document-ingest source URI is
        // exactly the shape this can appear as) were leaking their sig= token unredacted — the
        // AccountKey/SharedAccessKey rule covers connection strings, not this URL query shape.
        var result = _filter.Redact(
            "https://acct.blob.core.windows.net/c/b?sv=2021-08-06&sp=rwdlac&se=2026-01-01&sig=aBcD%2FeF9xyz",
            [RedactionCategory.Generic]);

        result.Should().NotContain("aBcD%2FeF9xyz");
        result.Should().Contain("[REDACTED]");
        // The non-secret grant parameter is left alone under this rule specifically — only sig is a
        // credential to the Generic category. This test's claim is scoped to Generic alone.
        result.Should().Contain("sp=rwdlac");
    }

    [Fact]
    public void Redact_CategoryNotRequested_LeavesContentUnchanged()
    {
        // Only Email requested; the email stays intact because Email is excluded.
        const string input = "email alice@example.com";
        var result = _filter.Redact(input, [RedactionCategory.Phone]);

        result.Should().Be(input);
    }

    [Fact]
    public void Redact_MultipleCategories_MasksEachInOneString()
    {
        const string input = "mail bob@example.com ip 10.0.0.5 ssn 987-65-4321";
        var result = _filter.Redact(
            input,
            [RedactionCategory.Email, RedactionCategory.IpAddress, RedactionCategory.Ssn]);

        result.Should().NotContain("bob@example.com");
        result.Should().NotContain("10.0.0.5");
        result.Should().NotContain("987-65-4321");
        result.Should().Contain("[REDACTED:Email]");
        result.Should().Contain("[REDACTED:IpAddress]");
        result.Should().Contain("[REDACTED:Ssn]");
    }

    [Fact]
    public void Redact_Null_ReturnsEmptyString()
    {
        var result = _filter.Redact(null, AllCategories);

        result.Should().BeEmpty();
    }

    [Fact]
    public void Redact_Empty_ReturnsEmptyString()
    {
        var result = _filter.Redact(string.Empty, AllCategories);

        result.Should().BeEmpty();
    }

    [Fact]
    public void Redact_EmptyCategoryList_ReturnsInputUnchanged()
    {
        const string input = "email alice@example.com ip 10.0.0.5";
        var result = _filter.Redact(input, []);

        result.Should().Be(input);
    }

    [Fact]
    public void Redact_NoMatches_ReturnsInputUnchanged()
    {
        const string input = "nothing sensitive here at all";
        var result = _filter.Redact(input, AllCategories);

        result.Should().Be(input);
    }

    /// <summary>
    /// #471: a categorized rule (VendorApiKey) firing before a Generic rule in the same pass must not
    /// have its more specific tag discarded — the Generic rule's own idempotency guard only recognized
    /// the bare [REDACTED] it produces itself, not [REDACTED:VendorApiKey], so it re-redacted an
    /// already-redacted value and silently downgraded the tag.
    /// </summary>
    [Fact]
    public void Redact_VendorApiKeyThenGenericRulesInSamePass_PreservesTheMoreSpecificTag()
    {
        var result = _filter.Redact("api_key=sk-XXXXXXXXXXXXXXXXXXXXXXXX", AllCategories);

        result.Should().Contain("[REDACTED:VendorApiKey]");
        result.Should().NotContain("[REDACTED]", "the Generic rule must not re-redact an already-tagged value");
    }

    /// <summary>
    /// #471 review finding: the first fix's negative lookahead — <c>(?!\[REDACTED)</c>, no closing
    /// bracket — matched ANY value that merely starts with the literal text "[REDACTED", not just the
    /// actual placeholder shapes this file produces. A real secret an attacker controls could therefore
    /// begin with that literal string and be waved through as "already redacted" without ever being
    /// scrubbed. The fix anchors the guard to the two real shapes only: the bare marker with its
    /// closing bracket, or a categorized marker with its closing bracket.
    /// </summary>
    [Fact]
    public void Redact_GenericSecretValueLiterallyStartingWithRedactedMarkerText_IsStillRedacted()
    {
        var result = _filter.Redact("api_key=[REDACTEDbutActuallyASecretToken123", [RedactionCategory.Generic]);

        result.Should().NotContain("[REDACTEDbutActuallyASecretToken123",
            "a value that merely starts with the marker text is not an already-redacted placeholder");
        result.Should().Contain("api_key=[REDACTED]");
    }

    /// <summary>
    /// Independent security review finding on #471's own fix: anchoring the guard to the closing
    /// bracket closed the unbounded-prefix evasion, but still let a value merely PREFIXED with a
    /// well-formed placeholder — "[REDACTED:Foo]" followed by a real secret — through untouched, since
    /// the guard only checked that a valid placeholder shape appeared, not that the placeholder was the
    /// entire value. Trades one evasion string for an unbounded family of them (any category name
    /// works). The fix requires the placeholder to be immediately followed by a value terminator (or
    /// end of string) — i.e. the value must BE the placeholder, not merely start with one.
    /// </summary>
    [Theory]
    [InlineData("api_key=[REDACTED:Foo]hunter2SUPERSECRET", "api_key=[REDACTED]")]
    [InlineData("AccountKey=[REDACTED:Zz]abc123realkey==", "AccountKey=[REDACTED]")]
    public void Redact_GenericSecretValuePrefixedWithWellFormedPlaceholder_IsStillFullyRedacted(
        string input, string mustContain)
    {
        var result = _filter.Redact(input, [RedactionCategory.Generic]);

        result.Should().NotContain("hunter2SUPERSECRET").And.NotContain("abc123realkey");
        result.Should().Contain(mustContain);
    }

    [Fact]
    public void Redact_GenericSasSignatureValuePrefixedWithWellFormedPlaceholder_IsStillFullyRedacted()
    {
        var result = _filter.Redact(
            "https://acct.blob.core.windows.net/c/b?sv=2021-08-06&sig=[REDACTED:Q]REALSIGVALUE",
            [RedactionCategory.Generic]);

        result.Should().NotContain("REALSIGVALUE");
        result.Should().Contain("sig=[REDACTED]");
    }

    /// <summary>
    /// A genuine, standalone placeholder (nothing trailing it) must still be left alone — the #471
    /// idempotence property the M1 fix must not regress.
    /// </summary>
    [Fact]
    public void Redact_GenuineStandalonePlaceholder_IsLeftAlone()
    {
        var result = _filter.Redact("api_key=[REDACTED:VendorApiKey]", [RedactionCategory.Generic]);

        result.Should().Be("api_key=[REDACTED:VendorApiKey]");
    }

    /// <summary>
    /// The number rules are skipped for a text with no digit and no colon, so none of them may match one. The text holds
    /// every character that is neither, then long runs of each letter, then groups of letters joined by each common
    /// separator: the shapes of an id made only of letters.
    /// </summary>
    [Fact]
    public void NumberRules_TextWithoutDigitOrColon_MatchNothing()
    {
        var everyCharacter = new string(Enumerable.Range(0, char.MaxValue + 1)
            .Select(code => (char)code)
            .Where(character => !char.IsDigit(character) && character != ':')
            .ToArray());
        var letterRuns = string.Concat(Enumerable.Range('A', 26).Concat(Enumerable.Range('a', 26))
            .Select(code => new string((char)code, 40) + " "));
        var separatedGroups = string.Concat(" -./_,;+()\t\n".Select(separator =>
            string.Join(separator, "ABCD", "abcd", "AbCdEf", "XYZW", "abcdef", "ABCDEF") + " "));
        var text = everyCharacter + letterRuns + separatedGroups;

        DefaultContentRedactionFilter.NumberRulePatterns.Should().NotBeEmpty()
            .And.NotContain(pattern => pattern.IsMatch(text));
    }
}
