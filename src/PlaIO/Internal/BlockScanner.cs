using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using PlaIO.Model;

namespace PlaIO.Internal;

/// <summary>A candidate header that parsed but was not taken as a block, and why. For diagnostics only; the scan never
/// reports it as a block.</summary>
internal readonly record struct RejectedBlock(PlaBlock Candidate, string Reason);

/// <summary>Builds the block index in one forward pass: from the starting offset, look for a "BL" or "DY" tag, accept a block whose
/// header passes <see cref="BlockHeaderParser.TryParse"/> and the extent rule below, continue at the end of its payload (the
/// payload is skipped, not read), otherwise move one byte on. A compressed section whose marker and frame headers parse is
/// skipped whole, like a payload. Memory is one window buffer plus the list.</summary>
/// <remarks>
/// <para>The step is one byte: blocks are not aligned and may start at any offset, so a two-byte step would miss blocks
/// that follow an odd-length payload.</para>
/// <para>A section is skipped because its bytes are not block bytes. Real sections hold blocks, and the literals at the
/// start of a QuickLZ frame are stored as they are, so the header of the first block can be read from the file; the rest
/// of it is interleaved with control words and match tokens. An entry taken from there carries a wrong size and a payload
/// that does not decode (mode 1 entries failed to unpack to their declared size this way). The blocks of a section are
/// read from the decoded section by the pool readers.</para>
/// <para><b>Validation.</b> Header-like bytes occur inside payloads and in junk, so a header that parses is only a candidate.
/// The rules, and why each one is safe for real files:</para>
/// <list type="number">
/// <item><description><b>Field rules</b> (<see cref="BlockHeaderParser.TryParse"/>): known tag, version 0 or 1, the flags
/// marker, a size class that matches the packed size, a payload that lies inside the data, and an unpacked size within
/// the reader's plausibility limits. They cost nothing to check and reject most random byte runs.</description></item>
/// <item><description><b>Payload skipping</b>: once a block is accepted the scan continues at the end of its payload, so a
/// header inside the payload of an accepted block is never looked at.</description></item>
/// <item><description><b>Free allocations</b>: a free allocation (kind <see cref="FdbFormat.FreeKind"/>) is released space
/// that keeps stale bytes of the block it replaced, so header-like bytes inside it are not blocks. The walk steps over such
/// an allocation by its unit count; so does the scan, for one that <see cref="AllocationWalker.StartsAllocation"/> accepts
/// and whose header does not fit the allocation (the walk does not index it either). This is the one place where the scan
/// trusts the u32 at +2, so it does so only when the allocation lies inside the data and its end is confirmed (as below):
/// where the layout does not hold, the unit count of a free header is then not followed over real blocks. A free header
/// that does fit its allocation is taken like any block, as the walk does.</description></item>
/// <item><description><b>Extent rule</b> (continuity): two blocks never overlap, and a block never ends beyond the block
/// that holds it. When a candidate's extent (header and payload) is <i>crossed</i> by another block, that starts inside
/// it and ends after it, at least one of the two is false. Of the two, the candidate that is <i>confirmed</i> by
/// what follows it is kept. A block is confirmed when its end is where the next structure starts: a block header, an
/// allocation header or a compressed-section marker, at the end itself or at the next 16-byte unit boundary (the padding of
/// an allocation), or when no further header fits in the data. A real block followed by junk is not confirmed, so a
/// candidate is rejected only when it is not confirmed and a confirmed block crosses it. A false header whose payload
/// swallows the start of a real chain is dropped, and the chain is found again from the byte after the false header. The
/// check reads the candidate's payload, and only for candidates that are not confirmed; the bytes read are capped by
/// <see cref="FdbFormat.MaxScanLookaheadBytes"/>.</description></item>
/// </list>
/// <para><b>Not used.</b> The u32 at +2 (the allocation length in units) and the 16-byte alignment of a candidate block are
/// not checked: they are what <see cref="AllocationWalker"/> uses, and this scan runs exactly where those bytes do not
/// follow that layout (and on decoded pools whose layout is not known), so real blocks there can break them. A walk that
/// stopped at a block whose payload outruns its allocation is such a case. No block map stored in the file is known, so
/// there is no stored index to compare with.</para>
/// <para><b>Remaining ambiguity.</b> A header-like run that crosses no confirmed block, and lies in no free allocation the
/// scan can step over, cannot be told from a real block by its bytes: for example inside the payload of a real block whose
/// own header this reader does not parse, in junk or in the padding after a payload, inside an allocation whose header is
/// not a free one, in a free allocation whose end no structure confirms, or whose extent ends exactly where the next
/// structure starts. Such an entry stays in the index (see the README limitations). Rejected candidates are listed in
/// <see cref="Rejected"/>.</para>
/// </remarks>
internal sealed class BlockScanner
{
    /// <summary>The most rejected candidates <see cref="Rejected"/> keeps; <see cref="RejectedCount"/> counts all of them.</summary>
    private const int MaxRecordedRejections = 1024;

    private readonly Stream _stream;
    private readonly long _length;
    private readonly int _windowSize;
    private readonly int _maxBlocks;
    private readonly long _maxLookaheadBytes;
    private readonly List<RejectedBlock> _rejected = [];
    private readonly byte[] _probe = new byte[FdbFormat.MaxBlockHeaderLength];
    private byte[] _window = [];
    private long _windowStart, _windowEnd;
    private byte[]? _lookaheadBuffer;
    private long _lookaheadBytes;

    public BlockScanner(Stream stream, long length, int windowSize = 1 << 20, int maxBlocks = FdbFormat.MaxBlocks,
        long maxLookaheadBytes = FdbFormat.MaxScanLookaheadBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfLessThan(windowSize, 64);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBlocks);
        ArgumentOutOfRangeException.ThrowIfNegative(maxLookaheadBytes);
        _stream = stream;
        _length = length;
        _windowSize = windowSize;
        _maxBlocks = maxBlocks;
        _maxLookaheadBytes = maxLookaheadBytes;
    }

    /// <summary>The candidates the last <see cref="Scan"/> parsed but rejected, in file order (at most 1024 of them).</summary>
    public IReadOnlyList<RejectedBlock> Rejected => _rejected;

    /// <summary>How many candidates the last <see cref="Scan"/> rejected.</summary>
    public int RejectedCount { get; private set; }

    /// <summary>Whether the last <see cref="Scan"/> used up its lookahead budget (<see cref="FdbFormat.MaxScanLookaheadBytes"/>).
    /// Candidates checked after that were accepted on their header alone.</summary>
    public bool LookaheadLimitReached { get; private set; }

    public List<PlaBlock> Scan(long startOffset = FdbFormat.FirstBlockOffset)
    {
        var blocks = new List<PlaBlock>();
        ScanInto(startOffset, blocks, new byte[_windowSize + FdbFormat.MaxBlockHeaderLength]);
        return blocks;
    }

    internal void ScanInto(long startOffset, List<PlaBlock> blocks, byte[] buffer, long? payloadLimit = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(buffer.Length, FdbFormat.MaxBlockHeaderLength + 1);
        _rejected.Clear();
        RejectedCount = 0;
        LookaheadLimitReached = false;
        _lookaheadBytes = 0;
        _window = buffer;
        _windowStart = _windowEnd = 0;
        long pos = startOffset;
        // The next "BL", "DY" and compressed-section marker at or after pos in the current window (searchEnd when there is none);
        // -1 means search again.
        long nextBl = -1, nextDy = -1, nextPool = -1;
        while (pos + FdbFormat.MinBlockHeaderLength <= _length)
        {
            // Keep a full header after every candidate unless the window already reaches the end of the file.
            if (pos < _windowStart || pos >= _windowEnd || (pos + FdbFormat.MaxBlockHeaderLength >= _windowEnd && _windowEnd < _length))
            {
                int count = (int)Math.Min(buffer.Length, _length - pos);
                StreamReads.ReadExactlyAt(_stream, pos, buffer.AsSpan(0, count), "the block index");
                _windowStart = pos;
                _windowEnd = pos + count;
                nextBl = nextDy = nextPool = -1;
            }

            // Candidates start before searchEnd; the second tag byte may lie at searchEnd.
            long searchEnd = _windowEnd == _length ? _windowEnd - 1 : _windowEnd - FdbFormat.MaxBlockHeaderLength;
            var window = buffer.AsSpan((int)(pos - _windowStart), (int)(searchEnd + 1 - pos));
            if (nextBl < pos) nextBl = window.IndexOf("BL"u8) is var bl and >= 0 ? pos + bl : searchEnd;
            if (nextDy < pos) nextDy = window.IndexOf("DY"u8) is var dy and >= 0 ? pos + dy : searchEnd;
            // The marker is longer than a tag and may straddle searchEnd; searching up to the window end keeps every start before
            // searchEnd (a marker at or after it is found again from the next window).
            if (nextPool < pos)
            {
                int pool = buffer.AsSpan((int)(pos - _windowStart), (int)(_windowEnd - pos)).IndexOf(PoolReader.Signature);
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

            int at = (int)(candidate - _windowStart);
            var head = buffer.AsSpan(at, (int)(_windowEnd - candidate));
            if (TryGetFreeAllocationEnd(head, candidate, out long freeEnd))
            {
                pos = freeEnd;
                continue;
            }

            if (BlockHeaderParser.TryParse(head, candidate, payloadLimit ?? _length, out var block))
            {
                if (IsContradicted(block, out var crossing))
                {
                    Reject(block, $"its extent ends inside the confirmed block at 0x{crossing.Offset:x}");
                    pos = candidate + 1;
                    continue;
                }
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

    private void Reject(PlaBlock candidate, string reason)
    {
        RejectedCount++;
        if (_rejected.Count < MaxRecordedRejections) _rejected.Add(new RejectedBlock(candidate, reason));
    }

    /// <summary>Whether the bytes at <paramref name="offset"/> start a free allocation the scan steps over, and where it
    /// ends. Free allocations keep stale bytes of the block they replaced, and the walk never reads inside one. The
    /// conditions are the walk's (an allocation header, kind <see cref="FdbFormat.FreeKind"/>, a header that does not fit
    /// the allocation) plus two that the walk gets from the unit grid: the allocation lies inside the data, and its end is
    /// confirmed, so a unit count that does not hold here is not followed over real blocks.</summary>
    private bool TryGetFreeAllocationEnd(ReadOnlySpan<byte> head, long offset, out long end)
    {
        end = 0;
        if (!AllocationWalker.StartsAllocation(head) || BinaryPrimitives.ReadUInt16LittleEndian(head[6..]) != FdbFormat.FreeKind)
            return false;
        long allocation = (long)BinaryPrimitives.ReadUInt32LittleEndian(head[2..]) * FdbFormat.UnitSize;
        if (allocation > _length - offset) return false;
        end = offset + allocation;
        // As in the walk, the header is read from the allocation only.
        return !BlockHeaderParser.TryParse(head[..(int)Math.Min(head.Length, allocation)], offset, end, out _) && IsConfirmed(end);
    }

    /// <summary>The extent rule: the candidate is rejected when nothing confirms its end and a confirmed block crosses it.</summary>
    private bool IsContradicted(PlaBlock candidate, [NotNullWhen(true)] out PlaBlock? crossing)
    {
        crossing = null;
        return !IsConfirmed(candidate.End) && TryFindConfirmedCrossing(candidate, out crossing);
    }

    /// <summary>Whether the bytes at <paramref name="end"/>, the end of a block, continue the container: no further header
    /// fits, or a structure starts at <paramref name="end"/> or at the next unit boundary (an allocation pads its payload up
    /// to a whole unit).</summary>
    private bool IsConfirmed(long end)
    {
        if (_length - end < FdbFormat.MinBlockHeaderLength) return true;
        if (StructureStartsAt(end)) return true;
        long misaligned = ((end - FdbFormat.FirstBlockOffset) % FdbFormat.UnitSize + FdbFormat.UnitSize) % FdbFormat.UnitSize;
        return misaligned != 0 && StructureStartsAt(end + FdbFormat.UnitSize - misaligned);
    }

    /// <summary>Whether a block header, an allocation header (even one this reader does not parse) or a compressed-section
    /// marker starts at <paramref name="at"/>.</summary>
    private bool StructureStartsAt(long at)
    {
        var head = Peek(at, FdbFormat.MaxBlockHeaderLength);
        return BlockHeaderParser.TryParse(head, at, _length, out _) || AllocationWalker.StartsAllocation(head) ||
            head.StartsWith(PoolReader.Signature);
    }

    /// <summary>Looks for a block that starts inside the extent of <paramref name="candidate"/> (after its first byte), ends
    /// after it and is confirmed. Blocks that lie wholly inside the extent are ignored: they look like the payload of the
    /// candidate, which the scan has always allowed. Reads the extent in chunks, within the lookahead budget.</summary>
    private bool TryFindConfirmedCrossing(PlaBlock candidate, [NotNullWhen(true)] out PlaBlock? crossing)
    {
        crossing = null;
        long extent = candidate.End - candidate.Offset;
        if (extent > _maxLookaheadBytes - _lookaheadBytes)
        {
            LookaheadLimitReached = true;
            return false;
        }
        _lookaheadBytes += extent;

        var chunk = _lookaheadBuffer ??= new byte[_windowSize + FdbFormat.MaxBlockHeaderLength];
        long pos = candidate.Offset + 1;
        while (pos < candidate.End)
        {
            int count = (int)Math.Min(Math.Min(chunk.Length, _length - pos), candidate.End - pos + FdbFormat.MaxBlockHeaderLength);
            StreamReads.ReadExactlyAt(_stream, pos, chunk.AsSpan(0, count), "the block index");
            // Every start in this chunk has a full header after it, or the data ends there.
            int starts = (int)Math.Min(Math.Min(_windowSize, count), candidate.End - pos);
            var bytes = chunk.AsSpan(0, count);
            int from = 0;
            while (from < starts)
            {
                int found = bytes[from..starts].IndexOfAny((byte)'B', (byte)'D');
                if (found < 0) break;
                int at = from + found;
                if (BlockHeaderParser.TryParse(bytes[at..], pos + at, _length, out var other) && other.End > candidate.End &&
                    IsConfirmed(other.End))
                {
                    crossing = other;
                    return true;
                }
                from = at + 1;
            }
            pos += starts;
        }
        return false;
    }

    /// <summary>The bytes at <paramref name="offset"/>, at most <paramref name="count"/> (fewer near the end of the data):
    /// from the scan window when it holds them, otherwise read into a small buffer. Valid until the next call.</summary>
    private ReadOnlySpan<byte> Peek(long offset, int count)
    {
        count = (int)Math.Min(count, _length - offset);
        if (count <= 0) return default;
        if (offset >= _windowStart && offset + count <= _windowEnd) return _window.AsSpan((int)(offset - _windowStart), count);
        StreamReads.ReadExactlyAt(_stream, offset, _probe.AsSpan(0, count), "the block index");
        return _probe.AsSpan(0, count);
    }
}
