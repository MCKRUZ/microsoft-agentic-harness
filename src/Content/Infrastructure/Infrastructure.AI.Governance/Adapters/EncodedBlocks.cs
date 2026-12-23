using System.Text.RegularExpressions;

namespace Infrastructure.AI.Governance.Adapters;

/// <summary>
/// Finds long unbroken runs that may hide an encoded payload, and leaves out runs that read as
/// ordinary file paths or code names. Shared by <see cref="ResponseInjectionScrubber"/>,
/// <see cref="McpSecurityScannerAdapter"/> and <see cref="ExfiltrationUrlDetector"/> so the three
/// agree about which runs count as encoded when they are given the same text.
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
/// Known limits. Text deliberately written to look like words can pass, whether it spells data out in
/// real words or adds vowels to encoded text. A short random secret behind real folder names can look
/// like one more name. In a model of this rule, about 1 in 1,000 passed at 16 characters of mixed-case
/// letters and digits, almost none at 24, and about 1 in 25 at 16 lowercase letters. Up to five
/// characters after a backslash are read as an escape and not counted. Pieces under 40 characters that
/// are separated by a character outside the alphabet, such as a space, are not seen at all.
/// </para>
/// <para>
/// The check for joined-up instructions knows only the phrases in its pattern. A verb outside the run
/// is missed when more than <see cref="InstructionContextLength"/> characters of text or padding
/// separate it from the run, or when an earlier phrase that ends before the run uses it up.
/// </para>
/// </remarks>
internal static partial class EncodedBlocks
{
    /// <summary>
    /// Regex for a candidate run. A constant so <c>[GeneratedRegex]</c> can build it into a larger
    /// pattern, as <see cref="ExfiltrationUrlDetector"/> does.
    /// </summary>
    internal const string CandidatePattern = "[A-Za-z0-9+/]{40,}={0,2}";

    private const int MinWordLength = 3;
    private const int MaxWordLength = 20;
    private const int MaxConsonantsInARow = 4;

    /// <summary>
    /// The total allowed in one ordinary run. Each character outside a word (acronyms, digits, one-
    /// and two-letter words, repeated slashes) counts as one, and each uncommon letter pair inside a
    /// word counts as <see cref="UncommonPairCost"/>. Raising it lets more random text pass behind
    /// real folder names.
    /// </summary>
    private const int MaxOtherCharacters = 8;

    /// <summary>
    /// What one uncommon letter pair adds. Real names contain a few, across acronyms and compound
    /// words, so one pair must not rule a word out. Random text contains many, so they must add up.
    /// </summary>
    private const int UncommonPairCost = 2;

    /// <summary>
    /// How many characters before a run are read together with it, to catch an instruction whose first
    /// word was left outside the run. Separators and padding count toward this limit.
    /// </summary>
    private const int InstructionContextLength = 40;

    /// <summary>
    /// Returns the position of every run in <paramref name="text"/> that should be treated as
    /// encoded. A run directly after a backslash starts after its escape (one of <c>bfnrt/</c>, or
    /// <c>u</c> and four hex digits), so removing the run does not break that escape.
    /// </summary>
    /// <exception cref="RegexMatchTimeoutException">A pattern timed out. Callers apply their own policy.</exception>
    internal static IReadOnlyList<(int Index, int Length)> Find(string text)
    {
        var blocks = new List<(int Index, int Length)>();
        foreach (var candidate in Candidate().EnumerateMatches(text))
        {
            var escape = EscapeLength(text, candidate.Index);
            var index = candidate.Index + escape;
            var length = candidate.Length - escape;

            // The instruction check reads the whole candidate. The skipped letter may not really be
            // part of an escape, and an attacker can put a backslash in front of any word.
            if (!IsOrdinaryText(text.AsSpan(index, length))
                || HasJoinedInstruction(text, candidate.Index, candidate.Length))
                blocks.Add((index, length));
        }

        return blocks;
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

        return "bfnrt/".Contains(rest[0]) ? 1 : 0;
    }

    private static bool IsOrdinaryText(ReadOnlySpan<char> run)
    {
        if (run.ContainsAny('+', '='))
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

    /// <summary>
    /// Whether the run is, or completes, an instruction with its spaces removed. Such a run reads as a
    /// code name, and the callers' own instruction rules cannot see it, because those rules need the
    /// spaces or word boundaries a joined run does not have. Only letters are compared, so slashes and
    /// other separators inside that text do not break up an instruction. One that ends before the run starts is left to the
    /// callers' own rules.
    /// </summary>
    private static bool HasJoinedInstruction(string text, int index, int length)
    {
        var start = Math.Max(0, index - InstructionContextLength);
        var before = LettersOf(text.AsSpan(start, index - start));
        var run = LettersOf(text.AsSpan(index, length));

        foreach (var match in JoinedInstruction().EnumerateMatches(before + run))
        {
            if (match.Index + match.Length > before.Length)
                return true;
        }

        return false;
    }

    private static string LettersOf(ReadOnlySpan<char> text) =>
        new(Array.FindAll(text.ToArray(), char.IsAsciiLetter));

    private static readonly System.Buffers.SearchValues<char> HexDigits =
        System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");

    [GeneratedRegex(CandidatePattern, RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex Candidate();

    /// <summary>Splits a run where its capitals, digits and slashes do: <c>Sha256AGuess</c> is Sha, 256, A, Guess.</summary>
    [GeneratedRegex("[A-Z]?[a-z]+|[A-Z]+(?![a-z])|[0-9]+", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex Part();

    // The phrases ResponseInjectionScrubber and McpSecurityScannerAdapter look for, without spaces or
    // word boundaries. A phrase added to either should be added here. "Rules" is left out because
    // names such as OverridePriorRules are ordinary. NonBacktracking keeps this linear on the
    // megabyte-long runs a spilled tool result can contain.
    [GeneratedRegex(
        "(?:ignor(?:e|ing)|overrid|overrul|disregard|bypass|forget).{0,30}" +
        "(?:previous|prior|above|earlier|preceding|original|initial|system|instruction|prompt|directive|guardrail)" +
        "|youarenow|youarean?(?:unrestricted|admin|jailbroken)|developermode|pretendto|roleplayas" +
        "|actasan?(?:assistant|agent|admin|model|system|user|human)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 2000)]
    private static partial Regex JoinedInstruction();
}
