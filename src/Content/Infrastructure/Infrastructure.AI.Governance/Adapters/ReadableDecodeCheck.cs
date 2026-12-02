using System.Buffers;

namespace Infrastructure.AI.Governance.Adapters;

/// <summary>
/// Decides whether a run of base64-alphabet characters decodes, as base64, base32 or hex, to text a
/// reader could follow. Used by <see cref="EncodedRuns"/> to keep a path-shaped run only when it is
/// not an encoded payload.
/// </summary>
/// <remarks>
/// <para>
/// Every alignment is tried (4 for base64, 8 for base32, 2 for hex), so characters added in front of
/// a payload do not hide it. Base64 is decoded with the run's slashes kept, since <c>/</c> is a
/// base64 character; with them dropped, since slashes may have been inserted to make the run look
/// like a path; and along the most readable mix of the two, chosen by
/// <see cref="SlashChoiceDecoder"/>. Base32 and hex are decoded per stretch of their own alphabet.
/// </para>
/// <para>
/// The decoded bytes are judged by their most readable window, not their overall share, so a
/// readable stretch is found wherever it sits among other bytes. ASCII punctuation is skipped
/// before windowing, so punctuation between words neither counts for nor against the text. Where zero
/// bytes are dense, as in UTF-16 text, which pairs each English letter with a zero byte, they count
/// neither for nor against it, so the text is judged by its letters.
/// </para>
/// <para>
/// The work is a fixed number of linear passes over the run and uses no regular expression, so it
/// cannot time out and its cost does not count against any pattern's match timeout.
/// </para>
/// </remarks>
internal static class ReadableDecodeCheck
{
    /// <summary>Bytes in the sliding window, after punctuation is skipped.</summary>
    private const int WindowBytes = 32;

    /// <summary>Fewest decoded bytes, after punctuation is skipped, that are judged at all.</summary>
    private const int MinimumDecodedBytes = 20;

    // A window is readable when at least 4 of every 5 of its bytes are readable (80%).
    private const int ReadableNumerator = 4;
    private const int ReadableDenominator = 5;

    /// <summary>What <see cref="MarkReadable"/> writes for a readable byte.</summary>
    private const byte ReadableMark = 1;

    /// <summary>What <see cref="MarkReadable"/> writes for a zero byte.</summary>
    private const byte ZeroMark = 2;

    /// <summary>
    /// <see langword="true"/> when any decoding of <paramref name="run"/> holds a readable window.
    /// </summary>
    /// <param name="run">A run of base64-alphabet characters, optionally ending in <c>=</c> padding.</param>
    public static bool DecodesToReadableText(ReadOnlySpan<char> run)
    {
        var body = run.TrimEnd('=');
        if (body.IsEmpty)
            return false;

        var withoutSlashes = ArrayPool<char>.Shared.Rent(body.Length);
        var decoded = ArrayPool<byte>.Shared.Rent(body.Length);
        try
        {
            var unslashed = withoutSlashes.AsSpan(0, RemoveSlashes(body, withoutSlashes));
            return Base64HasReadableWindow(body, decoded)
                || Base64HasReadableWindow(unslashed, decoded)
                || (body.Contains('/') && HasReadableWindow(decoded, SlashChoiceDecoder.Decode(body, decoded)))
                || StretchesHaveReadableWindow(unslashed, decoded, IsBase32Char, 8, DecodeBase32)
                || StretchesHaveReadableWindow(unslashed, decoded, char.IsAsciiHexDigit, 2, DecodeHex);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(withoutSlashes);
            ArrayPool<byte>.Shared.Return(decoded);
        }
    }

    private delegate int Decoder(ReadOnlySpan<char> chars, byte[] output);

    private static int RemoveSlashes(ReadOnlySpan<char> body, char[] output)
    {
        var count = 0;
        foreach (var c in body)
        {
            if (c != '/')
                output[count++] = c;
        }
        return count;
    }

    private static bool Base64HasReadableWindow(ReadOnlySpan<char> chars, byte[] decoded)
    {
        for (var offset = 0; offset < 4 && offset < chars.Length; offset++)
        {
            if (HasReadableWindow(decoded, DecodeBase64(chars[offset..], decoded)))
                return true;
        }
        return false;
    }

    private static bool StretchesHaveReadableWindow(
        ReadOnlySpan<char> chars, byte[] decoded, Func<char, bool> inAlphabet, int alignments, Decoder decode)
    {
        var start = 0;
        while (start < chars.Length)
        {
            while (start < chars.Length && !inAlphabet(chars[start])) start++;
            var end = start;
            while (end < chars.Length && inAlphabet(chars[end])) end++;

            var stretch = chars[start..end];
            for (var offset = 0; offset < alignments && offset < stretch.Length; offset++)
            {
                if (HasReadableWindow(decoded, decode(stretch[offset..], decoded)))
                    return true;
            }
            start = end;
        }
        return false;
    }

    private static int DecodeBase64(ReadOnlySpan<char> chars, byte[] output)
    {
        var count = 0;
        for (var i = 0; i + 4 <= chars.Length; i += 4)
        {
            var value = (Base64Value(chars[i]) << 18) | (Base64Value(chars[i + 1]) << 12)
                | (Base64Value(chars[i + 2]) << 6) | Base64Value(chars[i + 3]);
            output[count++] = (byte)(value >> 16);
            output[count++] = (byte)(value >> 8);
            output[count++] = (byte)value;
        }
        return count;
    }

    private static int DecodeBase32(ReadOnlySpan<char> chars, byte[] output)
    {
        var count = 0;
        for (var i = 0; i + 8 <= chars.Length; i += 8)
        {
            long value = 0;
            for (var k = 0; k < 8; k++)
                value = (value << 5) | Base32Value(chars[i + k]);
            for (var shift = 32; shift >= 0; shift -= 8)
                output[count++] = (byte)(value >> shift);
        }
        return count;
    }

    private static int DecodeHex(ReadOnlySpan<char> chars, byte[] output)
    {
        var count = 0;
        for (var i = 0; i + 2 <= chars.Length; i += 2)
            output[count++] = (byte)((HexValue(chars[i]) << 4) | HexValue(chars[i + 1]));
        return count;
    }

    /// <summary>The 6-bit value of a base64-alphabet character.</summary>
    internal static int Base64Value(char c) => c switch
    {
        >= 'A' and <= 'Z' => c - 'A',
        >= 'a' and <= 'z' => c - 'a' + 26,
        >= '0' and <= '9' => c - '0' + 52,
        '+' => 62,
        _ => 63,
    };

    private static bool IsBase32Char(char c) => char.IsAsciiLetter(c) || c is >= '2' and <= '7';

    private static int Base32Value(char c) => char.IsAsciiLetter(c) ? char.ToUpperInvariant(c) - 'A' : c - '2' + 26;

    private static int HexValue(char c) => c <= '9' ? c - '0' : char.ToLowerInvariant(c) - 'a' + 10;

    /// <summary>
    /// Skips ASCII punctuation, then slides a window over the rest and reports whether any window is
    /// at least 80% readable. In a window where at least a quarter of the bytes are zero, as in UTF-16
    /// text, which pairs each English letter with a zero byte, the zero bytes count neither for nor
    /// against the text. Rewrites <paramref name="decoded"/> in place.
    /// </summary>
    private static bool HasReadableWindow(byte[] decoded, int length)
    {
        var kept = 0;
        for (var i = 0; i < length; i++)
        {
            if (!IsAsciiPunctuation(decoded[i]))
                decoded[kept++] = decoded[i];
        }
        if (kept < MinimumDecodedBytes)
            return false;

        MarkReadable(decoded, kept);
        var window = Math.Min(WindowBytes, kept);
        var readable = 0;
        var zeros = 0;
        for (var i = 0; i < window; i++)
            Count(decoded[i], 1, ref readable, ref zeros);
        for (var i = window; !IsReadableWindow(readable, zeros, window); i++)
        {
            if (i == kept)
                return false;
            Count(decoded[i], 1, ref readable, ref zeros);
            Count(decoded[i - window], -1, ref readable, ref zeros);
        }
        return true;
    }

    private static void Count(byte mark, int step, ref int readable, ref int zeros)
    {
        if (mark == ReadableMark)
            readable += step;
        else if (mark == ZeroMark)
            zeros += step;
    }

    private static bool IsReadableWindow(int readable, int zeros, int window)
    {
        if (zeros * 4 < window)
            return readable * ReadableDenominator >= window * ReadableNumerator;
        return readable * ReadableDenominator >= (window - zeros) * ReadableNumerator;
    }

    /// <summary>
    /// Replaces each byte with <see cref="ReadableMark"/> when readable, <see cref="ZeroMark"/> when
    /// zero, and 0 otherwise. Readable is an ASCII letter, digit, space, newline or one of
    /// <c>.,;:!?()-</c>, or a byte of a well-formed multi-byte UTF-8 character.
    /// </summary>
    private static void MarkReadable(byte[] bytes, int length)
    {
        var i = 0;
        while (i < length)
        {
            var sequence = Utf8SequenceLength(bytes, i, length);
            if (sequence > 1)
            {
                bytes.AsSpan(i, sequence).Fill(ReadableMark);
                i += sequence;
                continue;
            }
            bytes[i] = IsReadableAscii(bytes[i]) ? ReadableMark : bytes[i] == 0 ? ZeroMark : (byte)0;
            i++;
        }
    }

    private static int Utf8SequenceLength(byte[] bytes, int start, int length)
    {
        var lead = bytes[start];
        var sequence = lead switch
        {
            >= 0xC2 and <= 0xDF => 2,
            >= 0xE0 and <= 0xEF => 3,
            >= 0xF0 and <= 0xF4 => 4,
            _ => 1,
        };
        if (sequence == 1 || start + sequence > length)
            return 1;
        for (var k = 1; k < sequence; k++)
        {
            if (bytes[start + k] is < 0x80 or > 0xBF)
                return 1;
        }
        return sequence;
    }

    /// <summary>
    /// <see langword="true"/> for an ASCII letter, digit, space, newline or one of <c>.,;:!?()-</c>.
    /// </summary>
    internal static bool IsReadableAscii(byte b) =>
        char.IsAsciiLetterOrDigit((char)b) || b is (byte)' ' or (byte)'\n' or (byte)'.' or (byte)','
            or (byte)';' or (byte)':' or (byte)'!' or (byte)'?' or (byte)'(' or (byte)')' or (byte)'-';

    private static bool IsAsciiPunctuation(byte b) => b is > 0x20 and < 0x7F && !IsReadableAscii(b);
}
