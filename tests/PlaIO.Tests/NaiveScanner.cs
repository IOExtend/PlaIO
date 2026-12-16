using PlaIO.Internal;
using PlaIO.Model;

namespace PlaIO.Tests;

/// <summary>The block index rule applied literally over a byte array with a one-byte step; a compressed section is
/// skipped whole. Used only to check that the windowed scanner finds exactly the same blocks.</summary>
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
            else if (BlockHeaderParser.TryParse(data.AsSpan((int)pos), pos, data.Length, out var block))
            {
                blocks.Add(block);
                pos = block.End;
            }
            else pos++;
        }
        return blocks;
    }
}
