using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Application.AI.Common.Interfaces.Telemetry;
using Domain.AI.Telemetry.Redaction;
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
/// Rules are compiled once at construction. The filter is thread-safe — the
/// compiled <see cref="Regex"/> instances are stateless after construction
/// and the rule list is held as an immutable snapshot.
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
/// merely looks like one survives. They are listed before the broad digit rules, so when both match the same text, it is
/// tagged by what it is.
/// </para>
/// <para>
/// <b>Number rules all read the same text.</b> Everything any of them finds is redacted, and matches that overlap are
/// redacted together. One after another, the first to match could take part of a longer number and leave the rest too
/// short for the next. The codice fiscale rule is mostly letters, so it runs on its own first. Every other number rule
/// needs a digit, and the IPv6 rules a colon, so a text with neither skips them.
/// </para>
/// <para>
/// <b>Numbers in no known format are still redacted.</b> The last number rule (<see cref="UnknownNumbers"/>) finds almost
/// any four or more digits, as the phone rule did before #973, and labels them as a phone number. While every other
/// number rule is on, it passes over plain numbers in JSON, dates, times, version numbers and hexadecimal ids, which those
/// rules still search, and it replaces a plain number in JSON whose name ends in a word for a secret with <c>null</c>.
/// </para>
/// <para>
/// The rule set is intentionally over-redactive: false positives (e.g. a random 9-digit string flagged as an SSN, an
/// internal-only IP getting masked) are acceptable. No set of patterns finds everything, so it is not a guarantee.
/// </para>
/// </remarks>
public sealed class DefaultContentRedactionFilter : IContentRedactionFilter
{
    /// <summary>How many digits a part of a match needs, when marks that can separate JSON values split the match.</summary>
    private const int MinPartDigits = 4;

    /// <summary>What a number in the <see cref="UnknownNumbers.NullGroup"/> group becomes.</summary>
    private const string JsonNull = "null";

    /// <summary>
    /// The rules in the order they run. The number rules are one stage, at the place of the first; every other rule is a
    /// stage of its own.
    /// </summary>
    private readonly ImmutableArray<ImmutableArray<CompiledRule>> _stages;

    /// <summary>
    /// Initializes the filter with the harness's built-in rule set.
    /// </summary>
    public DefaultContentRedactionFilter()
    {
        _stages = [.. BuildBuiltInRules().GroupBy(rule => rule.ReadsJsonCodes ? null : rule).Select(stage => stage.ToImmutableArray())];
    }

    /// <inheritdoc />
    public string Redact(string? content, IReadOnlyList<RedactionCategory> categories)
    {
        if (string.IsNullOrEmpty(content) || categories is null || categories.Count == 0)
        {
            return content ?? string.Empty;
        }

        var enabled = new HashSet<RedactionCategory>(categories);
        var searchedElsewhere = UnknownNumbers.IsSearchedElsewhere(enabled);
        Func<CompiledRule, bool> runs = rule => enabled.Contains(rule.Category) && rule.RunsWhen(searchedElsewhere);
        var result = content;
        foreach (var stage in _stages)
        {
            var rules = stage.Where(runs).ToArray();
            if (rules.Length == 0)
                continue;

            var first = rules[0];
            result = first.GenuineLength is null
                ? first.Pattern.Replace(result, first.Replacement)
                : ApplyStage(result, first.ReadsJsonCodes, rules);
        }
        return result;
    }

    /// <summary>
    /// Applies a stage of rules whose matches must be confirmed. The stage that reads JSON escapes holds the number rules,
    /// so a text with no digit and no colon is returned as it is.
    /// </summary>
    private static string ApplyStage(string content, bool readsJsonCodes, IEnumerable<CompiledRule> rules)
    {
        if (!readsJsonCodes)
            return ApplyConfirmed(JsonCodeText.AsWritten(content), rules);

        var text = JsonCodeText.Read(content);
        return MayHoldNumber(text.Text) ? ApplyConfirmed(text, rules) : content;
    }

    /// <summary>Whether <paramref name="text"/> has a digit, which every number rule needs, or a colon, which IPv6 needs.</summary>
    private static bool MayHoldNumber(string text)
    {
        foreach (var character in text)
        {
            if (character == ':' || char.IsDigit(character))
                return true;
        }

        return false;
    }

    /// <summary>The patterns of the number rules, which <see cref="ApplyStage"/> skips for a text with no digit and no colon.</summary>
    internal static IEnumerable<Regex> NumberRulePatterns =>
        BuildBuiltInRules().Where(rule => rule.ReadsJsonCodes).Select(rule => rule.Pattern);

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
            @"\b(?:AKIA|ASIA|AGPA|AIDA|AROA|AIPA|ANPA|ANVA|ASCA)[A-Z0-9]{16}\b",
            "[REDACTED:AwsKey]"));

        // OpenAI-style secret keys — classic sk-… and the newer sk-proj-…/sk-{scope}-… shapes.
        b.Add(Compile(RedactionCategory.VendorApiKey,
            @"\bsk-[A-Za-z0-9_-]{20,}\b",
            "[REDACTED:VendorApiKey]"));

        // GitHub personal-access and installation tokens.
        b.Add(Compile(RedactionCategory.VendorApiKey,
            @"\b(?:ghp|gho|ghs|ghr|ghu)_[A-Za-z0-9]{36,}\b",
            "[REDACTED:VendorApiKey]"));

        b.Add(Compile(RedactionCategory.VendorApiKey,
            @"\bgithub_pat_[A-Za-z0-9_]{22,}\b",
            "[REDACTED:VendorApiKey]"));

        // Slack bot/user/app/refresh/legacy tokens (xoxb-, xoxp-, xoxa-, xoxr-, xoxs-, xoxe-).
        b.Add(Compile(RedactionCategory.VendorApiKey,
            @"\bxox[baprse]-[A-Za-z0-9-]+\b",
            "[REDACTED:VendorApiKey]"));

        // Slack app-level tokens — a distinct prefix shape from the xox* family above.
        b.Add(Compile(RedactionCategory.VendorApiKey,
            @"\bxapp-[A-Za-z0-9-]+\b",
            "[REDACTED:VendorApiKey]"));

        // Emails — RFC 5322 simplified. Before the identifier rules: an address whose mailbox is an id (an Italian PEC
        // address built from a codice fiscale) must go whole, and an id redacted first would break the address apart.
        b.Add(Compile(RedactionCategory.Email,
            @"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b",
            "[REDACTED:Email]"));

        // The identifier rules below spell out ASCII letter and digit classes and never use (?i): with IgnoreCase, [A-Z]
        // also matches the Kelvin sign (U+212A), and \d any Unicode digit, neither of which the check digits can read.

        // Italian codice fiscale — surname and name letters, birth date and place, check character; digits may be
        // replaced by L-V (omocodia). It reads the text as written, because the letter after a backslash can be its first.
        b.Add(Compile(RedactionCategory.EuNationalId,
            @"\b[A-Za-z]{6}[0-9LMNPQRSTUVlmnpqrstuv]{2}[ABCDEHLMPRSTabcdehlmprst][0-9LMNPQRSTUVlmnpqrstuv]{2}[A-Za-z][0-9LMNPQRSTUVlmnpqrstuv]{3}[A-Za-z]\b",
            "[REDACTED:EuNationalId]",
            CheckDigits(IdentifierCheckDigits.CodiceFiscaleLength)));

        // IBAN — country, check digits, then 11 to 30 letters and digits, spaced in fours or not. Upper case only, as banks
        // print them. Confirmed by its mod-97 check digits on the longest prefix that passes and ends where a group ends,
        // so running into the next capitalised word does not lose the IBAN.
        b.Add(CompileNumber(RedactionCategory.Iban,
            @"[A-Z]{2}[0-9]{2}(?: ?[A-Z0-9]){11,30}(?![A-Z0-9])",
            "[REDACTED:Iban]",
            CheckDigits(IdentifierCheckDigits.IbanLength)));

        // An IBAN in fours, with anything but letters and digits between them.
        b.Add(CompileNumber(RedactionCategory.Iban,
            GroupedNumber.Separated("[A-Z]{2}[0-9]{2}", "[A-Z0-9]{4}", "[A-Z0-9]{4}") +
            $"(?:{GroupedNumber.Separator}{GroupedNumber.Group("[A-Z0-9]{4}")}){{0,5}}" +
            $"(?:{GroupedNumber.Separator}{GroupedNumber.Group("[A-Z0-9]{1,3}")})?(?![A-Z0-9])",
            "[REDACTED:Iban]",
            CheckGroups(id => IdentifierCheckDigits.IbanLength(id) == id.Length)));

        // Spanish NIE (X/Y/Z, 7 digits, letter) and DNI (8 digits, letter), confirmed by the check letter.
        b.Add(CompileNumber(RedactionCategory.EuNationalId,
            @"[XYZxyz][ -]?[0-9]{7}(?:[ -]?[A-Za-z](?![A-Za-z0-9])|-?[A-Z](?![A-Z0-9]))",
            "[REDACTED:EuNationalId]",
            CheckDigits(IdentifierCheckDigits.SpanishIdLength)));
        b.Add(CompileNumber(RedactionCategory.EuNationalId,
            NoDigitBefore + @"[0-9]{8}(?:[ -]?[A-Za-z](?![A-Za-z0-9])|-?[A-Z](?![A-Z0-9]))",
            "[REDACTED:EuNationalId]",
            CheckDigits(IdentifierCheckDigits.SpanishIdLength)));

        b.Add(CompileNumber(RedactionCategory.EuNationalId,
            $"(?:{GroupedNumber.OptionallySeparated("[XYZxyz]", "[0-9]{7}", "[A-Z]")}" +
            $"|{NoDigitBefore}{GroupedNumber.Separated("[0-9]{8}", "[A-Z]")})(?![A-Za-z0-9])",
            "[REDACTED:EuNationalId]",
            CheckGroups(id => id.Length == 9 && IdentifierCheckDigits.SpanishIdLength(id) > 0)));

        // French NIR — sex, year, month, department (2A/2B for Corsica), commune, order, key; usually printed spaced.
        b.Add(CompileNumber(RedactionCategory.EuNationalId,
            NoDigitBefore + GroupedNumber.OptionallySeparated(
                "[12]", "[0-9]{2}", "[0-9]{2}", "(?:[0-9]{2}|2[ABab])", "[0-9]{3}", "[0-9]{3}", "[0-9]{2}") + "(?![0-9])",
            "[REDACTED:EuNationalId]",
            CheckGroups(id => id.Length == 15 && IdentifierCheckDigits.FrenchNirLength(id) > 0)));

        // Belgian national number — YY.MM.DD-SSS.CC.
        b.Add(CompileNumber(RedactionCategory.EuNationalId,
            NoDigitBefore + GroupedNumber.OptionallySeparated(
                "[0-9]{2}", "[0-9]{2}", "[0-9]{2}", "[0-9]{3}", "[0-9]{2}") + "(?![0-9])",
            "[REDACTED:EuNationalId]",
            CheckGroups(id => IdentifierCheckDigits.BelgianNationalNumberLength(id) > 0)));

        // US SSN — 3-2-4, with nothing, one space or one hyphen between the groups, or more unusual ones between them all.
        b.Add(CompileNumber(RedactionCategory.Ssn,
            NoDigitBefore + $@"\d{{3}}(?:[-\s]?\d{{2}}[-\s]?|{GroupSeparator}\d{{2}}{GroupSeparator})\d{{4}}(?!\d)",
            "[REDACTED:Ssn]",
            HexIds.GenuineLength));

        // Credit-card PAN — 13 or more digits with optional separators. Broad and intentionally noisy;
        // the trade-off is documented above. There is no maximum: with one, a number before the card
        // could use part of it up and leave the card's last group behind.
        b.Add(CompileNumber(RedactionCategory.CreditCard,
            NoDigitBefore + @"\d(?:[ -]?\d){12,}(?!\d)",
            "[REDACTED:CreditCard]",
            HexIds.GenuineLength));

        b.Add(CompileNumber(RedactionCategory.CreditCard,
            CardNumbers.Pattern,
            "[REDACTED:CreditCard]",
            CheckGroups(CardNumbers.IsGenuine)));

        // Phone numbers. See PhoneNumbers for what counts as one.
        foreach (var shape in PhoneNumbers.Shapes)
        {
            b.Add(CompileNumber(RedactionCategory.Phone,
                shape,
                "[REDACTED:Phone]",
                PhoneNumbers.GenuineLength));
        }

        // IPv4.
        b.Add(CompileNumber(RedactionCategory.IpAddress,
            NoDigitBefore + @"(?:\d{1,3}\.){3}\d{1,3}(?!\d)",
            "[REDACTED:IpAddress]"));

        // IPv6, written out or with :: for its zeros.
        b.Add(CompileNumber(RedactionCategory.IpAddress,
            Ipv6Addresses.FullPattern,
            "[REDACTED:IpAddress]"));
        b.Add(CompileNumber(RedactionCategory.IpAddress,
            Ipv6Addresses.CompressedPattern,
            "[REDACTED:IpAddress]",
            Ipv6Addresses.CompressedLength));

        // Any other number. Last, so a number another rule also matches is labelled by that rule. It passes over ordinary
        // numbers only while the rules that still search them are on.
        b.Add(CompileNumber(RedactionCategory.Phone,
            UnknownNumbers.Pattern,
            "[REDACTED:Phone]",
            HexIds.GenuineLength) with { WhenSearchedElsewhere = true });
        b.Add(CompileNumber(RedactionCategory.Phone, UnknownNumbers.AnyNumber, "[REDACTED:Phone]")
            with { WhenSearchedElsewhere = false });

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
        //
        // Code names members after these settings (`options.Password = default;`); a value that is a
        // language keyword such as `default` or `null` is code, not a credential (CodeKeywordValue).
        b.Add(Compile(RedactionCategory.Generic,
            @"(?i)(AccountKey|Password|pwd|SharedAccessKey)\s*(?:(?:==|=>)(?=\S)|=(?![=>]))\s*" + CodeKeywordValue
                + @"(?!\[REDACTED(?::[A-Za-z]+)?\](?![^;""'\s]))[^;""'\s]+",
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

        // Besides `=` and `:`, the rule recognises `:=`, `=>` and comparison operators in front of a value.
        b.Add(Compile(RedactionCategory.Generic,
            @"(?i)(api[_-]?key|access[_-]?token|secret[_-]?key)\s*(?::=|(?>===|!==?|=>|==)(?=\s*[""']|\S)|=(?![=>])|:(?!=))\s*"
                + CodeKeywordValue + @"(?!\[REDACTED(?::[A-Za-z]+)?\](?!\S))\S+",
            "$1=[REDACTED]"));

        return b.ToImmutable();
    }

    /// <summary>
    /// A lookahead that refuses a value that is wholly a language keyword, the way ordinary code assigns
    /// one to a member named after a credential setting. The keywords are <c>default</c>, <c>null</c>,
    /// <c>true</c>, <c>false</c>, <c>new</c> and <c>await</c>, plus <c>default!</c>, <c>null!</c>,
    /// <c>new()</c> and <c>default(T)</c>. The keyword may be followed by any of <c>;,)]}</c> and must
    /// then end.
    /// </summary>
    private const string CodeKeywordValue =
        @"(?!(?:(?:default|null)!?|true|false|new|await|new\(\)|default\([A-Za-z_][\w.<>?\[\]]*\))[;,)\]}]*(?:\s|$))";

    // A caller-supplied match timeout, not just RegexOptions.Compiled: none of the built-in patterns
    // are catastrophically backtracking (bounded repetition throughout), but content reaching this
    // filter can originate from an external MCP server the caller does not control, so a timeout is
    // defense in depth against a future rule — or a consumer's own added rule — that isn't as careful.
    //
    // 2 seconds, not the 200ms this started at: this repo's sibling regex-based redactor
    // (Infrastructure.AI/Security/PatternSecretRedactor.cs) measured 100ms as too tight in
    // practice — it reproduced RegexMatchTimeoutException on a 20-character input under nothing
    // more exotic than a full-solution parallel test run, CPU scheduling contention alone, not
    // backtracking, pushed a trivial match past the deadline. Every match here is just as exposed to
    // that, so it gets the identical, already-proven fix rather than a tighter, untested value.
    internal static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(2);

    private static CompiledRule Compile(
        RedactionCategory category, string pattern, string replacement,
        Func<string, Match, int>? genuineLength = null)
        => new(category,
            new Regex(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout),
            replacement,
            genuineLength);

    /// <summary>
    /// A rule that reads JSON escapes as characters. Without a check, every match is redacted whole. Every match must
    /// contain a digit or a colon: a text with neither skips these rules (<see cref="ApplyStage"/>).
    /// </summary>
    private static CompiledRule CompileNumber(
        RedactionCategory category, string pattern, string replacement,
        Func<string, Match, int>? genuineLength = null)
        => Compile(category, pattern, replacement, genuineLength ?? ((_, match) => match.Length))
            with { ReadsJsonCodes = true };

    private static Func<string, Match, int> CheckDigits(Func<string, int> genuineLength) =>
        (_, match) => genuineLength(match.Value);

    private static Func<string, Match, int> CheckGroups(Func<string, bool> isGenuine) =>
        (_, match) => GroupedNumber.GenuineLength(match, isGenuine);

    /// <summary>
    /// Replaces everything that any of the <paramref name="rules"/> find in the same text. Returns the same string when
    /// they find nothing. Matches that overlap are replaced together (<see cref="ReplacementOf"/>).
    /// </summary>
    private static string ApplyConfirmed(JsonCodeText text, IEnumerable<CompiledRule> rules)
    {
        var merged = new List<Found>();
        foreach (var found in rules.SelectMany(rule => FindConfirmed(text.Text, rule)).OrderBy(found => found.Start))
        {
            if (merged.Count == 0 || found.Start >= merged[^1].End)
            {
                merged.Add(found);
                continue;
            }

            var last = merged[^1];
            merged[^1] = new Found(last.Start, Math.Max(last.End, found.End), ReplacementOf(last, found));
        }

        if (merged.Count == 0)
            return text.Source;

        var result = new System.Text.StringBuilder(text.Source.Length);
        var copied = 0;
        foreach (var found in merged)
        {
            result.Append(text.Source, copied, text.SourcePosition(found.Start) - copied).Append(found.Replacement);
            copied = text.SourcePosition(found.End);
        }

        return result.Append(text.Source, copied, text.Source.Length - copied).ToString();
    }

    /// <summary>
    /// Finds what a rule whose matches must be confirmed would replace, walking the whole text rather than one regex
    /// pass. A match that does not start with a genuine value is skipped by one character and the search resumes there;
    /// one that does is kept up to the end of its genuine part, and the search resumes right after it. One pass would
    /// miss an identifier whose start a look-alike token swallowed ("REF AB12 DE89 …") and the second of two in a row,
    /// since a match can end partway through the next one. Each search sees the real text around it, so the checks on
    /// what comes before and after a value stay true. A match in the <see cref="UnknownNumbers.PassOverGroup"/> group is
    /// skipped whole, and one in the <see cref="UnknownNumbers.NullGroup"/> group becomes <see cref="JsonNull"/>.
    /// </summary>
    /// <remarks>
    /// A match with marks that can separate JSON values is replaced in parts, and the search resumes after the first.
    /// As with numbers in no known format, a part needs at least <see cref="MinPartDigits"/> digits.
    /// </remarks>
    private static IEnumerable<Found> FindConfirmed(string text, CompiledRule rule)
    {
        var position = 0;
        while (rule.Pattern.Match(text, position) is { Success: true } match)
        {
            if (match.Groups[UnknownNumbers.PassOverGroup].Success)
            {
                position = match.Index + Math.Max(match.Length, 1);
                continue;
            }

            if (match.Groups[UnknownNumbers.NullGroup].Success)
            {
                yield return new Found(match.Index, match.Index + match.Length, JsonNull);
                position = match.Index + match.Length;
                continue;
            }

            var genuine = rule.GenuineLength!(text, match);
            if (genuine == 0)
            {
                position = match.Index + 1;
                continue;
            }

            var parts = GroupedNumber.SplitAtJsonMarks(text, match, genuine);
            foreach (var (start, end) in parts)
            {
                if (parts.Count == 1 || text[start..end].Count(char.IsDigit) >= MinPartDigits)
                    yield return new Found(start, end, rule.Replacement);
            }

            position = parts[0].End;
        }
    }

    /// <summary>
    /// The replacement for two overlapping matches: that of the longer one, or of the first when they are the same length,
    /// unless the second keeps JSON valid.
    /// </summary>
    private static string ReplacementOf(Found first, Found second)
    {
        var (firstLength, secondLength) = (first.End - first.Start, second.End - second.Start);
        if (firstLength != secondLength)
            return secondLength > firstLength ? second.Replacement : first.Replacement;

        return second.Replacement == JsonNull ? JsonNull : first.Replacement;
    }

    /// <summary>Part of a text to replace, from <paramref name="Start"/> up to <paramref name="End"/>.</summary>
    private readonly record struct Found(int Start, int End, string Replacement);

    /// <param name="Category">The category the rule redacts.</param>
    /// <param name="Pattern">What a candidate looks like.</param>
    /// <param name="Replacement">What a redacted value becomes.</param>
    /// <param name="GenuineLength">
    /// For a rule whose matches must be confirmed: how many leading characters of a match, found in the given text,
    /// are genuine, or 0 for none. A match in the <see cref="UnknownNumbers.PassOverGroup"/> or
    /// <see cref="UnknownNumbers.NullGroup"/> group is never checked.
    /// <see langword="null"/> when every match is redacted whole.
    /// </param>
    private sealed record CompiledRule(
        RedactionCategory Category, Regex Pattern, string Replacement, Func<string, Match, int>? GenuineLength)
    {
        /// <summary>Whether the rule searches the text with its JSON escapes read as characters.</summary>
        public bool ReadsJsonCodes { get; init; }

        /// <summary>
        /// <see langword="null"/> when the rule runs whichever categories are on. Otherwise it runs only when this equals
        /// whether every rule that searches what <see cref="UnknownNumbers.Pattern"/> passes over is on
        /// (<see cref="UnknownNumbers.IsSearchedElsewhere"/>).
        /// </summary>
        public bool? WhenSearchedElsewhere { get; init; }

        /// <summary>Whether the rule runs, given whether every rule that searches what the backup rule passes over is on.</summary>
        public bool RunsWhen(bool searchedElsewhere) => WhenSearchedElsewhere is not { } wanted || wanted == searchedElsewhere;
    }
}
