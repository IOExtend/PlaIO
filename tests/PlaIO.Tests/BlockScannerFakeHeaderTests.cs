using System.Buffers.Binary;
using PlaIO.Internal;
using PlaIO.Model;
using Xunit;

namespace PlaIO.Tests;

/// <summary>Header look-alikes planted inside payloads (issue #4). Every look-alike built here passes the header rules of
/// <see cref="BlockHeaderParser.TryParse"/> (tag, flags marker, size class, size within the file), so only a structural
/// check can reject it. It also carries flag 0x10, which the real blocks built here never set, so a reported look-alike
/// shows up as an unexplained flag.
/// <para>A look-alike is planted in one of two hosts. <see cref="HostKind.ParsedBlock"/> is the payload of a block the
/// scanner accepts: it continues after the payload, and these cases guard that skip. <see cref="HostKind.FreeAllocation"/> is
/// an allocation whose header the scanner does not parse (a free block that keeps stale bytes): there is no accepted header
/// to skip the payload with, the scanner steps through it byte by byte, and rejecting a look-alike takes a check of the
/// candidate itself.</para>
/// <para>The real blocks are allocations as the walk of <see cref="PlaDocument"/> reads them: on 16-byte unit boundaries,
/// with their unit count at +2. The format has no running block number; the u32 at +2 (<see cref="PlaBlock.Id"/>) is that
/// unit count, so a "wrong block index" is a count that does not match the block.</para></summary>
public class BlockScannerFakeHeaderTests
{
    /// <summary>Flag 0x10; its meaning is not documented.</summary>
    private const int UnexplainedFlag = 0x10;

    private const ushort FreeKind = 0xFFDC;

    /// <summary>tag, id, kind, version, flags and a u16 packed size.</summary>
    private const int FakeHeaderLength = 13;

    /// <summary>Header of a host block built by <see cref="Block"/>: the fixed part, the GUID and a u16 packed size.</summary>
    private const int ParsedHostHeaderLength = 11 + 16 + 2;

    /// <summary>The 16 bytes before the content of a free allocation.</summary>
    private const int FreeHostHeaderLength = 16;

    private static readonly Guid HostGuid = new("00112233-4455-6677-8899-aabbccddeeff");

    public enum HostKind
    {
        ParsedBlock,
        FreeAllocation,
    }

    public enum FakePosition
    {
        Start,
        Middle,
        End,
    }

    [Theory]
    [InlineData(64)]
    [InlineData(333)]
    [InlineData(1 << 20)]
    public void ValidSequenceWithoutLookAlikesReportsTheExactBlockList(int windowSize)
    {
        var container = Layout(
            Real(20),
            Block(Synthetic.ZeroMask(new byte[50]), PlaBlockMode.ZeroMask, unpacked: 50, kind: 0x0123),
            Block(new byte[30], PlaBlockMode.Lz, tag: "DY", unpacked: 90, extra: 5),
            Real(300, kind: 0x0150),
            Real(1));

        Assert.Equal(5, container.Expected.Count);
        AssertOnlyRealBlocksAreReported(container, windowSize);
    }

    [Theory]
    [InlineData(HostKind.ParsedBlock, FakePosition.Start)]
    [InlineData(HostKind.ParsedBlock, FakePosition.Middle)]
    [InlineData(HostKind.ParsedBlock, FakePosition.End)]
    [InlineData(HostKind.FreeAllocation, FakePosition.Start)]
    [InlineData(HostKind.FreeAllocation, FakePosition.Middle)]
    [InlineData(HostKind.FreeAllocation, FakePosition.End)]
    public void FullFakeHeaderInsidePayloadIsNotReported(HostKind host, FakePosition position)
    {
        // A whole fake block of 33 bytes whose unit count of 1 cannot hold it. At the end it is the last thing in the payload.
        byte[] fake = Fake(body: 20, id: 1);
        var container = Layout(Real(24), HostWith(host, position, fake), Real(40, kind: 0x0150));

        AssertOnlyRealBlocksAreReported(container);
    }

    [Theory]
    [InlineData(HostKind.ParsedBlock, 2)]
    [InlineData(HostKind.ParsedBlock, 8)]
    [InlineData(HostKind.ParsedBlock, 11)]
    [InlineData(HostKind.ParsedBlock, 12)]
    [InlineData(HostKind.FreeAllocation, 2)]
    [InlineData(HostKind.FreeAllocation, 8)]
    [InlineData(HostKind.FreeAllocation, 11)]
    [InlineData(HostKind.FreeAllocation, 12)]
    public void TruncatedFakeHeaderAtPayloadEndIsNotReported(HostKind host, int keep)
    {
        // The payload ends after the first `keep` bytes of a 13-byte fake header. The zero padding of the allocation follows.
        // With 11 or 12 bytes kept the padding supplies the rest of the u16 size, so the size is 0 and the padding completes a
        // header whose unit count is 0.
        byte[] prefix = FakeHeader(declared: 0, id: 0)[..keep];
        var container = Layout(Real(24), HostEndingWith(host, prefix, padding: FakeHeaderLength - keep, isLookAlike: keep >= 11), Real(40, kind: 0x0150));

        AssertOnlyRealBlocksAreReported(container);
    }

    [Theory]
    [InlineData(HostKind.ParsedBlock)]
    [InlineData(HostKind.FreeAllocation)]
    public void TruncatedFakeHeaderCompletedByTheNextBlockIsNotReported(HostKind host)
    {
        // The payload ends right after the 11 fixed header bytes, with no padding. The tag "BL" of the next block reads as the
        // u16 size 19522, which matches the size class and reaches into the last block, so the next block would be swallowed.
        byte[] prefix = FakeHeader(declared: 19522, id: 1)[..11];
        var container = Layout(
            Real(24),
            HostEndingWith(host, prefix, padding: 0, isLookAlike: true),
            Real(40, kind: 0x0150),
            Real(24_000, kind: 0x0151));

        AssertOnlyRealBlocksAreReported(container);
    }

    [Theory]
    [InlineData(2, 64)]
    [InlineData(11, 64)]
    [InlineData(12, 64)]
    [InlineData(2, 1 << 20)]
    [InlineData(11, 1 << 20)]
    [InlineData(12, 1 << 20)]
    public void TruncatedFakeHeaderAtEndOfFileIsNotReported(int keep, int windowSize)
    {
        // The last payload ends with the first `keep` bytes of a fake header and the file ends there: nothing can complete it.
        byte[] prefix = FakeHeader(declared: 16, id: 1)[..keep];
        var container = Layout(Real(24), HostEndingWith(HostKind.ParsedBlock, prefix, padding: 0, isLookAlike: false));

        AssertOnlyRealBlocksAreReported(container, windowSize);
    }

    [Theory]
    [InlineData(HostKind.ParsedBlock, 5)]
    [InlineData(HostKind.ParsedBlock, 40)]
    [InlineData(HostKind.FreeAllocation, 5)]
    [InlineData(HostKind.FreeAllocation, 40)]
    public void FakeHeaderWithPlausibleLengthDoesNotHideTheNextBlock(HostKind host, int reach)
    {
        // The fake starts on a unit boundary and its unit count matches its own length, so it passes for an allocation. That
        // length ends `reach` bytes inside the next real block: 5 is inside its header, 40 inside its payload. Accepting the
        // fake would continue the scan in the middle of that block and lose it.
        var before = Real(24);
        var next = Real(60, kind: 0x0150);
        const int size = 64;
        int start = (FdbFormat.UnitSize - HostHeaderLength(host) % FdbFormat.UnitSize) % FdbFormat.UnitSize;
        long hostOffset = FdbFormat.FirstBlockOffset + before.Bytes.Length;
        long fakeOffset = hostOffset + HostHeaderLength(host) + start;
        long nextOffset = hostOffset + Host(host, Filler(size, 0x22)).Bytes.Length;
        long declared = nextOffset + reach - (fakeOffset + FakeHeaderLength);
        uint units = (uint)((FakeHeaderLength + declared + FdbFormat.UnitSize - 1) / FdbFormat.UnitSize);
        var (content, at) = Planted(size, (start, FakeHeader((ulong)declared, units)));
        var container = Layout(before, Host(host, content, at), next, Real(30, tag: "DY"));

        AssertOnlyRealBlocksAreReported(container);
    }

    [Theory]
    [InlineData(HostKind.ParsedBlock, 0u)]
    [InlineData(HostKind.ParsedBlock, 1u)]
    [InlineData(HostKind.ParsedBlock, uint.MaxValue)]
    [InlineData(HostKind.FreeAllocation, 0u)]
    [InlineData(HostKind.FreeAllocation, 1u)]
    [InlineData(HostKind.FreeAllocation, uint.MaxValue)]
    public void FakeHeaderWithWrongBlockIndexIsNotReported(HostKind host, uint id)
    {
        // 0 is no allocation, 1 is too small for the 33 bytes of the fake, and uint.MaxValue units reach far past the end of the
        // file. The rest of the fake is the same as in FullFakeHeaderInsidePayloadIsNotReported.
        var container = Layout(Real(24), HostWith(host, FakePosition.Middle, Fake(body: 20, id: id)), Real(40, kind: 0x0150));

        AssertOnlyRealBlocksAreReported(container);
    }

    [Theory]
    [InlineData(HostKind.ParsedBlock, 64)]
    [InlineData(HostKind.ParsedBlock, 333)]
    [InlineData(HostKind.ParsedBlock, 1 << 20)]
    [InlineData(HostKind.FreeAllocation, 64)]
    [InlineData(HostKind.FreeAllocation, 333)]
    [InlineData(HostKind.FreeAllocation, 1 << 20)]
    public void LookAlikesInSeveralConsecutiveBlocksAreNotReported(HostKind host, int windowSize)
    {
        var (first, firstAt) = Planted(100, (0, Fake(body: 20, id: 1)));
        var (second, secondAt) = Planted(100, (40, Fake(body: 8, id: 0, tag: "DY", ver: 0)));
        // A header whose size reaches over the blocks that follow.
        var (third, thirdAt) = Planted(100, (100 - FakeHeaderLength, FakeHeader(declared: 300, id: uint.MaxValue)));
        // A truncated header at the end; no look-alike is required of it because the padding that follows decides.
        var (fourth, _) = Planted(100, (100 - 12, FakeHeader(declared: 0, id: 0)[..12]));
        var (fifth, fifthAt) = Planted(120, (0, Fake(body: 12, id: 1)), (60, FakeHeader(declared: 40, id: 2, tag: "DY")));

        var parts = new List<Part> { Real(16) };
        foreach (var (content, at) in new[] { (first, firstAt), (second, secondAt), (third, thirdAt), (fourth, Array.Empty<int>()), (fifth, fifthAt) })
        {
            parts.Add(Host(host, content, at));
            // Free allocations are not blocks, so a real block between them keeps the expected list from being empty.
            if (host == HostKind.FreeAllocation) parts.Add(Real(16, kind: 0x0150));
        }
        parts.Add(Real(16));

        AssertOnlyRealBlocksAreReported(Layout(parts.ToArray()), windowSize);
    }

    // The scan and the document must report the same real blocks; the document must also read the file without a stop of the
    // allocation walk, since a stop is the unexplained warning of the block index.
    private static void AssertOnlyRealBlocksAreReported(Container container, int windowSize = 1 << 20)
    {
        // A look-alike that the header rules refuse proves nothing.
        foreach (long at in container.LookAlikes)
        {
            Assert.True(BlockHeaderParser.TryParse(container.Data.AsSpan((int)at), at, container.Data.Length, out _),
                $"the planted look-alike at {at} is not accepted by the header rules");
        }

        var scanned = Scan(container.Data, windowSize);
        Assert.Equal(container.Expected, scanned.Select(Describe));
        Assert.All(scanned, block => Assert.True((block.Flags & UnexplainedFlag) == 0, $"the block at {block.Offset} carries flag 0x10"));

        using var document = PlaDocument.Open(new MemoryStream(container.Data));
        Assert.Equal(container.Expected, document.Blocks.Select(Describe));
        Assert.All(document.Blocks, block => Assert.True((block.Flags & UnexplainedFlag) == 0, $"the block at {block.Offset} carries flag 0x10"));
        Assert.True(document.BlockIndex.IsComplete, document.BlockIndex.WalkStopReason);
        Assert.Null(document.BlockIndex.WalkStopReason);
        Assert.Equal(container.FreeAllocations, document.BlockIndex.UnparsedAllocations);
        Assert.Equal(0, document.BlockIndex.GapUnits);
    }

    private static List<PlaBlock> Scan(byte[] data, int windowSize) =>
        new BlockScanner(new MemoryStream(data), data.Length, windowSize).Scan();

    private static string Describe(PlaBlock b) => $"{b.Offset}:{b.Tag}:{b.Mode}:{b.Kind:x}:{b.Id}:{b.PackedSize}:{b.UnpackedSize}";

    /// <summary>One piece of the container, in file order. <paramref name="Expected"/> describes the block the piece is,
    /// without its offset, or is null when the piece is no block. <paramref name="LookAlikes"/> are offsets in the piece of
    /// fake headers that the header rules accept.</summary>
    private sealed record Part(byte[] Bytes, string? Expected = null, bool IsFree = false, int[]? LookAlikes = null);

    private sealed record Container(byte[] Data, List<string> Expected, int FreeAllocations, List<long> LookAlikes);

    private static Container Layout(params Part[] parts)
    {
        var expected = new List<string>();
        var lookAlikes = new List<long>();
        long offset = FdbFormat.FirstBlockOffset;
        foreach (var part in parts)
        {
            if (part.Expected is not null) expected.Add($"{offset}:{part.Expected}");
            foreach (int at in part.LookAlikes ?? []) lookAlikes.Add(offset + at);
            offset += part.Bytes.Length;
        }
        return new Container(Synthetic.Fdb(parts.Select(p => p.Bytes).ToArray()), expected, parts.Count(p => p.IsFree), lookAlikes);
    }

    private static byte[] Filler(int length, byte value) => Enumerable.Repeat(value, length).ToArray();

    /// <summary>A real block laid out as an allocation, with the description of what a scan must report for it.</summary>
    private static Part Block(byte[] payload, PlaBlockMode mode = PlaBlockMode.Raw, string tag = "BL", ushort kind = 0xFDEA,
        uint? unpacked = null, uint? extra = null)
    {
        byte[] bytes = Synthetic.AllocatedBlock(mode, payload, kind: kind, guid: HostGuid, unpacked: unpacked, extra: extra, tag: tag);
        long unpackedSize = mode == PlaBlockMode.Raw ? payload.Length : unpacked ?? (uint)payload.Length;
        return new Part(bytes, $"{tag}:{mode}:{kind:x}:{bytes.Length / FdbFormat.UnitSize}:{payload.Length}:{unpackedSize}");
    }

    private static Part Real(int size, string tag = "BL", ushort kind = 0xFDEA) =>
        Block(Filler(size, 0x11), tag: tag, kind: kind);

    /// <summary>An allocation of the layout of a free block: a header the scanner does not parse (no flags marker), then the
    /// bytes it keeps.</summary>
    private static Part Free(byte[] content)
    {
        byte[] head = new byte[FreeHostHeaderLength];
        "BL"u8.CopyTo(head);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(6), FreeKind);
        head[8] = 1;
        return new Part(Synthetic.Allocate(Synthetic.Concat(head, content)), IsFree: true);
    }

    private static int HostHeaderLength(HostKind host) => host == HostKind.ParsedBlock ? ParsedHostHeaderLength : FreeHostHeaderLength;

    /// <summary>The host of <paramref name="content"/>; <paramref name="lookAlikesAt"/> are offsets in the content.</summary>
    private static Part Host(HostKind host, byte[] content, params int[] lookAlikesAt)
    {
        var part = host == HostKind.ParsedBlock ? Block(content) : Free(content);
        return part with { LookAlikes = lookAlikesAt.Select(at => HostHeaderLength(host) + at).ToArray() };
    }

    /// <summary>A host whose payload is filler with <paramref name="fake"/> at <paramref name="position"/>.</summary>
    private static Part HostWith(HostKind host, FakePosition position, byte[] fake, int size = 100)
    {
        int at = position switch
        {
            FakePosition.Start => 0,
            FakePosition.Middle => (size - fake.Length) / 2,
            _ => size - fake.Length,
        };
        var (content, lookAlikesAt) = Planted(size, (at, fake));
        return Host(host, content, lookAlikesAt);
    }

    /// <summary>A host whose content ends with <paramref name="tail"/>, followed by exactly <paramref name="padding"/> zero
    /// bytes of allocation padding. The filler in front makes the allocation a whole number of units.</summary>
    private static Part HostEndingWith(HostKind host, byte[] tail, int padding, bool isLookAlike)
    {
        int filler = 24;
        while ((HostHeaderLength(host) + filler + tail.Length + padding) % FdbFormat.UnitSize != 0) filler++;
        return Host(host, Synthetic.Concat(Filler(filler, 0x22), tail), isLookAlike ? [filler] : []);
    }

    /// <summary>Filler content of <paramref name="size"/> bytes with each fake copied to its offset.</summary>
    private static (byte[] Content, int[] At) Planted(int size, params (int At, byte[] Fake)[] fakes)
    {
        byte[] content = Filler(size, 0x22);
        foreach (var (at, fake) in fakes) fake.CopyTo(content, at);
        return (content, fakes.Select(f => f.At).ToArray());
    }

    /// <summary>A header the header rules accept, with flag 0x10 set and the packed size <paramref name="declared"/>. The
    /// u32 at +2 is <paramref name="id"/>.</summary>
    private static byte[] FakeHeader(ulong declared, uint id, string tag = "BL", byte ver = 1) =>
        Synthetic.Block(PlaBlockMode.Raw, [], tag: tag, ver: ver, id: id, packed: declared,
            flagsOverride: (ushort)(0x8080 | UnexplainedFlag | SizeClass.Of(declared)));

    /// <summary>A fake header followed by <paramref name="body"/> payload bytes.</summary>
    private static byte[] Fake(int body, uint id, string tag = "BL", byte ver = 1) =>
        Synthetic.Concat(FakeHeader((ulong)body, id, tag, ver), Filler(body, 0x33));
}
