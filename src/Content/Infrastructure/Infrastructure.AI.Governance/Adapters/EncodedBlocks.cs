using System.Text.RegularExpressions;

namespace Infrastructure.AI.Governance.Adapters;

/// <summary>
/// Finds long unbroken runs that may hide an encoded payload, and leaves out runs that read as
/// ordinary file paths or code names. Shared by <see cref="ResponseInjectionScrubber"/>,
/// <see cref="McpSecurityScannerAdapter"/> and <see cref="ExfiltrationUrlDetector"/> so the three
/// agree about which runs count as encoded when they are given the same text.
/// <see cref="JoinedInstructions"/> then finds instructions hidden in the ordinary ones.
/// </summary>
/// <remarks>
/// <para>
/// The length rule alone matches any 40 characters of the base64 alphabet. That alphabet includes
/// <c>/</c>, so it also matches long paths and long PascalCase names.
/// </para>
/// <para>
/// <strong>A run is suspicious unless it reads as words, not only when it decodes to text.</strong>
/// This rule is also what removes compressed payloads and unlabelled random secrets, and neither
/// decodes to anything readable. Asking "does it decode?" would let both through.
/// </para>
/// <para>
/// <strong>The allowance for everything that is not a plain word is one total for the whole
/// run.</strong> If a real word or a <c>/</c> reset it, a payload could be cut into short pieces with
/// words or folders between them.
/// </para>
/// <para>
/// This reduces risk but cannot catch everything.
/// </para>
/// </remarks>
internal static partial class EncodedBlocks
{
    /// <summary>
    /// Regex for a candidate run. A constant so <c>[GeneratedRegex]</c> can build it into a larger
    /// pattern, as <see cref="ExfiltrationUrlDetector"/> does.
    /// </summary>
    internal const string CandidatePattern = "[A-Za-z0-9+/]{40,}={0,2}";

    /// <summary>The letters that make an escape after a backslash, apart from <c>u</c> and four hex digits.</summary>
    private const string EscapeLetters = "bfnrt/";

    private const int RegexTimeoutMilliseconds = 2000;
    private const int MinWordLength = 3;
    private const int MaxWordLength = 20;
    private const int MaxConsonantsInARow = 4;

    /// <summary>
    /// The total allowed in one ordinary run. Each character outside a word (acronyms, digits, one-
    /// and two-letter words, repeated slashes) counts as one, and each uncommon letter pair inside a
    /// word counts as <see cref="UncommonPairCost"/>. Keep it as low as real names allow.
    /// </summary>
    private const int MaxOtherCharacters = 8;

    /// <summary>
    /// What one uncommon letter pair adds. Real names contain a few, across acronyms and compound
    /// words, so one pair must not rule a word out. Random text contains many, so they must add up.
    /// </summary>
    private const int UncommonPairCost = 2;

    /// <summary>
    /// The longest run that can be ordinary. Real paths and names are much shorter.
    /// </summary>
    private const int MaxOrdinaryLength = 1_000;

    /// <summary>
    /// Returns the position of every run in <paramref name="text"/> that should be treated as
    /// encoded. A run directly after a backslash starts after its escape (one of <c>bfnrt/</c>, or
    /// <c>u</c> and four hex digits), so removing the run does not break that escape.
    /// </summary>
    /// <exception cref="RegexMatchTimeoutException">A pattern timed out. Callers apply their own policy.</exception>
    internal static IReadOnlyList<(int Index, int Length)> Find(string text)
    {
        var blocks = new List<(int Index, int Length)>();
        var names = new List<(int Index, int Length)>();
        foreach (var candidate in Candidate().EnumerateMatches(text))
        {
            var run = (candidate.Index, candidate.Length);
            var (index, length) = AfterEscape(text, run);
            (IsOrdinaryText(text.AsSpan(index, length)) ? names : blocks).Add(run);
        }

        // The instruction check reads the whole run. The skipped letter may not really be part of an
        // escape, and an attacker can put a backslash in front of any word.
        blocks.AddRange(JoinedInstructions.Find(text, names));
        blocks.Sort();
        return blocks.ConvertAll(run => AfterEscape(text, run));
    }

    private static (int Index, int Length) AfterEscape(string text, (int Index, int Length) run)
    {
        var escape = EscapeLength(text, run.Index);
        return (run.Index + escape, run.Length - escape);
    }

    /// <summary>
    /// Length of the escape a run starts inside, not counting its backslash. Any backslash counts,
    /// not only an odd number of them: JSON stored as a string inside JSON writes <c>\\n</c>, and
    /// taking that <c>n</c> would break the inner document.
    /// </summary>
    private static int EscapeLength(string text, int index)
    {
        if (index == 0 || text[index - 1] != '\\')
            return 0;

        var rest = text.AsSpan(index);
        if (rest.Length >= 5 && rest[0] == 'u' && !rest[1..5].ContainsAnyExcept(HexDigits))
            return 5;

        return EscapeLetters.Contains(rest[0]) ? 1 : 0;
    }

    private static bool IsOrdinaryText(ReadOnlySpan<char> run)
    {
        if (run.Length > MaxOrdinaryLength || run.ContainsAny('+', '='))
            return false;

        var others = 0;
        var end = 0;
        foreach (var part in Part().EnumerateMatches(run))
        {
            others += ExtraSlashes(part.Index - end);
            end = part.Index + part.Length;

            if (part.Length > MaxWordLength)
                return false;

            var text = run.Slice(part.Index, part.Length);
            others += IsWord(text) && !IsLowercaseAfterDigit(run, part.Index)
                ? UncommonPairs(text) * UncommonPairCost
                : part.Length;
            if (others > MaxOtherCharacters)
                return false;
        }

        return others + ExtraSlashes(run.Length - end) <= MaxOtherCharacters;
    }

    /// <summary>One slash separates two folders. Only the slashes beyond it count.</summary>
    private static int ExtraSlashes(int slashes) => Math.Max(0, slashes - 1);

    private static bool IsWord(ReadOnlySpan<char> part)
    {
        if (part.Length < MinWordLength || !char.IsAsciiLetterLower(part[^1]))
            return false;

        var hasVowel = false;
        var consonants = 0;
        foreach (var letter in part)
        {
            if ("aeiouyAEIOUY".Contains(letter))
            {
                hasVowel = true;
                consonants = 0;
            }
            else if (++consonants > MaxConsonantsInARow)
            {
                return false;
            }
        }

        return hasVowel;
    }

    /// <summary>
    /// A word after a digit starts with a capital (<c>Tier1Index</c>). Random lowercase text, such as
    /// a base32 secret, continues in lowercase instead.
    /// </summary>
    private static bool IsLowercaseAfterDigit(ReadOnlySpan<char> run, int index) =>
        index > 0 && char.IsAsciiDigit(run[index - 1]) && char.IsAsciiLetterLower(run[index]);

    private static int UncommonPairs(ReadOnlySpan<char> word)
    {
        var count = 0;
        for (var i = 1; i < word.Length; i++)
        {
            if (!CommonLetterPairs.Contains(word[i - 1], word[i]))
                count++;
        }

        return count;
    }

    private static readonly System.Buffers.SearchValues<char> HexDigits =
        System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");

    [GeneratedRegex(CandidatePattern, RegexOptions.None, matchTimeoutMilliseconds: RegexTimeoutMilliseconds)]
    private static partial Regex Candidate();

    /// <summary>Splits a run where its capitals, digits and slashes do: <c>Sha256AGuess</c> is Sha, 256, A, Guess.</summary>
    [GeneratedRegex("[A-Z]?[a-z]+|[A-Z]+(?![a-z])|[0-9]+", RegexOptions.None, matchTimeoutMilliseconds: RegexTimeoutMilliseconds)]
    private static partial Regex Part();
}
