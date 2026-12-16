using PlaIO.Model;

namespace PlaIO.Internal;

/// <summary>Builds the block index in one forward pass: from the starting offset, look for a "BL" or "DY" tag, accept a block whose
/// header passes <see cref="BlockHeaderParser.TryParse"/>, continue at the end of its payload (the payload is skipped, not
/// read), otherwise move one byte on. A compressed section whose marker and frame headers parse is skipped whole, like a
/// payload. Memory is one window buffer plus the list.</summary>
/// <remarks>
/// <para>The step is one byte: blocks are not aligned and may start at any offset, so a two-byte step would miss blocks
/// that follow an odd-length payload.</para>
/// <para>A section is skipped because its bytes are not block bytes. Real sections hold blocks, and the literals at the
/// start of a QuickLZ frame are stored as they are, so the header of the first block can be read from the file; the rest
/// of it is interleaved with control words and match tokens. An entry taken from there carries a wrong size and a payload
/// that does not decode (mode 1 entries failed to unpack to their declared size this way). The blocks of a section are
/// read from the decoded section by the pool readers.</para>
/// </remarks>
internal sealed class BlockScanner
{
    private readonly Stream _stream;
    private readonly long _length;
    private readonly int _windowSize;
    private readonly int _maxBlocks;

    public BlockScanner(Stream stream, long length, int windowSize = 1 << 20, int maxBlocks = FdbFormat.MaxBlocks)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfLessThan(windowSize, 64);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBlocks);
        _stream = stream;
        _length = length;
        _windowSize = windowSize;
        _maxBlocks = maxBlocks;
    }

    public List<PlaBlock> Scan(long startOffset = FdbFormat.FirstBlockOffset)
    {
        var blocks = new List<PlaBlock>();
        ScanInto(startOffset, blocks, new byte[_windowSize + FdbFormat.MaxBlockHeaderLength]);
        return blocks;
    }

    internal void ScanInto(long startOffset, List<PlaBlock> blocks, byte[] buffer, long? payloadLimit = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(buffer.Length, FdbFormat.MaxBlockHeaderLength + 1);
        long winStart = 0, winEnd = 0;
        long pos = startOffset;
        // The next "BL", "DY" and compressed-section marker at or after pos in the current window (searchEnd when there is none);
        // -1 means search again.
        long nextBl = -1, nextDy = -1, nextPool = -1;
        while (pos + FdbFormat.MinBlockHeaderLength <= _length)
        {
            // Keep a full header after every candidate unless the window already reaches the end of the file.
            if (pos < winStart || pos >= winEnd || (pos + FdbFormat.MaxBlockHeaderLength >= winEnd && winEnd < _length))
            {
                int count = (int)Math.Min(buffer.Length, _length - pos);
                StreamReads.ReadExactlyAt(_stream, pos, buffer.AsSpan(0, count), "the block index");
                winStart = pos;
                winEnd = pos + count;
                nextBl = nextDy = nextPool = -1;
            }

            // Candidates start before searchEnd; the second tag byte may lie at searchEnd.
            long searchEnd = winEnd == _length ? winEnd - 1 : winEnd - FdbFormat.MaxBlockHeaderLength;
            var window = buffer.AsSpan((int)(pos - winStart), (int)(searchEnd + 1 - pos));
            if (nextBl < pos) nextBl = window.IndexOf("BL"u8) is var bl and >= 0 ? pos + bl : searchEnd;
            if (nextDy < pos) nextDy = window.IndexOf("DY"u8) is var dy and >= 0 ? pos + dy : searchEnd;
            // The marker is longer than a tag and may straddle searchEnd; searching up to winEnd keeps every start before
            // searchEnd (a marker at or after it is found again from the next window).
            if (nextPool < pos)
            {
                int pool = buffer.AsSpan((int)(pos - winStart), (int)(winEnd - pos)).IndexOf(PoolReader.Signature);
                nextPool = pool >= 0 && pos + pool < searchEnd ? pos + pool : searchEnd;
            }
            long candidate = Math.Min(Math.Min(nextBl, nextDy), nextPool);
            if (candidate >= searchEnd)
            {
                pos = searchEnd;
                continue;
            }

            if (candidate == nextPool)
            {
                pos = PoolReader.TryReadRange(_stream, _length, candidate) is { } section ? section.End : candidate + 1;
                continue;
            }

            int at = (int)(candidate - winStart);
            if (BlockHeaderParser.TryParse(buffer.AsSpan(at, (int)(winEnd - candidate)), candidate, payloadLimit ?? _length, out var block))
            {
                if (blocks.Count == _maxBlocks)
                    throw new InvalidDataException($"More than {_maxBlocks} blocks; reader limit reached.");
                blocks.Add(block);
                pos = block.End;
            }
            else
            {
                pos = candidate + 1;
            }
        }
    }
}
