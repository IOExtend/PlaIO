using System.Buffers.Binary;
using PlaIO.Internal;
using PlaIO.Model;
using Xunit;

namespace PlaIO.Tests;

/// <summary>The extent rule of <see cref="BlockScanner"/>: a header look-alike whose payload swallows real blocks is
/// rejected when a confirmed block crosses it. All inputs are built here.</summary>
public class BlockScannerValidationTests
{
    private static BlockScanner Scanner(byte[] data, int windowSize = 1 << 20, long maxLookaheadBytes = FdbFormat.MaxScanLookaheadBytes) =>
        new(new MemoryStream(data), data.Length, windowSize, maxLookaheadBytes: maxLookaheadBytes);

    private static List<PlaBlock> Scan(byte[] data, int windowSize = 1 << 20) => Scanner(data, windowSize).Scan();

    private static byte[] RawBlock(int size, byte fill = 0x11) => Synthetic.Block(PlaBlockMode.Raw, Enumerable.Repeat(fill, size).ToArray());

    /// <summary>A header whose declared payload is <paramref name="junk"/> bytes of its own plus
    /// <paramref name="into"/> more than the bytes that follow: the real blocks after it lie inside its extent.</summary>
    private static byte[] FakeHeader(int junk, int coveredAfter) =>
        Synthetic.Block(PlaBlockMode.Raw, new byte[junk], packed: (ulong)(junk + coveredAfter));

    /// <summary>A fake header, then two real blocks; the fake's extent holds the first block and ends 4 bytes into the
    /// second.</summary>
    private static (byte[] Body, long First, long Second) SwallowedChain(int secondSize = 31)
    {
        var first = RawBlock(20);
        var second = RawBlock(secondSize);
        var fake = FakeHeader(junk: 7, coveredAfter: first.Length + 4);
        return (Synthetic.Concat(fake, first, second), 32 + fake.Length, 32 + fake.Length + first.Length);
    }

    private static byte[] Padding(int bodyLength) => new byte[(16 - bodyLength % 16) % 16];

    [Fact]
    public void FakeHeaderThatSwallowsTheStartOfARealChainIsRejected()
    {
        var (body, first, second) = SwallowedChain();
        var scanner = Scanner(Synthetic.Fdb(body));

        var blocks = scanner.Scan();

        Assert.Equal([first, second], blocks.Select(b => b.Offset));
        var rejected = Assert.Single(scanner.Rejected);
        Assert.Equal(32, rejected.Candidate.Offset);
        Assert.Contains($"0x{second:x}", rejected.Reason);
        Assert.Equal(1, scanner.RejectedCount);
        Assert.False(scanner.LookaheadLimitReached);
    }

    [Fact]
    public void FakeHeaderAfterAnAcceptedBlockIsRejectedToo()
    {
        var (body, first, second) = SwallowedChain();
        var lead = RawBlock(9);
        var blocks = Scan(Synthetic.Fdb(lead, [0xEE, 0xEE, 0xEE], body));

        long shift = lead.Length + 3;
        Assert.Equal([32L, first + shift, second + shift], blocks.Select(b => b.Offset));
    }

    [Fact]
    public void RealBlocksAreScannedAsBeforeWhenNothingCrossesThem()
    {
        var data = Synthetic.Fdb(RawBlock(20), RawBlock(31), [0xEE, 0xEE, 0xEE], RawBlock(12), new byte[40]);
        var scanner = Scanner(data);

        var blocks = scanner.Scan();

        Assert.Equal(3, blocks.Count);
        Assert.Equal(blocks.Select(b => b.Offset), NaiveScanner.Scan(data).Select(b => b.Offset));
        Assert.Empty(scanner.Rejected);
    }

    public static TheoryData<string> Trailers() => ["nothing", "short tail", "block", "padded block", "padded pool marker", "padded allocation"];

    /// <summary>What follows the real chain confirms the end of the last real block, so the fake is rejected.</summary>
    [Theory]
    [MemberData(nameof(Trailers))]
    public void RealChainFollowedByAStructureConfirmsItself(string trailer)
    {
        var (body, first, second) = SwallowedChain();
        byte[] pad = Padding(body.Length);
        Assert.NotEmpty(pad);
        byte[] allocation = new byte[16];
        "BL"u8.CopyTo(allocation);
        BinaryPrimitives.WriteUInt32LittleEndian(allocation.AsSpan(2), 1);
        allocation[8] = 1;
        byte[] marker = [0x79, 0xA8, 0xA9, 0x96, 0x45, 0xB4, 0x4A, 0xF3, 0x98, 0x38, 0x33, 0xC3, 0x3A, 0x06, 0x1B, 0x06];
        byte[] tail = trailer switch
        {
            "nothing" => [],
            "short tail" => new byte[12],
            "block" => RawBlock(10),
            "padded block" => Synthetic.Concat(pad, RawBlock(10)),
            "padded pool marker" => Synthetic.Concat(pad, marker),
            _ => Synthetic.Concat(pad, allocation),
        };
        var data = Synthetic.Fdb(body, tail);

        var blocks = Scan(data);

        Assert.Equal([first, second], blocks.Select(b => b.Offset).Take(2));
        Assert.DoesNotContain(blocks, b => b.Offset == 32);
        Assert.Equal(NaiveScanner.Scan(data).Select(b => b.Offset), blocks.Select(b => b.Offset));
    }

    [Fact]
    public void ChainFollowedByJunkIsNotConfirmedSoTheHeaderStays()
    {
        // Both the fake header and the last real block end where nothing starts; the bytes cannot tell which is real.
        // The earlier header is kept, as the scan has always done.
        var (body, _, _) = SwallowedChain();
        var scanner = Scanner(Synthetic.Fdb(body, Enumerable.Repeat((byte)0xEE, 40).ToArray()));

        var block = Assert.Single(scanner.Scan());

        Assert.Equal(32, block.Offset);
        Assert.Empty(scanner.Rejected);
    }

    [Fact]
    public void FakeHeaderEndingExactlyWhereTheChainEndsStaysAsOneBlock()
    {
        // A header whose payload is exactly the real blocks is a container block as far as the bytes go.
        var first = RawBlock(20);
        var second = RawBlock(31);
        var fake = FakeHeader(junk: 7, coveredAfter: first.Length + second.Length);

        var blocks = Scan(Synthetic.Fdb(fake, first, second, RawBlock(5)));

        Assert.Equal([32L, 32 + fake.Length + first.Length + second.Length], blocks.Select(b => b.Offset));
    }

    [Fact]
    public void CrossingHeaderInsidePayloadDoesNotRejectARealBlockWhenItsEndIsNotConfirmed()
    {
        // A real block followed by junk is unconfirmed; the header inside its payload runs past its end into junk, but
        // that header is not confirmed either, so the real block stays.
        var fake = Synthetic.Block(PlaBlockMode.Raw, [], packed: 10);
        var real = Synthetic.Block(PlaBlockMode.Raw, Synthetic.Concat(new byte[4], fake));
        var data = Synthetic.Fdb(real, Enumerable.Repeat((byte)0xEE, 40).ToArray());
        var scanner = Scanner(data);

        var block = Assert.Single(scanner.Scan());

        Assert.Equal(32, block.Offset);
        Assert.Equal(32 + real.Length, block.End);
        Assert.Empty(scanner.Rejected);
    }

    [Fact]
    public void BlocksInsideAnUnconfirmedBlocksPayloadStayInsideIt()
    {
        var inner = Synthetic.Concat(RawBlock(10), RawBlock(12));
        var outer = Synthetic.Block(PlaBlockMode.Raw, Synthetic.Concat(new byte[3], inner));
        var scanner = Scanner(Synthetic.Fdb(outer, Enumerable.Repeat((byte)0xEE, 40).ToArray()));

        var block = Assert.Single(scanner.Scan());

        Assert.Equal(32, block.Offset);
        Assert.Empty(scanner.Rejected);
    }

    [Theory]
    [InlineData(64)]
    [InlineData(100)]
    [InlineData(333)]
    [InlineData(1 << 20)]
    public void LongFakePayloadIsCheckedAcrossWindows(int windowSize)
    {
        var first = RawBlock(20);
        var second = RawBlock(35);
        var fake = FakeHeader(junk: 900, coveredAfter: first.Length + 6);
        var data = Synthetic.Fdb(fake, first, second);

        var blocks = Scan(data, windowSize);

        Assert.Equal([32L + fake.Length, 32 + fake.Length + first.Length], blocks.Select(b => b.Offset));
    }

    [Fact]
    public void LookaheadBudgetBoundsTheExtraReadingAndFallsBackToTheHeaderRule()
    {
        var (body, _, _) = SwallowedChain();
        var scanner = Scanner(Synthetic.Fdb(body), maxLookaheadBytes: 8);

        var block = Assert.Single(scanner.Scan());

        Assert.Equal(32, block.Offset);
        Assert.True(scanner.LookaheadLimitReached);
        Assert.Empty(scanner.Rejected);
    }

    [Fact]
    public void RejectionsAreCountedExactlyButListedUpToALimit()
    {
        // 1100 headers laid end to end; each one's payload ends inside the real block after them, which is confirmed.
        const int count = 1100;
        var real = RawBlock(40);
        long realOffset = 32 + 13 * count;
        long end = realOffset + 5;
        var headers = new List<byte[]>();
        for (int i = 0; i < count; i++)
        {
            long payloadOffset = 32 + 13L * (i + 1);
            headers.Add(Synthetic.Block(PlaBlockMode.Raw, [], packed: (ulong)(end - payloadOffset)));
        }
        Assert.All(headers, h => Assert.Equal(13, h.Length));
        var scanner = Scanner(Synthetic.Fdb(Synthetic.Concat(headers.ToArray()), real));

        var block = Assert.Single(scanner.Scan());

        Assert.Equal(realOffset, block.Offset);
        Assert.Equal(count, scanner.RejectedCount);
        Assert.Equal(1024, scanner.Rejected.Count);
        Assert.Equal(32, scanner.Rejected[0].Candidate.Offset);
    }

    [Fact]
    public void RejectedListIsResetByTheNextScan()
    {
        var (body, _, _) = SwallowedChain();
        var scanner = Scanner(Synthetic.Fdb(body));

        scanner.Scan();
        scanner.Scan();

        Assert.Equal(1, scanner.RejectedCount);
        Assert.Single(scanner.Rejected);
    }

    [Fact]
    public void ScanFallbackAfterTheWalkStopsRejectsTheFakeHeader()
    {
        // The walk stops at the unit that holds a header it would skip; the byte scan then rejects the fake and keeps the chain.
        var lead = Synthetic.AllocatedBlock(PlaBlockMode.Raw, new byte[20], guid: Guid.NewGuid());
        var (body, first, second) = SwallowedChain();
        long shift = lead.Length;
        using var document = PlaDocument.Open(new MemoryStream(Synthetic.Fdb(lead, body)));

        Assert.Equal(32 + lead.Length, document.BlockIndex.ScanStartOffset);
        Assert.Equal([32L, first + shift, second + shift], document.Blocks.Select(b => b.Offset));
    }

    [Theory]
    [InlineData(64)]
    [InlineData(333)]
    [InlineData(1 << 20)]
    public void WindowedScanEqualsNaiveScanWithFakeHeaders(int windowSize)
    {
        int seedsWithRejections = 0;
        for (int seed = 0; seed < 40; seed++)
        {
            byte[] data = RandomContainerWithFakes(new Random(seed));
            var expected = NaiveScanner.Scan(data);
            var scanner = Scanner(data, windowSize);
            var actual = scanner.Scan();
            Assert.True(expected.Count > 0);
            Assert.Equal(Describe(expected), Describe(actual));
            if (scanner.RejectedCount > 0) seedsWithRejections++;
        }
        Assert.True(seedsWithRejections >= 10, $"only {seedsWithRejections} seeds exercised a rejection");
    }

    private static List<string> Describe(List<PlaBlock> blocks) =>
        blocks.Select(b => $"{b.Offset}:{b.Flags:x}:{b.PackedSize}:{b.UnpackedSize}:{b.Mode}:{b.PayloadOffset}").ToList();

    /// <summary>Real blocks, junk, and fake headers whose extent runs from the junk over the real block that follows, ending
    /// before, inside or after it.</summary>
    private static byte[] RandomContainerWithFakes(Random random)
    {
        var parts = new List<byte[]> { Synthetic.Header() };
        int count = random.Next(5, 30);
        for (int i = 0; i < count; i++)
        {
            int junk = random.Next(2) == 0 ? 0 : random.Next(1, 40);
            var bytes = new byte[junk];
            for (int j = 0; j < junk; j++) bytes[j] = random.Next(4) == 0 ? "BLDY"u8[random.Next(4)] : (byte)random.Next(256);
            parts.Add(bytes);

            var real = Synthetic.Block(PlaBlockMode.Raw, Enumerable.Repeat((byte)0x11, random.Next(0, 300)).ToArray(),
                guid: random.Next(2) == 0 ? Synthetic.RandomGuid(random) : null);
            if (random.Next(2) == 0)
            {
                int own = random.Next(0, 50);
                parts.Add(Synthetic.Block(PlaBlockMode.Raw, new byte[own], packed: (ulong)(own + random.Next(1, real.Length + 60))));
            }
            parts.Add(real);
            if (random.Next(3) == 0) parts.Add(new byte[random.Next(0, 16)]);
        }
        return Synthetic.Concat(parts.ToArray());
    }
}
