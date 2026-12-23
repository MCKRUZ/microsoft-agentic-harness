using System.Text.RegularExpressions;

namespace Infrastructure.AI.Telemetry.Redaction;

/// <summary>
/// Finds IPv6 addresses. In the compressed form, where <c>::</c> stands for zeros, a candidate must also
/// have a group of three or more characters that include a digit. Nearly every address does. That keeps
/// code names such as <c>dead::beef</c>, and the loopback address <c>::1</c>. An IPv4 address at the end
/// is left to the IPv4 rule.
/// </summary>
internal static class Ipv6Addresses
{
    // Letters may touch a group of four digits at either end.
    private const string Start = $"(?:{RuleBoundary.NoWordBefore}|(?=[0-9]{{4}}:))";
    private const string End = $"(?:{RuleBoundary.NoWordAfter}|(?<=:[0-9]{{4}}))";
    private const string Group = "[A-Fa-f0-9]{1,4}";
    private const string Groups = $"{Group}(?::{Group}){{0,6}}";

    /// <summary>Three to eight groups. This also matches times and hardware addresses.</summary>
    internal const string FullPattern = $"{Start}(?:{Group}:){{2,7}}{Group}{End}";

    /// <summary>What a compressed address looks like. <see cref="CompressedLength"/> confirms it.</summary>
    internal const string CompressedPattern =
        $"{Start}(?:{Groups})?::(?:{Groups}{End}|(?![A-Za-z0-9_]))";

    /// <summary>Returns the length of <paramref name="match"/> when it is an address, or 0.</summary>
    internal static int CompressedLength(Match match) =>
        match.Value.Split(':').Any(group => group.Length > 2 && group.Any(char.IsAsciiDigit))
            ? match.Length
            : 0;
}
