using System.Buffers.Binary;
using PlaIO.Internal;
using PlaIO.Model;
using Xunit;

namespace PlaIO.Tests;

/// <summary>The free-allocation rule of <see cref="BlockScanner"/> (issue #4): a free allocation, kind 0xFFDC, keeps stale
/// bytes of the block it replaced, so the byte scan steps over it by its unit count as the walk does, when the allocation
/// lies inside the data and its end is confirmed. The tests also pin where the scan still takes a stale header, because
/// no rule of the bytes can tell it from a block. All inputs are built here.</summary>
public class BlockScannerFreeAllocationTests
{
    private const ushort FreeKind = 0xFFDC;

    private static List<PlaBlock> Scan(byte[] data, int windowSize = 1 << 20) =>
        new BlockScanner(new MemoryStream(data), data.Length, windowSize).Scan();

    private static byte[] Real(int size, ushort kind = 0xFDEA) =>
        Synthetic.AllocatedBlock(PlaBlockMode.Raw, Enumerable.Repeat((byte)0x11, size).ToArray(), kind: kind, guid: Guid.NewGuid());

    /// <summary>A header that passes the header rules, as left behind by a block that was freed.</summary>
    private static byte[] Stale(int size = 20) => Synthetic.Block(PlaBlockMode.Raw, new byte[size], ver: 1, guid: Guid.NewGuid());

    /// <summary>An allocation whose header this reader does not parse (no flags marker): a 16-byte header of kind
    /// <paramref name="kind"/> and <paramref name="content"/> after it. <paramref name="units"/> overrides the unit count.</summary>
    private static byte[] Allocation(byte[] content, ushort kind = FreeKind, uint? units = null)
    {
        byte[] head = new byte[16];
        "BL"u8.CopyTo(head);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(6), kind);
        head[8] = 1;
        return Synthetic.Allocate(Synthetic.Concat(head, content), units);
    }

    private static byte[] Pool(byte[] content) => Synthetic.PadToUnit(Synthetic.QuickLzPool(((uint)content.Length,
        Synthetic.QuickLzFrame(content, content.Length, flags: 0x46))));

    private static long[] Offsets(IEnumerable<PlaBlock> blocks) => blocks.Select(b => b.Offset).ToArray();

    [Theory]
    [InlineData(64)]
    [InlineData(333)]
    [InlineData(1 << 20)]
    public void StaleHeaderInsideAFreeAllocationIsNotTaken(int windowSize)
    {
        var first = Real(20);
        var free = Allocation(Synthetic.Concat(new byte[5], Stale(), new byte[3]));
        var last = Real(40, kind: 0x0150);
        var data = Synthetic.Fdb(first, free, last);

        var blocks = Scan(data, windowSize);

        Assert.Equal([32L, 32 + first.Length + free.Length], Offsets(blocks));
        Assert.Equal(Offsets(NaiveScanner.Scan(data)), Offsets(blocks));
    }

    [Fact]
    public void StaleHeaderWhoseSizeSwallowsTheNextBlockDoesNotHideIt()
    {
        // The stale header declares a payload that runs over the real block after the allocation.
        var stale = Synthetic.Block(PlaBlockMode.Raw, new byte[10], ver: 1, packed: 200);
        var first = Real(20);
        var free = Allocation(stale);
        var last = Real(30, kind: 0x0150);
        var data = Synthetic.Fdb(first, free, last, new byte[300]);

        Assert.Equal([32L, 32 + first.Length + free.Length], Offsets(Scan(data)));
    }

    public static TheoryData<string> Trailers() => ["block", "allocation", "pool marker", "end of the data", "short tail"];

    /// <summary>What the scan accepts as the end of a free allocation: a block, an allocation header or a compressed
    /// section starts there, or no further header fits in the data.</summary>
    [Theory]
    [MemberData(nameof(Trailers))]
    public void FreeAllocationIsSteppedOverWhenItsEndIsConfirmed(string trailer)
    {
        var first = Real(20);
        var free = Allocation(Synthetic.Concat(new byte[4], Stale(), new byte[3]));
        byte[] tail = trailer switch
        {
            "block" => Real(10),
            "allocation" => Allocation(new byte[16]),
            "pool marker" => Pool(Synthetic.Concat(new byte[3], Stale())),
            "short tail" => new byte[12],
            _ => [],
        };
        var data = Synthetic.Fdb(first, free, tail);

        var blocks = Scan(data);

        Assert.DoesNotContain(blocks, b => b.Offset > 32 && b.Offset < 32 + first.Length + free.Length);
        Assert.Equal(Offsets(NaiveScanner.Scan(data)), Offsets(blocks));
        Assert.Equal(trailer == "block" ? 2 : 1, blocks.Count);
    }

    [Fact]
    public void FreeAllocationWhoseEndNothingConfirmsIsScannedByteByByte()
    {
        // Documented limit: gap bytes follow the allocation, so its unit count is not trusted and the stale header is taken
        // like any header the bytes allow. The real block behind the gap is still found.
        var first = Real(20);
        var stale = Stale();
        var free = Allocation(Synthetic.Concat(new byte[4], stale, new byte[3]));
        var last = Real(30, kind: 0x0150);
        var data = Synthetic.Fdb(first, free, Synthetic.GapUnits(2), last);
        long staleOffset = 32 + first.Length + 16 + 4;
        long lastOffset = 32 + first.Length + free.Length + 32;

        Assert.Equal([32L, staleOffset, lastOffset], Offsets(Scan(data)));
    }

    [Fact]
    public void UnitCountPastTheEndOfTheDataIsNotFollowed()
    {
        var first = Real(20);
        var free = Allocation(Synthetic.Concat(new byte[4], Stale(), new byte[3]), units: 10_000);
        var last = Real(30, kind: 0x0150);
        var data = Synthetic.Fdb(first, free, last);

        var blocks = Scan(data);

        Assert.Contains(blocks, b => b.Offset == 32 + first.Length + free.Length);
        Assert.Contains(blocks, b => b.Offset == 32 + first.Length + 16 + 4);
    }

    [Fact]
    public void UnitCountThatEndsInsideARealBlockIsNotFollowed()
    {
        // The count is too large: the allocation would end inside the next block, where nothing starts, so it is not
        // confirmed and the block is not hidden. The bytes of the allocation are 5 units; its header says 8.
        var first = Real(20);
        var free = Allocation(Synthetic.Concat(new byte[4], Stale(), new byte[3]), units: 8);
        var last = Real(400, kind: 0x0150);
        var data = Synthetic.Fdb(first, free, last);
        long lastOffset = 32 + first.Length + free.Length;

        Assert.Equal(5 * 16, free.Length);
        Assert.Contains(Scan(data), b => b.Offset == lastOffset);
    }

    [Fact]
    public void UnitCountThatIsTooSmallDoesNotHideWhatFollowsTheHeader()
    {
        // The count of 1 ends at the 16-byte header, where a real block starts inside the allocation's own bytes: the block
        // is found, not stepped over.
        var first = Real(20);
        var inner = Real(10);
        var free = Allocation(inner, units: 1);
        var data = Synthetic.Fdb(first, free, Real(30, kind: 0x0150));

        Assert.Contains(Scan(data), b => b.Offset == 32 + first.Length + 16);
    }

    [Fact]
    public void AllocationOfAnotherKindIsNotSteppedOver()
    {
        // Documented limit: only free allocations are known to keep stale bytes, and the scan trusts the unit count of no
        // other header. A header-like run inside such an allocation stays in the index.
        var first = Real(20);
        var other = Allocation(Synthetic.Concat(new byte[4], Stale(), new byte[3]), kind: 0x0150);
        var data = Synthetic.Fdb(first, other, Real(30, kind: 0x0150));

        Assert.Contains(Scan(data), b => b.Offset == 32 + first.Length + 16 + 4);
    }

    [Fact]
    public void HeaderLikeBytesInTheAllocationPaddingOfARealBlockAreStillTakenByTheScan()
    {
        // Documented limit: the scan continues at the end of an accepted payload and does not trust the unit count of a
        // block header, so a header-like run in the padding up to the end of the allocation is not told from a block. The
        // walk steps over the whole allocation and indexes the block only.
        var fake = Synthetic.Block(PlaBlockMode.Raw, [], ver: 1);
        var real = Synthetic.Block(PlaBlockMode.Raw, new byte[20], ver: 1, guid: Guid.NewGuid());
        var allocation = Synthetic.Allocate(Synthetic.Concat(real, fake));
        var data = Synthetic.Fdb(allocation, Real(30, kind: 0x0150));

        var scanned = Scan(data);
        using var document = PlaDocument.Open(new MemoryStream(data));

        Assert.Equal([32L, 32 + real.Length, 32 + allocation.Length], Offsets(scanned));
        Assert.Equal([32L, 32 + allocation.Length], Offsets(document.Blocks));
    }

    [Fact]
    public void FreeHeaderThatFitsItsAllocationIsTakenLikeAnyBlock()
    {
        // The walk indexes a 0xFFDC header that fits its allocation; so does the scan.
        var first = Real(20);
        var freed = Synthetic.AllocatedBlock(PlaBlockMode.Raw, new byte[40], kind: FreeKind, guid: Guid.NewGuid());
        var data = Synthetic.Fdb(first, freed, Real(30, kind: 0x0150));

        var scanned = Scan(data);
        using var document = PlaDocument.Open(new MemoryStream(data));

        Assert.Equal([32L, 32 + first.Length, 32 + first.Length + freed.Length], Offsets(scanned));
        Assert.Equal(Offsets(document.Blocks), Offsets(scanned));
    }

    [Fact]
    public void FreeAllocationAtAShiftedLayoutIsSteppedOverAfterTheWalkStops()
    {
        // One byte in front of the first block moves every unit off the grid; the walk stops at once and the byte scan
        // indexes the file. Free allocations are found by their header, wherever it is.
        var first = Real(20);
        var free = Allocation(Synthetic.Concat(new byte[4], Stale(), new byte[3]));
        var last = Real(30, kind: 0x0150);
        var data = Synthetic.Fdb([0xEE], first, free, last);

        using var document = PlaDocument.Open(new MemoryStream(data));

        Assert.False(document.BlockIndex.IsComplete);
        Assert.Equal(32, document.BlockIndex.ScanStartOffset);
        Assert.Equal([33L, 33 + first.Length + free.Length], Offsets(document.Blocks));
    }

    [Theory]
    [InlineData(64)]
    [InlineData(333)]
    [InlineData(1 << 20)]
    public void WindowedScanEqualsNaiveScanWithFreeAllocations(int windowSize)
    {
        int seedsThatSteppedOver = 0;
        for (int seed = 0; seed < 40; seed++)
        {
            var (data, hidden) = RandomContainerWithFreeAllocations(new Random(seed));
            var expected = NaiveScanner.Scan(data);
            var actual = Scan(data, windowSize);

            Assert.True(expected.Count > 0);
            Assert.Equal(Describe(expected), Describe(actual));
            // Every stale header that sits in a free allocation with a confirmed end is left out.
            var taken = actual.FirstOrDefault(b => hidden.Contains(b.Offset));
            Assert.True(taken is null, $"seed {seed}: the stale header at {taken?.Offset} was taken");
            if (hidden.Count > 0) seedsThatSteppedOver++;
        }
        Assert.True(seedsThatSteppedOver >= 30, $"only {seedsThatSteppedOver} seeds planted a free allocation that is stepped over");
    }

    private static List<string> Describe(List<PlaBlock> blocks) =>
        blocks.Select(b => $"{b.Offset}:{b.Flags:x}:{b.PackedSize}:{b.UnpackedSize}:{b.Mode}:{b.PayloadOffset}").ToList();

    /// <summary>Real blocks, junk, and free allocations holding stale headers. Some free allocations are followed at once
    /// by a block (their end is confirmed, and the stale offsets go to <c>hidden</c>); others get a wrong unit count, a
    /// gap after them, or another kind, which the scan treats as it always did.</summary>
    private static (byte[] Data, HashSet<long> Hidden) RandomContainerWithFreeAllocations(Random random)
    {
        var parts = new List<byte[]> { Synthetic.Header() };
        var hidden = new HashSet<long>();
        long offset = parts[0].Length;
        void Add(byte[] bytes)
        {
            parts.Add(bytes);
            offset += bytes.Length;
        }

        int count = random.Next(6, 25);
        bool previousEndIsConfirmed = false;
        for (int i = 0; i < count; i++)
        {
            // Junk right after a confirmed free allocation would take away the structure that confirms its end.
            if (!previousEndIsConfirmed && random.Next(3) == 0)
            {
                var junk = new byte[random.Next(1, 20)];
                for (int j = 0; j < junk.Length; j++) junk[j] = random.Next(4) == 0 ? "BLDY"u8[random.Next(4)] : (byte)random.Next(256);
                Add(junk);
            }

            Add(Synthetic.AllocatedBlock(PlaBlockMode.Raw, Synthetic.RandomBytes(random, random.Next(0, 200)), kind: 0x0150,
                guid: random.Next(2) == 0 ? Synthetic.RandomGuid(random) : null));
            previousEndIsConfirmed = false;
            if (random.Next(5) == 0) continue;

            bool otherKind = random.Next(10) == 0;
            uint? units = random.Next(8) == 0 ? (uint)random.Next(1, 40) : null;
            bool followedAtOnce = random.Next(6) != 0;
            bool steppedOver = followedAtOnce && !otherKind && units is null;
            var content = new List<byte[]>();
            var staleAt = new List<int>();
            int length = 0;
            for (int s = random.Next(1, 4); s > 0; s--)
            {
                var filler = new byte[random.Next(0, 24)];
                // Only a stepped-over allocation may hold a header whose size overruns it; elsewhere the scan reads the stale
                // headers, and one that swallowed the next structure would send the scan off the planted layout.
                var stale = Synthetic.Block(PlaBlockMode.Raw, Synthetic.RandomBytes(random, random.Next(0, 60)), ver: (byte)random.Next(2),
                    guid: random.Next(2) == 0 ? Synthetic.RandomGuid(random) : null,
                    packed: steppedOver && random.Next(3) == 0 ? (ulong)random.Next(0, 400) : null);
                content.Add(filler);
                staleAt.Add(16 + length + filler.Length);
                content.Add(stale);
                length += filler.Length + stale.Length;
            }

            var free = Allocation(Synthetic.Concat(content.ToArray()), otherKind ? (ushort)0x0150 : FreeKind, units);
            long freeOffset = offset;
            Add(free);
            if (!followedAtOnce) Add(Synthetic.GapUnits(random.Next(1, 3)));
            else if (steppedOver)
            {
                // The next part is a real block, which confirms the end of the allocation.
                foreach (int at in staleAt) hidden.Add(freeOffset + at);
                previousEndIsConfirmed = true;
            }
        }
        Add(Synthetic.AllocatedBlock(PlaBlockMode.Raw, new byte[30], kind: 0x0150, guid: Guid.NewGuid()));
        return (Synthetic.Concat(parts.ToArray()), hidden);
    }
}
