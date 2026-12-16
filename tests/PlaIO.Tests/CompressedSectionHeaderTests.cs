using PlaIO.Internal;
using PlaIO.Model;
using Xunit;

namespace PlaIO.Tests;

/// <summary>Mode 1 entries that did not decode to their declared size. In real files every compressed section starts
/// with a block, and the first literals of a QuickLZ frame are stored as they are, so its header can be read from the
/// section bytes. The fields and the payload after the first control word are not the block's own bytes, so such an
/// entry does not decode. The fixtures here build that layout from synthetic bytes.</summary>
public class CompressedSectionHeaderTests
{
    /// <summary>Pool header, frame size and long frame header: where the frame body (its first control word) starts.</summary>
    private const int FrameBodyOffset = 32 + 4 + 9;

    private static readonly Guid BlockGuid = new("6f1d2a40-3b7c-4e55-9a10-5c2b7d8e9f01");

    /// <summary>A mode 1 block whose 72 stream bytes are all-zero masks: it unpacks to 576 zero bytes.</summary>
    private static byte[] ZeroRunBlock() =>
        Synthetic.Block(PlaBlockMode.ZeroMask, new byte[72], ver: 1, unpacked: 576, guid: BlockGuid, extra: 7, kind: 0x00A7);

    /// <summary>The bytes of a compressed section whose one frame holds <paramref name="content"/>: literals behind control
    /// words (flags 0x47) or stored (flags 0x46).</summary>
    private static byte[] Pool(byte[] content, byte frameFlags) =>
        Synthetic.QuickLzPool(((uint)content.Length,
            Synthetic.QuickLzFrame(frameFlags == 0x47 ? Synthetic.QuickLzLiterals(content) : content, content.Length, frameFlags)));

    private static byte[] RawBlock(int size) => Synthetic.Block(PlaBlockMode.Raw, Enumerable.Repeat((byte)0x11, size).ToArray());

    /// <summary>Mode 1 payload with zero and non-zero bytes and a length that is not a multiple of eight.</summary>
    private static byte[] Plain(int length, int seed) =>
        Enumerable.Range(0, length).Select(i => (i * 7 + seed) % 5 == 0 ? (byte)0 : (byte)(i * 31 + seed)).ToArray();

    private static byte[] ModeOne(byte[] plain) => Synthetic.Block(PlaBlockMode.ZeroMask, Synthetic.ZeroMask(plain), unpacked: (uint)plain.Length);

    private static List<PlaBlock> Scan(byte[] data) => new BlockScanner(new MemoryStream(data), data.Length).Scan();

    private static byte[] Decode(byte[] data, PlaBlock block)
    {
        var plain = new byte[block.UnpackedSize];
        PayloadDecoder.DecodeZeroMask(data.AsSpan((int)block.PayloadOffset, (int)block.PackedSize), plain);
        return plain;
    }

    [Theory]
    [InlineData(0x47)]
    [InlineData(0x46)]
    public void BlockHeaderInsideACompressedSectionIsNotIndexed(byte frameFlags)
    {
        var first = RawBlock(16);
        var before = ModeOne(Plain(50, 1));
        var section = Synthetic.PadToUnit(Pool(ZeroRunBlock(), frameFlags));
        var after = ModeOne(Plain(77, 2));
        var data = Synthetic.Fdb(first, before, section, after);

        long beforeOffset = 32 + first.Length, sectionOffset = beforeOffset + before.Length, afterOffset = sectionOffset + section.Length;
        var blocks = Scan(data);

        Assert.Equal([32L, beforeOffset, afterOffset], blocks.Select(b => b.Offset));
        Assert.DoesNotContain(blocks, b => b.Offset > sectionOffset && b.Offset < afterOffset);
    }

    [Fact]
    public void ByteScanSkipsManyFramesWithoutRetainingTheirHeaders()
    {
        var frame = Synthetic.QuickLzFrame([1], 1, 0x44);
        var section = Synthetic.QuickLzPool(Enumerable.Repeat((1u, frame), 262144).ToArray());
        var last = RawBlock(16);
        var data = Synthetic.Fdb(RawBlock(16), section, last);

        long before = GC.GetAllocatedBytesForCurrentThread();
        var blocks = Scan(data);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal([32L, data.Length - last.Length], blocks.Select(b => b.Offset));
        // Allow the 1 MiB scan window and ample overhead, but not a list of frame descriptors.
        Assert.True(allocated < 2 << 20, $"Scan allocated {allocated} bytes.");
    }

    [Fact]
    public void SectionAtTheEndOfTheFileIsSkipped()
    {
        var first = RawBlock(16);
        var data = Synthetic.Fdb(first, Pool(ZeroRunBlock(), 0x47));

        Assert.Equal(32, Assert.Single(Scan(data)).Offset);
    }

    [Theory]
    [InlineData(64)]
    [InlineData(100)]
    public void SectionIsSkippedAtEveryPositionInTheWindow(int windowSize)
    {
        var section = Pool(ZeroRunBlock(), 0x47);
        var last = RawBlock(5);
        // Moving the section by one byte at a time puts its marker and its first header on every side of a window edge.
        for (int lead = 0; lead < 2 * windowSize; lead++)
        {
            var data = Synthetic.Fdb(new byte[lead], section, last);
            var blocks = new BlockScanner(new MemoryStream(data), data.Length, windowSize).Scan();
            Assert.True(blocks.Count == 1 && blocks[0].Offset == data.Length - last.Length, $"lead {lead}: {blocks.Count} blocks");
        }
    }

    [Fact]
    public void SectionMarkerWhoseFramesDoNotParseDoesNotHideTheNextBlock()
    {
        var marker = Pool(ZeroRunBlock(), 0x47)[..16];
        var last = RawBlock(24);
        var data = Synthetic.Fdb(RawBlock(16), marker, new byte[10], last);

        var blocks = Scan(data);

        Assert.Equal([32L, data.Length - last.Length], blocks.Select(b => b.Offset));
    }

    [Fact]
    public void ModeOneBlocksAroundASectionAreIndexedAndDecodeUnchanged()
    {
        byte[] plainBefore = Plain(50, 1), plainAfter = Plain(77, 2);
        var before = ModeOne(plainBefore);
        var section = Synthetic.PadToUnit(Pool(ZeroRunBlock(), 0x47));
        var after = ModeOne(plainAfter);

        var withSection = Synthetic.Fdb(before, section, after);
        var blocks = Scan(withSection);

        Assert.Equal([32L, 32L + before.Length + section.Length], blocks.Select(b => b.Offset));
        Assert.All(blocks, b => Assert.Equal(PlaBlockMode.ZeroMask, b.Mode));
        Assert.Equal(plainBefore, Decode(withSection, blocks[0]));
        Assert.Equal(plainAfter, Decode(withSection, blocks[1]));

        // The same blocks without the section give the same fields and payloads.
        var without = Synthetic.Fdb(before, after);
        var expected = Scan(without);
        Assert.Equal(expected.Select(b => (b.Flags, b.PackedSize, b.UnpackedSize, b.End - b.Offset)),
            blocks.Select(b => (b.Flags, b.PackedSize, b.UnpackedSize, b.End - b.Offset)));
        Assert.Equal(expected.Select(b => Decode(without, b)), blocks.Select(b => Decode(withSection, b)));
    }

    [Fact]
    public void EveryModeOneBlockOfAFileIndexedByTheByteScanDecodes()
    {
        byte[] plainBefore = Plain(50, 1), plainAfter = Plain(77, 2);
        var before = Synthetic.AllocatedBlock(PlaBlockMode.ZeroMask, Synthetic.ZeroMask(plainBefore), unpacked: (uint)plainBefore.Length);
        var after = Synthetic.AllocatedBlock(PlaBlockMode.ZeroMask, Synthetic.ZeroMask(plainAfter), unpacked: (uint)plainAfter.Length);
        // One byte in front of the marker puts the section off the unit grid; the walk stops there and the byte scan
        // indexes the rest of the file.
        var section = Synthetic.PadToUnit(Synthetic.Concat([0], Pool(ZeroRunBlock(), 0x47)));
        using var document = PlaDocument.Open(new MemoryStream(Synthetic.Fdb(before, section, after)));

        Assert.Equal(32L + before.Length, document.BlockIndex.ScanStartOffset);
        Assert.Equal([32L, 32L + before.Length + section.Length], document.Blocks.Select(b => b.Offset));
        Assert.Equal(plainBefore, document.ReadPayload(document.Blocks[0]));
        Assert.Equal(plainAfter, document.ReadPayload(document.Blocks[1]));
        Assert.Empty(document.OpenStream().SkippedBlocks);
    }

    [Fact]
    public void HeaderSeenThroughTheFrameDoesNotDecodeButTheBlockOfTheDecodedSectionDoes()
    {
        byte[] content = ZeroRunBlock();
        var data = Synthetic.Fdb(Pool(content, 0x47));

        // The bytes after the first control word read as a header that passes the index rules, but its payload is
        // interleaved with further control words and does not unpack to the declared size.
        long seenAt = 32 + FrameBodyOffset + 4;
        Assert.True(BlockHeaderParser.TryParse(data.AsSpan((int)seenAt), seenAt, data.Length, out var seen));
        Assert.Equal(PlaBlockMode.ZeroMask, seen.Mode);
        Assert.Equal(576, seen.UnpackedSize);
        Assert.Throws<InvalidDataException>(() => Decode(data, seen));

        // Read from the decoded section the same block decodes to its declared size.
        using var document = PlaDocument.Open(new MemoryStream(data));
        byte[] decoded = Assert.Single(document.FindCompressedPools()).Decode();
        Assert.Equal(content, decoded);
        Assert.True(BlockHeaderParser.TryParse(decoded, 0, decoded.Length, out var real));
        Assert.Equal(new byte[576], Decode(decoded, real));
    }
}
