using System.Buffers;

namespace Infrastructure.AI.Governance.Adapters;

/// <summary>
/// Decodes a run as base64 after deciding, for each stretch of slashes in it, whether one slash is
/// part of the encoding or all of them were added. Used by <see cref="ReadableDecodeCheck"/>.
/// </summary>
/// <remarks>
/// <para>
/// <c>/</c> is itself a base64 character, so one run can hold both the encoding's own slashes and
/// slashes added between its characters. Keeping an added slash, or dropping one of the encoding's
/// own, shifts the alignment of everything after it, so neither keeping every slash nor dropping
/// every slash recovers the encoded text. This type makes all the choices together.
/// </para>
/// <para>
/// It walks the run in groups of four base64 characters. From each position it tries every way to
/// take the next four, where each stretch of slashes met on the way contributes either nothing or
/// one <c>/</c>, and scores the three bytes each group decodes to: 2 for each readable ASCII byte,
/// 1 for each byte from 0x80 to 0xF4 (the range multi-byte UTF-8 characters are written in), 0
/// otherwise. It keeps the
/// highest-scoring chain of groups, the same way a route planner keeps the best way to each stop,
/// and returns that chain's bytes.
/// </para>
/// <para>
/// Each position tries a small fixed number of ways, so the work is linear in the run's length and
/// uses no regular expression.
/// </para>
/// </remarks>
internal static class SlashChoiceDecoder
{
    private const int CharactersPerGroup = 4;
    /// <summary>The six bits a <c>/</c> stands for: the last base64 digit, value 63.</summary>
    private const int SlashDigitValue = 63;

    /// <summary>
    /// Decodes <paramref name="run"/> along its most readable choice of slashes into
    /// <paramref name="output"/> and returns the number of bytes written.
    /// </summary>
    /// <param name="run">Base64-alphabet characters without <c>=</c> padding.</param>
    /// <param name="output">Receives the decoded bytes; must hold at least <c>run.Length</c> bytes.</param>
    internal static int Decode(ReadOnlySpan<char> run, byte[] output)
    {
        var size = run.Length + 1;
        var slashesEnd = ArrayPool<int>.Shared.Rent(size);
        var score = ArrayPool<int>.Shared.Rent(size);
        var from = ArrayPool<int>.Shared.Rent(size);
        var group = ArrayPool<int>.Shared.Rent(size);
        try
        {
            var search = new Search(run, slashesEnd.AsSpan(0, size), score.AsSpan(0, size),
                from.AsSpan(0, size), group.AsSpan(0, size));
            for (var start = 0; start < run.Length; start++)
                search.Extend(start, start, 0, 0);
            return search.WriteBest(output);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(slashesEnd);
            ArrayPool<int>.Shared.Return(score);
            ArrayPool<int>.Shared.Return(from);
            ArrayPool<int>.Shared.Return(group);
        }
    }

    /// <summary>
    /// The search state. For each position <c>p</c>: the best score of a chain of groups ending at
    /// <c>p</c>, the position that chain's last group started at, and that group's 24 decoded bits.
    /// </summary>
    private readonly ref struct Search
    {
        private readonly ReadOnlySpan<char> _run;
        private readonly Span<int> _slashesEnd;
        private readonly Span<int> _score;
        private readonly Span<int> _from;
        private readonly Span<int> _group;

        public Search(ReadOnlySpan<char> run, Span<int> slashesEnd, Span<int> score, Span<int> from, Span<int> group)
        {
            _run = run;
            _slashesEnd = slashesEnd;
            _score = score;
            _from = from;
            _group = group;

            score.Clear();
            from.Fill(-1);
            for (var i = run.Length - 1; i >= 0; i--)
            {
                if (run[i] == '/')
                    slashesEnd[i] = i + 1 < run.Length && run[i + 1] == '/' ? slashesEnd[i + 1] : i + 1;
            }
        }

        /// <summary>
        /// Tries every way to finish the group that started at <paramref name="start"/>, which has
        /// taken <paramref name="taken"/> characters so far and stands at <paramref name="position"/>.
        /// </summary>
        public void Extend(int start, int position, int taken, int bits)
        {
            if (taken == CharactersPerGroup)
            {
                Offer(start, position, bits);
                return;
            }
            if (position >= _run.Length)
                return;

            var c = _run[position];
            if (c != '/')
            {
                Extend(start, position + 1, taken + 1, (bits << 6) | ReadableDecodeCheck.Base64Value(c));
                return;
            }

            var afterSlashes = _slashesEnd[position];
            Extend(start, afterSlashes, taken, bits);
            Extend(start, afterSlashes, taken + 1, (bits << 6) | SlashDigitValue);
        }

        /// <summary>Writes the best chain's bytes, in order, and returns how many there are.</summary>
        public int WriteBest(byte[] output)
        {
            var end = 0;
            for (var i = 1; i < _score.Length; i++)
            {
                if (_score[i] > _score[end])
                    end = i;
            }

            var count = 0;
            for (var i = end; _from[i] >= 0; i = _from[i])
                count += 3;

            var write = count;
            for (var i = end; _from[i] >= 0; i = _from[i])
            {
                output[--write] = (byte)_group[i];
                output[--write] = (byte)(_group[i] >> 8);
                output[--write] = (byte)(_group[i] >> 16);
            }
            return count;
        }

        private void Offer(int start, int end, int bits)
        {
            var total = _score[start] + ByteScore(bits >> 16) + ByteScore(bits >> 8) + ByteScore(bits);
            if (total <= _score[end])
                return;
            _score[end] = total;
            _from[end] = start;
            _group[end] = bits;
        }

        private static int ByteScore(int bits)
        {
            var b = (byte)bits;
            if (b < 0x80)
                return ReadableDecodeCheck.IsReadableAscii(b) ? 2 : 0;
            return b <= 0xF4 ? 1 : 0;
        }
    }
}
