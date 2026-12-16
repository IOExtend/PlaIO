using System.Buffers.Binary;
using System.Text;
using PlaIO.Model;
using Xunit;

namespace PlaIO.Tests;

public partial class ElementReaderTests
{
    [Theory]
    [InlineData(PlaBlockMode.Raw, false)]
    [InlineData(PlaBlockMode.ZeroMask, false)]
    [InlineData(PlaBlockMode.Lz, false)]
    [InlineData(PlaBlockMode.Raw, true)]
    [InlineData(PlaBlockMode.ZeroMask, true)]
    [InlineData(PlaBlockMode.Lz, true)]
    [InlineData(PlaBlockMode.Raw, true, true)]
    [InlineData(PlaBlockMode.ZeroMask, true, true)]
    [InlineData(PlaBlockMode.Lz, true, true)]
    [InlineData(PlaBlockMode.Raw, true, true, false)]
    [InlineData(PlaBlockMode.Raw, true, true, true)]
    [InlineData(PlaBlockMode.Raw, true, true, true, "nested only")]
    [InlineData(PlaBlockMode.Raw, true, true, true, "nested then asset")]
    [InlineData(PlaBlockMode.Raw, true, true, true, "outer header")]
    [InlineData(PlaBlockMode.Raw, true, true, true, "asset header")]
    [InlineData(PlaBlockMode.Raw, true, true, true, "compressed nested only")]
    [InlineData(PlaBlockMode.Raw, true, true, true, "compressed then asset")]
    [InlineData(PlaBlockMode.Raw, true, true, false, "unknown boundary")]
    [InlineData(PlaBlockMode.Raw, true, true, false, "compressed padding")]
    [InlineData(PlaBlockMode.Raw, true, true, true, "compressed padding")]
    [InlineData(PlaBlockMode.Raw, true, true, false, "padding")]
    [InlineData(PlaBlockMode.Raw, true, true, true, "padding")]
    [InlineData(PlaBlockMode.Raw, true, true, false, "gsm")]
    [InlineData(PlaBlockMode.Raw, true, true, true, "gsm")]
    [InlineData(PlaBlockMode.Raw, true, true, false, "missing tail")]
    public void ReadsValidatedEmbeddedLibraryAssets(PlaBlockMode mode, bool pooled, bool mixedPool = false,
        bool? overCap = null, string? split = null)
    {
        Guid assetClass = new("6faaf82c-c131-4f8b-b1d9-9706144935dd");
        Guid assetId = Guid.NewGuid(), family = Guid.NewGuid(), revision = Guid.NewGuid();
        Guid unknownId = Guid.NewGuid(), invalidId = Guid.NewGuid(), shortId = Guid.NewGuid(), invalidTextId = Guid.NewGuid();
        const ushort assetKind = 19;
        var gsm = new byte[148];
        "WW.\0"u8.CopyTo(gsm);
        "MYSDCASGDAEH"u8.CopyTo(gsm.AsSpan(40));
        if (mode == PlaBlockMode.ZeroMask)
        {
            gsm[43] = (byte)'W';
            gsm.AsSpan(44, 4).Clear();
        }
        BinaryPrimitives.WriteUInt32LittleEndian(gsm.AsSpan(36), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(gsm.AsSpan(52), 128);
        BinaryPrimitives.WriteUInt32LittleEndian(gsm.AsSpan(56), 16);
        Assert.True(family.TryWriteBytes(gsm.AsSpan(72)));
        Assert.True(revision.TryWriteBytes(gsm.AsSpan(88)));
        "TEST"u8.CopyTo(gsm.AsSpan(128));
        BinaryPrimitives.WriteUInt32LittleEndian(gsm.AsSpan(132), 144);
        BinaryPrimitives.WriteUInt32LittleEndian(gsm.AsSpan(136), 4);
        "DATA"u8.CopyTo(gsm.AsSpan(144));
        var badSection = (byte[])gsm.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badSection.AsSpan(136), 5);
        const string name = "Дверь.gsm";
        byte[][] assets =
        [
            Asset(mode, assetId, Text(name), "model/vnd.gs-gdl", gsm),
            Asset(PlaBlockMode.Raw, unknownId, Text("finish.jpg"), "image/jpeg", [1]),
            Asset(PlaBlockMode.Raw, invalidId, Text("bad.gsm"), "model/vnd.gs-gdl", badSection),
            Asset(PlaBlockMode.Raw, shortId, Text("short.gsm"), "model/vnd.gs-gdl", gsm[..100]),
            Asset(PlaBlockMode.Raw, invalidTextId, [1, 0, 1, 0, 0, 0, 0, 0xD8], "model/vnd.gs-gdl", gsm),
        ];
        byte[] classes = ClassTable((assetKind, assetClass));
        byte[][] poolBlocks = mixedPool ? [Synthetic.Block(PlaBlockMode.Raw, [1, 2, 3], ver: 1, kind: 42), .. assets] : assets;
        using var doc = overCap is bool capped ? UnreadablePool(capped) : pooled
            ? Open(classes, Synthetic.QuickLzPool(poolBlocks.SelectMany(block => new[] { block[..1], block[1..^3], block[^3..] })
                .Select(part => ((uint)part.Length, Synthetic.QuickLzFrame(part, part.Length, 0x46))).ToArray()))
            : Open([classes, .. assets]);

        var result = doc.ReadEmbeddedLibraryCatalog();
        if (split == "missing tail")
        {
            Assert.Empty(result.Parts);
            Assert.Equal(Assert.Single(doc.FindCompressedPools()).Offset, Assert.Single(result.UnreadableAssetOffsets));
            return;
        }
        if (split is "nested only" or "compressed nested only" or "unknown boundary")
        {
            Assert.Empty(result.Parts);
            Assert.Empty(result.UnreadableAssetOffsets);
            return;
        }
        var part = Assert.Single(result.Parts);
        Assert.Equal(assetId, part.AssetGuid);
        Assert.Equal(name, part.Name);
        Assert.Equal(family, part.LibraryPartGuid);
        Assert.Equal(revision, part.RevisionGuid);
        Assert.Equal(gsm, part.Data.ToArray());
        if (pooled)
        {
            Assert.DoesNotContain(doc.Blocks, b => b.Kind == assetKind);
            Assert.Equal(Assert.Single(doc.FindCompressedPools()).Offset, Assert.Single(result.UnreadableAssetOffsets));
        }
        else
        {
            Assert.Equal(doc.Blocks.Where(b => b.Guid == invalidId || b.Guid == shortId || b.Guid == invalidTextId).Select(b => b.Offset),
                result.UnreadableAssetOffsets);
        }

        PlaDocument UnreadablePool(bool capped)
        {
            byte[] stored = Synthetic.Concat(poolBlocks[0], poolBlocks[1]);
            int boundary = stored.Length;
            if (split == "asset header") boundary = poolBlocks[0].Length + 11 + 16 + 2;
            if (split is "padding" or "compressed padding") boundary -= 16;
            if (split is "gsm" or "missing tail") boundary -= 64;
            if (split is "nested only" or "nested then asset" or "outer header" or
                "compressed nested only" or "compressed then asset" or "unknown boundary")
            {
                var nested = Asset(mode, Guid.NewGuid(), Text(name), "model/vnd.gs-gdl", gsm);
                var outer = Synthetic.Block(PlaBlockMode.Raw, [1, .. nested], ver: 1, kind: 42,
                    extra: split == "outer header" ? 0u : null);
                boundary = outer.Length - nested.Length;
                if (split == "outer header") boundary -= 5; // Extra field and first payload byte.
                stored = split is "nested only" or "compressed nested only" or "unknown boundary"
                    ? outer : Synthetic.Concat(outer, assets[0]);
            }
            byte[][] chunks = split == "gsm" ? [stored[..boundary], stored[boundary..^3], stored[^3..]]
                : boundary == stored.Length ? [stored] : [stored[..boundary], stored[boundary..]];
            var frames = chunks.Select(bytes => ((uint)bytes.Length, Synthetic.QuickLzFrame(bytes, bytes.Length, 0x46))).ToList();
            if (split is "compressed nested only" or "compressed then asset" or "compressed padding")
            {
                int index = split == "compressed padding" ? 1 : 0;
                byte[] bytes = chunks[index];
                frames[index] = ((uint)bytes.Length, Synthetic.QuickLzFrame(Synthetic.QuickLzLiterals(bytes), bytes.Length, 0x47));
            }
            if (split == "unknown boundary") frames[0] = ((uint)boundary, Synthetic.QuickLzFrame([0], boundary, 0x47));
            if (split == "missing tail") frames[1] = (64, Synthetic.QuickLzFrame([0], 64, 0x47));
            if (!capped) frames.Add((1, Synthetic.QuickLzFrame([0], 1, 0x47)));
            var pool = Synthetic.QuickLzPool(frames.ToArray());
            byte[] data = Synthetic.Fdb(classes, pool);
            if (capped)
            {
                using var limited = PlaDocument.Open(new MemoryStream(data), leaveOpen: false,
                    options: new PlaReaderOptions { MaxDecodedPoolBytes = 1 });
                var catalog = limited.ReadEmbeddedLibraryCatalog();
                Assert.Empty(catalog.Parts);
                if (split is "nested only" or "compressed nested only" or "compressed then asset")
                    Assert.Empty(catalog.UnreadableAssetOffsets);
                else
                    Assert.Equal(Assert.Single(limited.FindCompressedPools()).Offset, Assert.Single(catalog.UnreadableAssetOffsets));
            }
            var options = capped ? new PlaReaderOptions { MaxDecodedPoolBytes = stored.Length - 1 } : PlaReaderOptions.Default;
            var document = PlaDocument.Open(new MemoryStream(data), leaveOpen: false, options: options);
            Assert.False(document.BlockIndex.IsComplete);
            Assert.Throws<InvalidDataException>(Assert.Single(document.FindCompressedPools()).Decode);
            return document;
        }

        byte[] Asset(PlaBlockMode storage, Guid id, byte[] title, string mediaType, byte[] content)
        {
            byte[] archive = new byte[32];
            "MYSGCASG"u8.CopyTo(archive);
            BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(28), (uint)content.Length);
            byte[] fields = Synthetic.Concat([1, 0, 3, 0, 0], title, Text(mediaType), archive, content);
            byte[] record = new byte[39];
            Assert.True(assetClass.TryWriteBytes(record));
            BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(35), (uint)fields.Length);
            byte[] body = Synthetic.Concat(record, fields);
            if (split is "padding" or "compressed padding") body = Synthetic.Concat(body, new byte[16]);
            var packed = storage switch
            {
                PlaBlockMode.Lz => Synthetic.QuickLzFrame(body, body.Length, 0x46),
                PlaBlockMode.ZeroMask => Synthetic.ZeroMask(body),
                _ => body,
            };
            return Synthetic.Block(storage, packed, ver: 1, unpacked: (uint)body.Length, guid: id, kind: assetKind,
                extra: split == "asset header" ? 0u : null);
        }

        static byte[] Text(string value)
        {
            var field = new byte[6 + value.Length * 2];
            BinaryPrimitives.WriteUInt16LittleEndian(field, 1);
            BinaryPrimitives.WriteUInt32LittleEndian(field.AsSpan(2), (uint)value.Length);
            Encoding.Unicode.GetBytes(value, field.AsSpan(6));
            return field;
        }
    }
}
