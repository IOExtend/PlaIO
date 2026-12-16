using PlaIO.Internal;
using PlaIO.Model;

namespace PlaIO.Tests;

/// <summary>The block index rule applied literally over a byte array with a one-byte step: a header that parses is a
/// block unless nothing confirms its end and a confirmed block crosses it; a compressed section is skipped whole. Used
/// only to check that the windowed scanner finds exactly the same blocks.</summary>
internal static class NaiveScanner
{
    public static List<PlaBlock> Scan(byte[] data)
    {
        var blocks = new List<PlaBlock>();
        using var stream = new MemoryStream(data);
        long pos = 32;
        while (pos + 13 <= data.Length)
        {
            if (data.AsSpan((int)pos).StartsWith(PoolReader.Signature) && PoolReader.TryReadRange(stream, data.Length, pos) is { } section)
                pos = section.End;
            else if (BlockHeaderParser.TryParse(data.AsSpan((int)pos), pos, data.Length, out var block) && !IsContradicted(data, block))
            {
                blocks.Add(block);
                pos = block.End;
            }
            else pos++;
        }
        return blocks;
    }

    private static bool IsContradicted(byte[] data, PlaBlock candidate)
    {
        if (IsConfirmed(data, candidate.End)) return false;
        for (long at = candidate.Offset + 1; at < candidate.End; at++)
        {
            if (BlockHeaderParser.TryParse(data.AsSpan((int)at), at, data.Length, out var other) && other.End > candidate.End &&
                IsConfirmed(data, other.End))
                return true;
        }
        return false;
    }

    /// <summary>The end of a block is confirmed when no header fits after it, or a block header, an allocation header or a
    /// compressed-section marker starts at the end or at the next 16-byte unit boundary.</summary>
    private static bool IsConfirmed(byte[] data, long end)
    {
        if (data.Length - end < 13) return true;
        long unitEnd = 32 + (end - 32 + 15) / 16 * 16;
        return StructureStartsAt(data, end) || StructureStartsAt(data, unitEnd);
    }

    private static bool StructureStartsAt(byte[] data, long at)
    {
        if (at >= data.Length) return false;
        var head = data.AsSpan((int)at);
        return BlockHeaderParser.TryParse(head, at, data.Length, out _) || AllocationWalker.StartsAllocation(head) ||
            head.StartsWith(PoolReader.Signature);
    }
}
