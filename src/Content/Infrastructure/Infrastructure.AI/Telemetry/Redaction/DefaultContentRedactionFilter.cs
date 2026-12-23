using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Application.AI.Common.Interfaces.Telemetry;
using Domain.AI.Telemetry.Redaction;
using Infrastructure.AI.Redaction;
using static Infrastructure.AI.Telemetry.Redaction.RuleBoundary;

namespace Infrastructure.AI.Telemetry.Redaction;

/// <summary>
/// Built-in <see cref="IContentRedactionFilter"/> that ships with a fixed,
/// conservative rule set covering email addresses, phone numbers, US SSNs,
/// credit-card PANs, IBANs, EU national identifiers, IPv4/IPv6 addresses, AWS
/// access keys, vendor API keys, JWT tokens, and a generic <c>Bearer</c> /
/// <c>AccountKey</c> / <c>api_key</c> bucket.
/// </summary>
/// <remarks>
/// <para>
/// Rules are compiled once, when the first filter is created, and every filter
/// shares them. The filter is thread-safe — the compiled <see cref="Regex"/>
/// instances are stateless and the rule list is an immutable snapshot.
/// </para>
/// <para>
/// <b>What a pattern cannot find.</b> Names and postal addresses have no reliable shape, so no rule here claims to catch
/// them (#903). A deployment that must redact them replaces this filter: <see cref="IContentRedactionFilter"/> is
/// registered with <c>TryAddSingleton</c>, so a consumer's implementation (a named-entity recogniser, Azure AI Language
/// PII detection) registered first takes its place on every redaction path.
/// </para>
/// <para>
/// <b>Identifiers with check digits are confirmed before they are redacted.</b> IBANs and the EU national identifiers are
/// matched by shape and then by their own check digits (<see cref="IdentifierCheckDigits"/>), so a product code that
/// merely looks like one survives. They run before the broad digit rules, so a genuine one is tagged by what it is.
/// </para>
/// <para>
/// <b>JSON stays valid, and everything that is not redacted stays exactly as it was written.</b> The rules read each
/// name and value on its own, so a match can never take its closing quote. They read it decoded. All but the number
/// rules also read it with its escapes, and never split one. A redacted number becomes a string.
/// Text that is not one complete JSON document, or is longer than <see cref="MaxJsonLength"/>, is read as written and
/// with its escapes decoded, and everything either reading finds is removed.
/// </para>
/// <para>
/// The other rules are intentionally over-redactive: a random 9-digit string flagged as an SSN, or an internal-only IP
/// getting masked, is acceptable. Phone numbers are the exception (#973), because a rule broad enough for every format
/// also takes ids, dates and URLs. <see cref="PhoneNumbers"/> lists the formats it does not find. The SSN, credit-card
/// and phone rules also skip hashes and GUIDs (<see cref="HexIds"/>).
/// </para>
/// <para>
/// <b>Known limits.</b> A rule reads one JSON value at a time, so it does not find a number split across values, or a
/// label in one value with its secret in the next. An SSN whose groups are joined by marks outside
/// <see cref="RuleBoundary.GroupSeparator"/>, such as <c>;</c>, <c>|</c>, a comma or four spaces, is kept, because it
/// looks like a list of numbers. So is a number with check digits whose groups are joined only by a percent sign,
/// which reads as the start of a URL escape.
/// </para>
/// </remarks>
public sealed class DefaultContentRedactionFilter : IContentRedactionFilter
{
    /// <summary>
    /// How many levels of JSON escapes are decoded in text that is not complete JSON. One level covers a
    /// string in cut-off JSON. Each extra level covers JSON stored in a string inside that.
    /// </summary>
    private const int MaxEscapeLevels = 3;

    /// <summary>
    /// The longest text that is checked for JSON. Longer text can hold so many small values that running
    /// the rules on each one takes seconds, so it is read as text. A match can then take part of the JSON
    /// around a value, and only <see cref="MaxEscapeLevels"/> levels of escapes are decoded in all.
    /// </summary>
    private const int MaxJsonLength = 256 * 1024;

    /// <summary>
    /// Rules for these match overlapping runs of digits. They all read the same text, and everything any
    /// of them finds is removed. One after another, the first to match could take part of a longer number
    /// and leave the rest too short for the next.
    /// </summary>
    private static readonly RedactionCategory[] NumberCategories =
        [RedactionCategory.Ssn, RedactionCategory.CreditCard, RedactionCategory.Phone, RedactionCategory.IpAddress];

    private static readonly Lazy<ImmutableArray<CompiledRule>> BuiltInRules = new(BuildBuiltInRules);

    private readonly ImmutableArray<CompiledRule> _rules;

    /// <summary>
    /// Initializes the filter with the harness's built-in rule set.
    /// </summary>
    public DefaultContentRedactionFilter()
    {
        _rules = BuiltInRules.Value;
    }

    /// <inheritdoc />
    public string Redact(string? content, IReadOnlyList<RedactionCategory> categories)
    {
        if (string.IsNullOrEmpty(content) || categories is null || categories.Count == 0)
        {
            return content ?? string.Empty;
        }

        var enabled = new HashSet<RedactionCategory>(categories);
        var stages = _rules
            .Where(rule => enabled.Contains(rule.Category))
            .GroupBy(rule => NumberCategories.Contains(rule.Category) ? null : rule)
            .Select(stage => stage.ToArray())
            .ToArray();
        var wordStages = stages.Where(stage => !NumberCategories.Contains(stage[0].Category)).ToArray();
        IReadOnlyList<TextEdit> FindInText(string text) => FindEdits(text, stages, MaxEscapeLevels);
        IReadOnlyList<TextEdit> FindInWritten(string text) => FindEdits(text, wordStages, escapeLevels: 0);

        var json = content.Length <= MaxJsonLength
            ? new JsonTextEditor(FindInText, editWritten: FindInWritten).Edit(content)
            : null;
        var edits = json ?? FindInText(content);
        return new TracedText(content).Apply(edits).Text;
    }

    /// <summary>
    /// Runs the rules on <paramref name="text"/> as it is written. If it contains JSON escapes, also
    /// runs them on what those decode to, one level at a time. That covers JSON that is cut off, or that
    /// sits inside other text, where a letter or digit from an escape directly before a value can stop
    /// that value's rule from matching.
    /// </summary>
    /// <remarks>
    /// Each reading starts from the original text, and everything either one finds is removed. If the
    /// second reading started from the result of the first, a match that took an escape's digits and
    /// only part of a value would hide the rest of that value from it.
    /// </remarks>
    private static IReadOnlyList<TextEdit> FindEdits(
        string text, IReadOnlyList<CompiledRule[]> stages, int escapeLevels)
    {
        var result = new TracedText(text);
        foreach (var stage in stages)
            result = result.Apply(stage.Select(rule => Find(result.Text, rule)).Aggregate(TextEdit.Merge));

        var written = result.ToEdits();
        if (escapeLevels == 0)
            return written;

        var decoded = EscapedText.Decode(text, 0, text.Length);
        return decoded.HasEscapes
            ? TextEdit.Merge(written, decoded.ToSource(FindEdits(decoded.Text, stages, escapeLevels - 1)))
            : written;
    }

    private static ImmutableArray<CompiledRule> BuildBuiltInRules()
    {
        var b = ImmutableArray.CreateBuilder<CompiledRule>();

        // JWT must run before generic Bearer/api-key sweeps so the token body
        // is captured as the JWT category rather than a generic credential.
        b.Add(Compile(RedactionCategory.JwtToken,
            @"eyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+",
            "[REDACTED:JwtToken]"));

        // AWS access-key ids (AKIA…, ASIA…, AGPA…, AIDA…, AROA…).
        b.Add(Compile(RedactionCategory.AwsKey,
            @"(?<!(?<!%[0-9A-Fa-f])[A-Z])(?:AKIA|ASIA|AGPA|AIDA|AROA|AIPA|ANPA|ANVA|ASCA)[A-Z0-9]{16}(?![A-Z0-9])",
            "[REDACTED:AwsKey]"));

        // OpenAI-style secret keys — classic sk-… and the newer sk-proj-…/sk-{scope}-… shapes.
        b.Add(Compile(RedactionCategory.VendorApiKey,
            NoWordBefore + @"sk-[A-Za-z0-9_-]{20,}" + NoWordAfter,
            "[REDACTED:VendorApiKey]"));

        // GitHub personal-access and installation tokens.
        b.Add(Compile(RedactionCategory.VendorApiKey,
            NoWordBefore + @"(?:ghp|gho|ghs|ghr|ghu)_[A-Za-z0-9]{36,}" + NoWordAfter,
            "[REDACTED:VendorApiKey]"));

        b.Add(Compile(RedactionCategory.VendorApiKey,
            NoWordBefore + @"github_pat_[A-Za-z0-9_]{22,}" + NoWordAfter,
            "[REDACTED:VendorApiKey]"));

        // Slack bot/user/app/refresh/legacy tokens (xoxb-, xoxp-, xoxa-, xoxr-, xoxs-, xoxe-).
        b.Add(Compile(RedactionCategory.VendorApiKey,
            NoWordBefore + @"xox[baprse]-[A-Za-z0-9-]+" + NoWordAfter,
            "[REDACTED:VendorApiKey]"));

        // Slack app-level tokens — a distinct prefix shape from the xox* family above.
        b.Add(Compile(RedactionCategory.VendorApiKey,
            NoWordBefore + @"xapp-[A-Za-z0-9-]+" + NoWordAfter,
            "[REDACTED:VendorApiKey]"));

        // Emails — RFC 5322 simplified. Before the identifier rules: an address whose mailbox is an id (an Italian PEC
        // address built from a codice fiscale) must go whole, and an id redacted first would break the address apart.
        // A match starts only where its run of allowed characters starts. A later start in the same run reaches the
        // same @, so it cannot find anything new. Trying each one takes seconds on a long run of dots or dashes.
        b.Add(Compile(RedactionCategory.Email,
            @"(?<![A-Za-z0-9._%+-])[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}" + NoWordAfter,
            "[REDACTED:Email]"));

        // The identifier rules below spell out ASCII letter and digit classes and never use (?i): with IgnoreCase, [A-Z]
        // also matches the Kelvin sign (U+212A), and \d any Unicode digit, neither of which the check digits can read.

        // IBAN — country, check digits, then 11 to 30 letters and digits, spaced in fours or not. Upper case only, as banks
        // print them. Confirmed by its mod-97 check digits on the longest prefix that passes and ends where a group ends,
        // so running into the next capitalised word does not lose the IBAN.
        b.Add(Compile(RedactionCategory.Iban,
            @"[A-Z]{2}[0-9]{2}(?: ?[A-Z0-9]){11,30}(?![A-Z0-9])",
            "[REDACTED:Iban]",
            CheckDigits(IdentifierCheckDigits.IbanLength)));

        // An IBAN in fours, with anything but letters and digits between them.
        b.Add(Compile(RedactionCategory.Iban,
            GroupedNumber.Separated("[A-Z]{2}[0-9]{2}", "[A-Z0-9]{4}", "[A-Z0-9]{4}") +
            $"(?:{GroupedNumber.Separator}{GroupedNumber.Group("[A-Z0-9]{4}")}){{0,5}}" +
            $"(?:{GroupedNumber.Separator}{GroupedNumber.Group("[A-Z0-9]{1,3}")})?(?![A-Z0-9])",
            "[REDACTED:Iban]",
            CheckGroups(id => IdentifierCheckDigits.IbanLength(id) == id.Length)));

        // Spanish NIE (X/Y/Z, 7 digits, letter) and DNI (8 digits, letter), confirmed by the check letter.
        b.Add(Compile(RedactionCategory.EuNationalId,
            @"[XYZxyz][ -]?[0-9]{7}(?:[ -]?[A-Za-z](?![A-Za-z0-9])|-?[A-Z](?![A-Z0-9]))",
            "[REDACTED:EuNationalId]",
            CheckDigits(IdentifierCheckDigits.SpanishIdLength)));
        b.Add(Compile(RedactionCategory.EuNationalId,
            NoDigitBefore + @"[0-9]{8}(?:[ -]?[A-Za-z](?![A-Za-z0-9])|-?[A-Z](?![A-Z0-9]))",
            "[REDACTED:EuNationalId]",
            CheckDigits(IdentifierCheckDigits.SpanishIdLength)));

        b.Add(Compile(RedactionCategory.EuNationalId,
            $"(?:{GroupedNumber.OptionallySeparated("[XYZxyz]", "[0-9]{7}", "[A-Z]")}" +
            $"|{NoDigitBefore}{GroupedNumber.Separated("[0-9]{8}", "[A-Z]")})(?![A-Za-z0-9])",
            "[REDACTED:EuNationalId]",
            CheckGroups(id => id.Length == 9 && IdentifierCheckDigits.SpanishIdLength(id) > 0)));

        // Italian codice fiscale — surname and name letters, birth date and place, check character; digits may be
        // replaced by L-V (omocodia).
        b.Add(Compile(RedactionCategory.EuNationalId,
            NoWordBefore + @"[A-Za-z]{6}[0-9LMNPQRSTUVlmnpqrstuv]{2}[ABCDEHLMPRSTabcdehlmprst][0-9LMNPQRSTUVlmnpqrstuv]{2}[A-Za-z][0-9LMNPQRSTUVlmnpqrstuv]{3}[A-Za-z]" + NoWordAfter,
            "[REDACTED:EuNationalId]",
            CheckDigits(IdentifierCheckDigits.CodiceFiscaleLength)));

        // French NIR — sex, year, month, department (2A/2B for Corsica), commune, order, key; usually printed spaced.
        b.Add(Compile(RedactionCategory.EuNationalId,
            NoDigitBefore + GroupedNumber.OptionallySeparated(
                "[12]", "[0-9]{2}", "[0-9]{2}", "(?:[0-9]{2}|2[ABab])", "[0-9]{3}", "[0-9]{3}", "[0-9]{2}") + "(?![0-9])",
            "[REDACTED:EuNationalId]",
            CheckGroups(id => id.Length == 15 && IdentifierCheckDigits.FrenchNirLength(id) > 0)));

        // Belgian national number — YY.MM.DD-SSS.CC.
        b.Add(Compile(RedactionCategory.EuNationalId,
            NoDigitBefore + GroupedNumber.OptionallySeparated(
                "[0-9]{2}", "[0-9]{2}", "[0-9]{2}", "[0-9]{3}", "[0-9]{2}") + "(?![0-9])",
            "[REDACTED:EuNationalId]",
            CheckGroups(id => IdentifierCheckDigits.BelgianNationalNumberLength(id) > 0)));

        // US SSN — 3-2-4, with nothing, one space or one hyphen between the groups, or more unusual ones between them all.
        b.Add(Compile(RedactionCategory.Ssn,
            NoDigitBefore + $@"\d{{3}}(?:[-\s]?\d{{2}}[-\s]?|{GroupSeparator}\d{{2}}{GroupSeparator})\d{{4}}(?!\d)",
            "[REDACTED:Ssn]",
            UnlessInHexId));

        // Credit-card PAN — 13 or more digits with optional separators. Broad and intentionally noisy;
        // the trade-off is documented above. There is no maximum: with one, a number before the card
        // could use part of it up and leave the card's last group behind.
        b.Add(Compile(RedactionCategory.CreditCard,
            NoDigitBefore + @"\d(?:[ -]?\d){12,}(?!\d)",
            "[REDACTED:CreditCard]",
            UnlessInHexId));

        b.Add(Compile(RedactionCategory.CreditCard,
            CardNumbers.Pattern,
            "[REDACTED:CreditCard]",
            CheckGroups(CardNumbers.IsGenuine)));

        // Phone numbers. See PhoneNumbers for what counts as one.
        foreach (var shape in PhoneNumbers.Shapes)
        {
            b.Add(Compile(RedactionCategory.Phone,
                shape,
                "[REDACTED:Phone]",
                PhoneNumbers.GenuineLength));
        }

        // IPv4.
        b.Add(Compile(RedactionCategory.IpAddress,
            NoDigitBefore + @"(?:\d{1,3}\.){3}\d{1,3}(?!\d)",
            "[REDACTED:IpAddress]"));

        // IPv6, written out or with :: for its zeros.
        b.Add(Compile(RedactionCategory.IpAddress,
            Ipv6Addresses.FullPattern,
            "[REDACTED:IpAddress]"));
        b.Add(Compile(RedactionCategory.IpAddress,
            Ipv6Addresses.CompressedPattern,
            "[REDACTED:IpAddress]",
            (_, match) => Ipv6Addresses.CompressedLength(match)));

        // Generic credential patterns.
        b.Add(Compile(RedactionCategory.Generic,
            @"Bearer\s+[A-Za-z0-9\-._~+/]+=*",
            "Bearer [REDACTED]"));

        // #471: the guard recognizes both the bare [REDACTED] this rule itself produces and this
        // file's own categorized placeholders (e.g. [REDACTED:VendorApiKey]), so a Generic rule running
        // after a categorized one in the same pass doesn't rewrite an already-redacted value and
        // silently discard the more specific tag. Requires the placeholder to be the WHOLE value —
        // (?!\[REDACTED(?::[A-Za-z]+)?\](?![^;"'\s])) — not merely a prefix of it: independent security
        // review found the first fix's anchor (closing bracket only) still treated any value merely
        // PREFIXED with a well-formed placeholder (e.g. "[REDACTED:Foo]hunter2ACTUALSECRET") as
        // already-safe, skipping it entirely — trading one evasion string for an unbounded family of
        // them. The added (?![^;"'\s]) after the bracket asserts the placeholder is immediately followed
        // by a value terminator (or end of string), so only a value that IS exactly a placeholder is
        // left alone; anything with real content trailing it still gets redacted whole.
        b.Add(Compile(RedactionCategory.Generic,
            @"(?i)(AccountKey|Password|pwd|SharedAccessKey)\s*=\s*(?!\[REDACTED(?::[A-Za-z]+)?\](?![^;""'\s]))[^;""'\s]+",
            "$1=[REDACTED]"));

        // Azure SAS query signatures — sv=...&sp=...&se=...&sig=<value>. The other query
        // parameters that make up a SAS URL (sv, sp, se, spr, sr) are non-secret grants and
        // expiry metadata; sig is the actual signing token and the only one worth redacting.
        // A distinct rule from the AccountKey/SharedAccessKey one above: those cover connection
        // strings, this covers a URL query string, a different shape a SAS-signed blob/queue URL
        // is just as likely to appear as (e.g. a document ingest URI, per CLAUDE.md's own
        // recorded history of SAS tokens leaking through exception messages).
        b.Add(Compile(RedactionCategory.Generic,
            @"(?i)([?&]sig=)(?!\[REDACTED(?::[A-Za-z]+)?\](?![^&\s""']))[^&\s""']+",
            "$1[REDACTED]"));

        // A quoted value goes whole. The secret redactor, which can run later, skips a value that starts with a
        // marker, so it would leave everything after the first word.
        b.Add(Compile(RedactionCategory.Generic,
            @"(?i)(api[_-]?key|access[_-]?token|secret[_-]?key)\s*[=:]\s*(?!\[REDACTED(?::[A-Za-z]+)?\](?!\S))(?:""[^""]*""\S*|'[^']*'\S*|\S+)",
            "$1=[REDACTED]"));

        return b.ToImmutable();
    }

    // A caller-supplied match timeout, not just RegexOptions.Compiled: none of the built-in patterns
    // are catastrophically backtracking (bounded repetition throughout), but content reaching this
    // filter can originate from an external MCP server the caller does not control, so a timeout is
    // defense in depth against a future rule — or a consumer's own added rule — that isn't as careful.
    //
    // 2 seconds, not the 200ms this started at: this repo's sibling regex-based redactor
    // (Infrastructure.AI/Security/PatternSecretRedactor.cs) measured 100ms as too tight in
    // practice — it reproduced RegexMatchTimeoutException on a 20-character input under nothing
    // more exotic than a full-solution parallel test run, CPU scheduling contention alone, not
    // backtracking, pushed a trivial match past the deadline. This filter runs the same shape of
    // single flat scan (Redact() loops over a handful of independent patterns, same as that
    // sibling's regex-only path), so it carries the identical exposure and gets the identical,
    // already-proven fix rather than a tighter, untested value.
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(2);

    private static CompiledRule Compile(
        RedactionCategory category, string pattern, string replacement,
        Func<string, Match, int>? genuineLength = null)
        => new(category,
            new Regex(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout),
            replacement,
            genuineLength);

    private static Func<string, Match, int> CheckDigits(Func<string, int> genuineLength) =>
        (_, match) => genuineLength(match.Value);

    private static Func<string, Match, int> CheckGroups(Func<string, bool> isGenuine) =>
        (_, match) => GroupedNumber.GenuineLength(match, isGenuine);

    private static int UnlessInHexId(string text, Match match) => HexIds.Contains(text, match) ? 0 : match.Length;

    private static IReadOnlyList<TextEdit> Find(string text, CompiledRule rule) =>
        rule.GenuineLength is null ? TracedText.FindMatches(text, rule.Pattern, rule.Replacement) : FindConfirmed(text, rule);

    /// <summary>
    /// Finds what a rule whose matches must be confirmed would replace, walking the whole text rather than one regex pass.
    /// A match that does not start with a genuine identifier is skipped by one character and the search resumes there;
    /// one that does is kept up to the end of its genuine part, and the search resumes right after it. One pass would miss an identifier
    /// whose start a look-alike token swallowed ("REF AB12 DE89 …") and the second of two in a row, since a match can end
    /// partway through the next one. Each search sees the real text around it, so word boundaries stay true.
    /// </summary>
    private static List<TextEdit> FindConfirmed(string text, CompiledRule rule)
    {
        var edits = new List<TextEdit>();
        var position = 0;
        while (rule.Pattern.Match(text, position) is { Success: true } match)
        {
            var genuine = rule.GenuineLength!(text, match);
            if (genuine > 0)
                edits.Add(new TextEdit(match.Index, genuine, rule.Replacement));

            position = match.Index + Math.Max(genuine, 1);
        }

        return edits;
    }

    /// <param name="Category">The category the rule redacts.</param>
    /// <param name="Pattern">What a candidate looks like.</param>
    /// <param name="Replacement">What a redacted value becomes.</param>
    /// <param name="GenuineLength">
    /// For a rule whose matches must be confirmed: how many leading characters of a match, found in the given text,
    /// are genuine, or 0 for none.
    /// <see langword="null"/> when every match is redacted whole.
    /// </param>
    private sealed record CompiledRule(
        RedactionCategory Category, Regex Pattern, string Replacement, Func<string, Match, int>? GenuineLength);
}
