namespace Infrastructure.AI.Governance.Adapters;

/// <summary>
/// Which letters commonly follow which in English. Random text can have vowels in the right places,
/// but it keeps producing pairs English almost never uses, such as <c>qx</c>.
/// </summary>
/// <remarks>
/// The pairs are the most frequent ones that together cover 99.99% of the letter pairs in the prose
/// (words written entirely in lowercase) of the .NET 10.0.15 reference documentation. They do not
/// come from this repository's own names, so they are not fitted to them.
/// </remarks>
internal static class CommonLetterPairs
{
    /// <summary>One entry per first letter, in alphabetical order: the letters that commonly follow it.</summary>
    private static readonly string[] Followers =
    [
        "bcdefgijklmnpqrstuvwxyz", // a
        "abdeijklnoprstuy", // b
        "acehiklnopqrstuy", // c
        "abcdegijlnoprstuvwxy", // d
        "abcdefghiklmnopqrstuvwxy", // e
        "aefilorstuwy", // f
        "aeghilmnorstuy", // g
        "aeilmnorstuy", // h
        "abcdefgklmnopqrstuvxz", // i
        "eou", // j
        "aeginpsuw", // k
        "abcdefgilnoprstuvwyz", // l
        "abeilmnopsu", // m
        "abcdefghiklmnopqrstuvwy", // n
        "abcdefgijklmnoprstuvwx", // o
        "abdeghilmoprstuy", // p
        "arsu", // q
        "abcdefghiklmnoprstuvwy", // r
        "acefhiklmnopqrstuvwy", // s
        "abcefghilmnoprstuwy", // t
        "abcdefgilmnoprst", // u
        "abcehilmnopqrs", // v
        "aehilnors", // w
        "aceimopstxy", // x
        "aeilmnoprstw", // y
        "aeio", // z
    ];

    /// <summary>Whether an ASCII letter pair is common. Case is ignored.</summary>
    internal static bool Contains(char first, char second) =>
        Followers[char.ToLowerInvariant(first) - 'a'].Contains(char.ToLowerInvariant(second));
}
