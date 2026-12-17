using System.Buffers.Binary;
using PlaIO.Internal;
using PlaIO.Model;
using Xunit;

namespace PlaIO.Tests;

public class AllocationWalkerTests
{
    private const ushort FreeKind = 0xFFDC;

    private static PlaDocument Open(byte[] data) => PlaDocument.Open(new MemoryStream(data));

    private static List<PlaBlock> Scan(byte[] data) => new BlockScanner(new MemoryStream(data), data.Length).Scan();

    private static byte[] Raw(int size, byte fill = 0x11, ushort kind = 0xFDEA) =>
        Synthetic.AllocatedBlock(PlaBlockMode.Raw, Enumerable.Repeat(fill, size).ToArray(), kind: kind, guid: Guid.NewGuid());

    /// <summary>An allocation whose header this reader does not parse (no flags marker), holding <paramref name="content"/>
    /// after its first 16 bytes: the layout of a free block that keeps the bytes of the blocks it replaced.</summary>
    private static byte[] FreeAllocation(byte[] content, ushort kind = FreeKind)
    {
        byte[] head = new byte[16];
        "BL"u8.CopyTo(head);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(6), kind);
        head[8] = 1;
        return Synthetic.Allocate(Synthetic.Concat(head, content));
    }

    [Fact]
    public void AllocationsAreIndexedAtUnitBoundariesWithTheirLength()
    {
        byte[][] parts =
        [
            Raw(20),
            Synthetic.AllocatedBlock(PlaBlockMode.ZeroMask, Synthetic.ZeroMask(new byte[50]), unpacked: 50, kind: 0x0123, guid: Guid.NewGuid()),
            Synthetic.AllocatedBlock(PlaBlockMode.Lz, new byte[30], unpacked: 90, extra: 5, tag: "DY"),
            Raw(300),
        ];
        var data = Synthetic.Fdb(parts);
        using var document = Open(data);

        Assert.True(document.BlockIndex.IsComplete);
        Assert.Null(document.BlockIndex.WalkStopReason);
        Assert.Equal(4, document.Blocks.Count);
        long offset = 32;
        for (int i = 0; i < parts.Length; i++)
        {
            var block = document.Blocks[i];
            Assert.Equal(offset, block.Offset);
            Assert.Equal(parts[i].Length, block.AllocationLength);
            Assert.Equal(block.AllocationLength, 16L * block.Id);
            Assert.True(block.End <= offset + parts[i].Length);
            offset += parts[i].Length;
        }
        // Without traps the walk and the byte scan agree on every block.
        Assert.Equal(Scan(data).Select(b => (b.Offset, b.End, b.Mode, b.Kind)), document.Blocks.Select(b => (b.Offset, b.End, b.Mode, b.Kind)));
    }

    [Fact]
    public void StaleHeaderInsideAFreeAllocationIsNotIndexed()
    {
        var stale = Synthetic.Block(PlaBlockMode.Raw, new byte[40], ver: 1, guid: Guid.NewGuid());
        var first = Raw(16);
        var free = FreeAllocation(Synthetic.Concat(new byte[5], stale, new byte[7]));
        var last = Raw(24);
        var data = Synthetic.Fdb(first, free, last);
        long staleOffset = 32 + first.Length + 16 + 5;

        // The byte scan steps over the free allocation as the walk does: its end is where the next block starts, so the
        // unit count is not followed over anything real, and the stale header inside is not taken.
        Assert.Equal([32L, 32 + first.Length + free.Length], Scan(data).Select(b => b.Offset));

        using var document = Open(data);
        Assert.True(document.BlockIndex.IsComplete);
        Assert.Equal(1, document.BlockIndex.UnparsedAllocations);
        Assert.DoesNotContain(document.Blocks, b => b.Offset == staleOffset);
        Assert.Equal(2, document.Blocks.Count);
        Assert.Equal(data.Length, document.Blocks[1].Offset + document.Blocks[1].AllocationLength);
    }

    [Fact]
    public void StaleHeaderThatOutrunsItsAllocationDoesNotHideTheNextBlock()
    {
        // A free allocation whose old header still declares a payload longer than the allocation, followed by a real
        // block that lies inside that old payload.
        var stale = Synthetic.AllocatedBlock(PlaBlockMode.Raw, new byte[400], kind: FreeKind, guid: Guid.NewGuid());
        var free = Synthetic.Allocate(stale[..64]);
        var next = Raw(40, kind: 0x0150);
        var data = Synthetic.Fdb(free, next, Synthetic.GapUnits(30));
        long nextOffset = 32 + free.Length;

        // The byte scan steps over the free allocation like the walk, so the real block behind the stale header is kept.
        var scanned = Scan(data);
        Assert.Equal(nextOffset, Assert.Single(scanned).Offset);

        using var document = Open(data);
        Assert.Equal(1, document.BlockIndex.UnparsedAllocations);
        Assert.Equal(nextOffset, Assert.Single(document.Blocks).Offset);
        Assert.Equal(30, document.BlockIndex.GapUnits);
        Assert.True(document.BlockIndex.IsComplete);
    }

    [Fact]
    public void HeaderLookAlikeInsideACompressedSectionIsNotIndexed()
    {
        var lookAlike = Synthetic.Block(PlaBlockMode.Raw, new byte[20], ver: 1, guid: Guid.NewGuid());
        byte[] content = Synthetic.Concat([0x33, 0x33, 0x33], lookAlike);
        var section = Synthetic.PadToUnit(Synthetic.QuickLzPool(((uint)content.Length,
            Synthetic.QuickLzFrame(content, content.Length, flags: 0x46))));
        var first = Raw(10);
        var data = Synthetic.Fdb(first, section, Raw(30));
        long sectionOffset = 32 + first.Length;
        long lookAlikeOffset = sectionOffset + 32 + 4 + 9 + 3;

        // The byte scan skips the section like the walk does, so it takes no entry from its bytes.
        Assert.DoesNotContain(Scan(data), b => b.Offset == lookAlikeOffset);

        using var document = Open(data);
        Assert.True(document.BlockIndex.IsComplete);
        Assert.Equal(1, document.BlockIndex.CompressedSections);
        Assert.Equal([32L, sectionOffset + section.Length], document.Blocks.Select(b => b.Offset));
        var pool = Assert.Single(document.FindCompressedPools());
        Assert.Equal(sectionOffset, pool.Offset);
        Assert.Equal(content, pool.Decode());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(15)]
    public void UnalignedCompressedSectionRemainsDiscoverable(int leadingBytes)
    {
        var first = Raw(8);
        byte[] content = [0x21, 0x33, 0x55];
        var poolBytes = Synthetic.QuickLzPool(((uint)content.Length,
            Synthetic.QuickLzFrame(content, content.Length, flags: 0x44)));
        var data = Synthetic.Fdb(first, Synthetic.PadToUnit(Synthetic.Concat(new byte[leadingBytes], poolBytes)));
        using var document = Open(data);

        long gapOffset = 32 + first.Length;
        Assert.Equal(gapOffset, document.BlockIndex.ScanStartOffset);
        Assert.Contains("a compressed section", document.BlockIndex.WalkStopReason);
        var pool = Assert.Single(document.FindCompressedPools());
        Assert.Equal(gapOffset + leadingBytes, pool.Offset);
        Assert.Equal(content, pool.Decode());
    }

    [Fact]
    public void GapUnitsAndOneUnitAllocationsAreSteppedOver()
    {
        // A one-unit allocation is shorter than a full header; its unit count still says where the next block starts.
        byte[] shortBlock = new byte[16];
        "BL"u8.CopyTo(shortBlock);
        BinaryPrimitives.WriteUInt32LittleEndian(shortBlock.AsSpan(2), 1);
        shortBlock[8] = 1;
        shortBlock[9] = 0xA0;
        shortBlock[10] = 0x80;
        var first = Raw(8);
        var data = Synthetic.Fdb(first, Synthetic.GapUnits(3), shortBlock, Raw(70), Synthetic.GapUnits(1, fill: 0));
        using var document = Open(data);

        Assert.True(document.BlockIndex.IsComplete);
        Assert.Equal(4, document.BlockIndex.GapUnits);
        Assert.Equal(1, document.BlockIndex.UnparsedAllocations);
        Assert.Equal([32L, 32 + first.Length + 48 + 16], document.Blocks.Select(b => b.Offset));
    }

    [Fact]
    public void FreeAllocationWhosePayloadOutrunsItIsSteppedOver()
    {
        var full = Raw(60, kind: FreeKind);
        var cut = Synthetic.Allocate(full[..^16]);
        var data = Synthetic.Fdb(cut, Raw(12));
        using var document = Open(data);

        Assert.True(document.BlockIndex.IsComplete);
        Assert.Equal(1, document.BlockIndex.UnparsedAllocations);
        Assert.Equal(32 + cut.Length, Assert.Single(document.Blocks).Offset);
    }

    [Fact]
    public void LiveBlockWhosePayloadOutrunsItsAllocationFallsBackToTheScan()
    {
        // The u32 at +2 cannot be a unit count when the payload runs past it.
        var full = Raw(60, kind: 0x0140);
        var cut = Synthetic.Allocate(full[..^16]);
        var data = Synthetic.Fdb(Raw(12), cut, Raw(12));
        using var document = Open(data);

        Assert.Equal(32 + 48, document.BlockIndex.ScanStartOffset);
        Assert.Contains("past its 80-byte allocation", document.BlockIndex.WalkStopReason);
        Assert.Equal(Scan(data).Select(b => b.Offset), document.Blocks.Select(b => b.Offset));
        Assert.Null(document.Blocks[1].AllocationLength);
    }

    [Fact]
    public void FileThatDoesNotEndOnAUnitFallsBackToTheScanAfterTheLastAllocation()
    {
        var first = Raw(20);
        var second = Raw(40);
        var data = Synthetic.Fdb(first, second, [1, 2, 3, 4, 5]);
        using var document = Open(data);

        var index = document.BlockIndex;
        Assert.False(index.IsComplete);
        Assert.Equal(32 + first.Length + second.Length, index.ScanStartOffset);
        Assert.Contains("16-byte unit", index.WalkStopReason);
        Assert.Equal(2, document.Blocks.Count);
        Assert.All(document.Blocks, b => Assert.NotNull(b.AllocationLength));
    }

    [Fact]
    public void AllocationPastTheEndFallsBackToTheScan()
    {
        // An unpadded last block whose u32 at +2 is not a unit count.
        var first = Raw(20);
        var tail = Synthetic.Block(PlaBlockMode.Raw, new byte[9], ver: 1, guid: Guid.NewGuid());
        var data = Synthetic.Fdb(first, tail);
        using var document = Open(data);

        long tailOffset = 32 + first.Length;
        Assert.Equal(tailOffset, document.BlockIndex.ScanStartOffset);
        Assert.Contains($"0x{tailOffset:x}", document.BlockIndex.WalkStopReason);
        Assert.Contains("past the end of the file", document.BlockIndex.WalkStopReason);
        Assert.Equal(2, document.Blocks.Count);
        Assert.NotNull(document.Blocks[0].AllocationLength);
        Assert.Equal(tailOffset, document.Blocks[1].Offset);
        Assert.Null(document.Blocks[1].AllocationLength);
    }

    [Fact]
    public void UnalignedBlocksFallBackToTheScanFromTheFirstUnitThatHidesAHeader()
    {
        // Blocks laid end to end without padding: the second header is inside a unit the walk would skip.
        var data = Synthetic.Fdb(Raw(20), Synthetic.Block(PlaBlockMode.Raw, new byte[19], ver: 1, guid: Guid.NewGuid(), id: 2),
            Synthetic.Block(PlaBlockMode.Raw, new byte[33], ver: 1, guid: Guid.NewGuid(), id: 3));
        using var document = Open(data);

        // The second header's u32 at +2 is too small for its payload, so the walk stops at it.
        Assert.Equal(32 + 64, document.BlockIndex.ScanStartOffset);
        Assert.Contains("past its 32-byte allocation", document.BlockIndex.WalkStopReason);
        Assert.Equal(3, document.Blocks.Count);
        Assert.Equal(Scan(data).Select(b => b.Offset), document.Blocks.Select(b => b.Offset));
    }

    [Fact]
    public void HeaderInsideAGapUnitFallsBackToTheScanFromThatUnit()
    {
        var first = Raw(8);
        var data = Synthetic.Fdb(first, [0xEE, 0xEE, 0xEE, 0xEE, 0xEE, 0xEE, 0xEE],
            Synthetic.Block(PlaBlockMode.Raw, new byte[40], ver: 1, guid: Guid.NewGuid()));
        using var document = Open(data);

        long unit = 32 + first.Length;
        Assert.Equal(unit, document.BlockIndex.ScanStartOffset);
        Assert.Contains($"0x{unit + 7:x} lies in a unit the walk would skip", document.BlockIndex.WalkStopReason);
        Assert.Equal([32L, unit + 7], document.Blocks.Select(b => b.Offset));
    }

    [Fact]
    public void VersionZeroHeaderAtTheStartFallsBackToTheScanFromTheStart()
    {
        var data = Synthetic.Fdb(Synthetic.AllocatedBlock(PlaBlockMode.Raw, new byte[20], ver: 0), Raw(16));
        using var document = Open(data);

        Assert.Equal(32, document.BlockIndex.ScanStartOffset);
        Assert.Equal(0, document.Blocks[0].Version);
        Assert.Equal(Scan(data).Select(b => b.Offset), document.Blocks.Select(b => b.Offset));
    }

    [Fact]
    public void CompressedSectionThatDoesNotParseFallsBackToTheScan()
    {
        var section = Synthetic.PadToUnit(Synthetic.QuickLzPool((3, Synthetic.QuickLzFrame([1, 2, 3], 3, flags: 0x44))));
        BinaryPrimitives.WriteUInt64LittleEndian(section.AsSpan(24), 7); // frame count no longer matches
        var data = Synthetic.Fdb(Raw(10), section, Raw(30));
        using var document = Open(data);

        Assert.Equal(32 + 48, document.BlockIndex.ScanStartOffset);
        Assert.Contains("compressed section", document.BlockIndex.WalkStopReason);
        Assert.Equal(2, document.Blocks.Count);
    }

    [Fact]
    public void HeaderOnlyFileHasACompleteEmptyIndex()
    {
        using var document = Open(Synthetic.Header());
        Assert.Empty(document.Blocks);
        Assert.True(document.BlockIndex.IsComplete);
        Assert.Equal(0, document.BlockIndex.GapUnits);
    }

    [Fact]
    public void BlockLimitIsEnforced()
    {
        var data = Synthetic.Fdb(Raw(4), Raw(4), Raw(4));
        var walker = new AllocationWalker(new MemoryStream(data), data.Length, maxBlocks: 2);
        Assert.Throws<InvalidDataException>(() => walker.Walk());
    }

    [Fact]
    public void LargeAllocationIsSteppedOverWithoutReadingIt()
    {
        var big = Raw(3_000_000, fill: 0x42);
        var data = Synthetic.Fdb(big, Raw(10));
        var stream = new CountingStream(data);
        using var document = PlaDocument.Open(stream, leaveOpen: true);
        Assert.Equal(2, document.Blocks.Count);
        Assert.True(stream.BytesRead < 64 * 1024, $"read {stream.BytesRead} bytes");
    }

    private sealed class CountingStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public long BytesRead { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, count);
            BytesRead += read;
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            int read = base.Read(buffer);
            BytesRead += read;
            return read;
        }
    }
}
