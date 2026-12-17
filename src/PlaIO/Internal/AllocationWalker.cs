using System.Buffers.Binary;
using PlaIO.Model;

namespace PlaIO.Internal;

/// <summary>The outcome of <see cref="AllocationWalker.Walk"/>: the blocks the walk indexed and, when it stopped early, where
/// and why.</summary>
internal sealed record AllocationWalk(List<PlaBlock> Blocks, List<PoolRange> Sections, int GapUnits, int UnparsedAllocations,
    long? StopOffset, string? StopReason)
{
    /// <summary>Where the last accepted allocation or section ends: the first offset the walk does not vouch for when it
    /// stopped early.</summary>
    public long ResumeOffset { get; init; }
}

/// <summary>Builds the block index by walking the container in 16-byte allocation units from offset 32. A unit that starts
/// with a <c>BL</c> or <c>DY</c> tag, has 1 at byte 8 and a non-zero u32 at +2 starts an allocation of that many units, so
/// the walk continues at its end whether or not this reader parses the header. A unit equal to the compressed-section
/// marker starts a section, which is skipped up to the next unit boundary after its last frame. Every other unit is a gap
/// unit and is skipped. The walk reads only the units it lands on, never the bytes inside an allocation.</summary>
/// <remarks>
/// <para>The walk stops early, and reports where and why, when the units do not fit this layout: an allocation or section
/// runs past the end of the file, a section header does not parse, the file does not end on a unit boundary, a gap unit
/// contains a block header or compressed section the walk would otherwise skip, or a block header declares a payload
/// past its allocation. A free allocation (kind 0xFFDC) is exempt from the last rule: it keeps the header of the block it replaced, size
/// included, and is stepped over like any allocation whose header does not parse. The caller then builds the rest of the index with the
/// byte scan from <see cref="AllocationWalk.ResumeOffset"/>.</para>
/// <para>Blocks inside compressed sections are not indexed here; the pool readers decode them.</para>
/// </remarks>
internal sealed class AllocationWalker
{
    private readonly Stream _stream;
    private readonly long _length;
    private readonly int _maxBlocks;
    private readonly byte[] _buffer;
    private long _bufferStart;
    private int _bufferCount;

    public AllocationWalker(Stream stream, long length, int windowSize = 4096, int maxBlocks = FdbFormat.MaxBlocks)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfLessThan(windowSize, FdbFormat.MaxBlockHeaderLength);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBlocks);
        _stream = stream;
        _length = length;
        _maxBlocks = maxBlocks;
        _buffer = new byte[windowSize];
    }

    public AllocationWalk Walk()
    {
        var blocks = new List<PlaBlock>();
        var sections = new List<PoolRange>();
        int gapUnits = 0, unparsed = 0;
        long offset = FdbFormat.FirstBlockOffset;
        long resume = offset;

        AllocationWalk Stop(long at, string reason) =>
            new(blocks, sections, gapUnits, unparsed, at, reason) { ResumeOffset = resume };

        while (offset < _length)
        {
            if (_length - offset < FdbFormat.UnitSize)
                return Stop(offset, $"the file does not end on a {FdbFormat.UnitSize}-byte unit");

            var unit = Peek(offset, FdbFormat.UnitSize);
            uint units = BinaryPrimitives.ReadUInt32LittleEndian(unit[2..]);
            ushort kind = BinaryPrimitives.ReadUInt16LittleEndian(unit[6..]);
            if (StartsAllocation(unit))
            {
                if (units > (ulong)(_length - offset) / FdbFormat.UnitSize)
                    return Stop(offset, $"the block at 0x{offset:x} declares {units} units, past the end of the file");
                long allocation = (long)units * FdbFormat.UnitSize;
                var header = Peek(offset, (int)Math.Min(allocation, FdbFormat.MaxBlockHeaderLength));
                // The allocation bounds the payload: a header whose payload would run past it is not this reader's block.
                if (BlockHeaderParser.TryParse(header, offset, offset + allocation, out var block))
                {
                    if (blocks.Count == _maxBlocks)
                        throw new InvalidDataException($"More than {_maxBlocks} blocks; reader limit reached.");
                    block.AllocationLength = allocation;
                    blocks.Add(block);
                }
                else if (kind != FdbFormat.FreeKind &&
                    BlockHeaderParser.TryParse(Peek(offset, (int)Math.Min(FdbFormat.MaxBlockHeaderLength, _length - offset)), offset, _length, out _))
                {
                    // A live header whose payload runs past its allocation: the u32 at +2 is not a unit count here.
                    // Free allocations keep the header of the block they replaced, with its old size, so they are exempt.
                    return Stop(offset, $"the block at 0x{offset:x} declares a payload past its {allocation}-byte allocation");
                }
                else
                {
                    unparsed++;
                }
                offset += allocation;
                resume = offset;
                continue;
            }

            if (unit.SequenceEqual(PoolReader.Signature))
            {
                if (PoolReader.TryReadRange(_stream, _length, offset) is not { } section)
                    return Stop(offset, $"the compressed section at 0x{offset:x} does not parse");
                long next = (section.End + FdbFormat.UnitSize - 1) / FdbFormat.UnitSize * FdbFormat.UnitSize;
                if (next > _length)
                    return Stop(section.End, $"the file does not end on a {FdbFormat.UnitSize}-byte unit");
                sections.Add(section);
                offset = next;
                resume = offset;
                continue;
            }

            if (FindRecordInGap(offset) is { } hidden)
                return Stop(hidden.Offset, $"a {hidden.Kind} at 0x{hidden.Offset:x} lies in a unit the walk would skip");
            gapUnits++;
            offset += FdbFormat.UnitSize;
        }

        return new AllocationWalk(blocks, sections, gapUnits, unparsed, null, null) { ResumeOffset = offset };
    }

    /// <summary>Whether <paramref name="unit"/> (at least one 16-byte unit) starts an allocation: a <c>BL</c> or <c>DY</c> tag,
    /// 1 at byte 8 and a non-zero u32 at +2. Whether the header parses is a separate question.</summary>
    internal static bool StartsAllocation(ReadOnlySpan<byte> unit)
    {
        if (unit.Length < FdbFormat.UnitSize) return false;
        ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(unit);
        return (tag == FdbFormat.TagBL || tag == FdbFormat.TagDY) && unit[8] == 1 && BinaryPrimitives.ReadUInt32LittleEndian(unit[2..]) != 0;
    }

    /// <summary>Checks whether the older scans would find a block or pool starting in this gap unit.</summary>
    private (long Offset, string Kind)? FindRecordInGap(long unit)
    {
        for (long pos = unit; pos < unit + FdbFormat.UnitSize; pos++)
        {
            var at = Peek(pos, (int)Math.Min(FdbFormat.MaxBlockHeaderLength, _length - pos));
            if (at.Length >= 2 && (at[0] == 'B' && at[1] == 'L' || at[0] == 'D' && at[1] == 'Y') &&
                BlockHeaderParser.TryParse(at, pos, _length, out _))
                return (pos, "block header");
            if (at.StartsWith(PoolReader.Signature) && PoolReader.TryReadRange(_stream, _length, pos) is not null)
                return (pos, "compressed section");
        }
        return null;
    }

    /// <summary>The <paramref name="count"/> bytes at <paramref name="offset"/>, through a small read window: the walk jumps
    /// over allocations, so a large window would read bytes it never looks at. The caller keeps <paramref name="count"/>
    /// within the file.</summary>
    private ReadOnlySpan<byte> Peek(long offset, int count)
    {
        if (offset < _bufferStart || offset + count > _bufferStart + _bufferCount)
        {
            _bufferCount = (int)Math.Min(_buffer.Length, _length - offset);
            _bufferStart = offset;
            StreamReads.ReadExactlyAt(_stream, offset, _buffer.AsSpan(0, _bufferCount), "the allocation units");
        }
        return _buffer.AsSpan((int)(offset - _bufferStart), count);
    }
}
