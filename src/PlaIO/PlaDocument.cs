using PlaIO.Internal;
using PlaIO.Model;

namespace PlaIO;

/// <summary>An open FDB container (.pla or .pln): the header, the block index and payload decoding for modes 0, 1 and 2.
/// The file is never loaded whole; payloads are read on request. Not thread-safe.</summary>
public sealed class PlaDocument : IDisposable
{
    private static readonly Comparer<PlaBlock> ByOffset = Comparer<PlaBlock>.Create((a, b) => a.Offset.CompareTo(b.Offset));

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly List<PlaBlock> _blocks;
    private readonly PlaReaderOptions _options;
    private IReadOnlyList<CompressedPool>? _pools;
    private bool _disposed;

    private readonly IReadOnlyList<PoolRange>? _walkedSections;

    private PlaDocument(Stream stream, bool leaveOpen, long length, FdbHeader header, List<PlaBlock> blocks,
        PlaBlockIndexInfo blockIndex, IReadOnlyList<PoolRange>? walkedSections, PlaReaderOptions options)
    {
        _stream = stream;
        _leaveOpen = leaveOpen;
        Length = length;
        Header = header;
        _blocks = blocks;
        Blocks = blocks.AsReadOnly();
        BlockIndex = blockIndex;
        _walkedSections = walkedSections;
        _options = options;
    }

    /// <summary>Length of the file in bytes.</summary>
    public long Length { get; }

    /// <summary>The container header.</summary>
    public FdbHeader Header { get; }

    /// <summary>The block index, in file order, built once by <see cref="Open(Stream, bool, PlaReaderOptions)"/>. No on-disk block map is
    /// known, so the index is found by walking the container's 16-byte allocation units from offset 32: a block's u32 at +2
    /// is its length in units, so the walk steps from block to block, over compressed sections and over gap units, and never
    /// looks inside an allocation. Blocks inside compressed sections are not listed (see <see cref="FindCompressedPools"/>),
    /// and allocations whose header this reader does not parse are stepped over. Where the bytes do not follow this layout,
    /// the rest of the index comes from the byte scan (one byte at a time, skipping accepted payloads), which can take a byte
    /// run for a block header; <see cref="BlockIndex"/> reports whether and from where that happened. In files indexed by the
    /// byte scan alone a small share of mode 1 blocks did not decode to its declared size.</summary>
    public IReadOnlyList<PlaBlock> Blocks { get; }

    /// <summary>How <see cref="Blocks"/> was built: whether the allocation walk covered the whole file and, if not, where
    /// the byte scan took over and why.</summary>
    public PlaBlockIndexInfo BlockIndex { get; }

    /// <summary>Opens the file at <paramref name="path"/> for reading.</summary>
    /// <exception cref="InvalidDataException">The file is not an FDB container or is cut short.</exception>
    public static PlaDocument Open(string path)
        => Open(path, options: null);

    /// <summary>Opens the file at <paramref name="path"/> for reading with explicit reader options.</summary>
    /// <exception cref="InvalidDataException">The file is not an FDB container or is cut short.</exception>
    public static PlaDocument Open(string path, PlaReaderOptions? options)
    {
        ArgumentNullException.ThrowIfNull(path);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.RandomAccess);
        try
        {
            return Open(stream, leaveOpen: false, options);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Opens a container from a readable, seekable stream. The document owns the stream unless
    /// <paramref name="leaveOpen"/> is true; when this method throws, the stream stays with the caller.</summary>
    /// <exception cref="ArgumentException">The stream cannot read or seek.</exception>
    /// <exception cref="InvalidDataException">The data is not an FDB container or is cut short.</exception>
    public static PlaDocument Open(Stream stream, bool leaveOpen = false)
        => Open(stream, leaveOpen, options: null);

    /// <summary>Opens a container from a readable, seekable stream with explicit reader options. The document owns
    /// the stream unless <paramref name="leaveOpen"/> is true; when this method throws, the stream stays with the
    /// caller.</summary>
    /// <exception cref="ArgumentException">The stream cannot read or seek.</exception>
    /// <exception cref="InvalidDataException">The data is not an FDB container or is cut short.</exception>
    public static PlaDocument Open(Stream stream, bool leaveOpen, PlaReaderOptions? options)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanSeek)
            throw new ArgumentException("The stream must be readable and seekable.", nameof(stream));
        options ??= PlaReaderOptions.Default;

        long length = stream.Length;
        if (length < FdbFormat.FirstBlockOffset)
            throw new InvalidDataException($"File is {length} bytes; an FDB container header needs at least {FdbFormat.FirstBlockOffset}.");
        var raw = new byte[Math.Min(FdbHeader.Size, length)];
        StreamReads.ReadExactlyAt(stream, 0, raw, "the FDB container header");
        var kind = PlaFile.DetectKind(raw);
        if (kind != PlaFileKind.Fdb)
            throw new InvalidDataException($"Not an FDB container (detected kind: {kind}).");

        var (blocks, index, sections) = BuildIndex(stream, length);
        return new PlaDocument(stream, leaveOpen, length, new FdbHeader(raw), blocks, index, sections, options);
    }

    /// <summary>Walks the allocation units; where the walk stops, scans bytes from the end of its last accepted allocation
    /// or section. The walked sections are returned only when the walk covered the whole file.</summary>
    private static (List<PlaBlock> Blocks, PlaBlockIndexInfo Index, IReadOnlyList<PoolRange>? Sections) BuildIndex(Stream stream, long length)
    {
        var walk = new AllocationWalker(stream, length).Walk();
        var blocks = walk.Blocks;
        long? scanStart = null;
        if (walk.StopReason is not null)
        {
            scanStart = walk.ResumeOffset;
            var scanned = new BlockScanner(stream, length).Scan(walk.ResumeOffset);
            if (blocks.Count + scanned.Count > FdbFormat.MaxBlocks)
                throw new InvalidDataException($"More than {FdbFormat.MaxBlocks} blocks; reader limit reached.");
            blocks.AddRange(scanned);
        }
        var index = new PlaBlockIndexInfo(scanStart, walk.StopReason, walk.Sections.Count, walk.GapUnits, walk.UnparsedAllocations);
        return (blocks, index, scanStart is null ? walk.Sections.AsReadOnly() : null);
    }

    /// <summary>The decoded payload of a block of this document.</summary>
    /// <remarks>Reading a mode 2 (<see cref="PlaBlockMode.Lz"/>) block decodes every block of the file in order into
    /// one global window first, because a mode 2 token stream may reference the output of any preceding block; the cost
    /// of the call therefore grows with the size of the file. A preceding block that does not decode to its declared
    /// size (a false entry of the scan) is skipped.</remarks>
    /// <exception cref="InvalidDataException">A payload does not decode to its declared size, or the file is cut
    /// short.</exception>
    /// <exception cref="ArgumentException">The block is not one of the <see cref="Blocks"/> of this document.</exception>
    public byte[] ReadPayload(PlaBlock block) => ReadPayload(block, out _);

    internal bool PayloadStartsWithClass(PlaBlock block, Guid expectedClass)
    {
        Span<byte> prefix = stackalloc byte[16];
        if (block.UnpackedSize < prefix.Length) return false;
        if (block.Mode == PlaBlockMode.Raw)
        {
            StreamReads.ReadExactlyAt(_stream, block.PayloadOffset, prefix, "a block class GUID");
        }
        else if (block.Mode == PlaBlockMode.ZeroMask)
        {
            Span<byte> packed = stackalloc byte[18];
            packed = packed[..(int)Math.Min(block.PackedSize, packed.Length)];
            StreamReads.ReadExactlyAt(_stream, block.PayloadOffset, packed, "a packed block class GUID");
            PayloadDecoder.DecodeZeroMask(packed, prefix, out int written, out _);
            if (written != prefix.Length) return false;
        }
        else return false;

        return new Guid(prefix) == expectedClass;
    }

    internal byte[]? ReadStandalonePayload(PlaBlock block)
    {
        if (block.PackedSize < QuickLzLevelOne.ShortFrameHeaderSize || block.PackedSize > Array.MaxLength) return null;
        Span<byte> header = stackalloc byte[(int)Math.Min(block.PackedSize, QuickLzLevelOne.LongFrameHeaderSize)];
        StreamReads.ReadExactlyAt(_stream, block.PayloadOffset, header, "a standalone QuickLZ frame header");
        if (!QuickLzLevelOne.TryReadFrameHeader(header, block.PackedSize, (int)block.UnpackedSize, out _)) return null;

        var packed = new byte[block.PackedSize];
        header.CopyTo(packed);
        StreamReads.ReadExactlyAt(_stream, block.PayloadOffset + header.Length, packed.AsSpan(header.Length),
            $"the payload of the block at 0x{block.Offset:x}");
        return QuickLzLevelOne.ReadFrames(packed, (int)block.UnpackedSize);
    }

    internal byte[] ReadPayload(PlaBlock block, out int consumed)
    {
        ArgumentNullException.ThrowIfNull(block);
        ObjectDisposedException.ThrowIf(_disposed, this);
        // The index is in file order with distinct offsets, so a binary search finds the one block that may match.
        int index = _blocks.BinarySearch(block, ByOffset);
        if (index < 0 || !ReferenceEquals(_blocks[index], block))
            throw new ArgumentException($"The block at 0x{block.Offset:x} is not in the block index of this document.", nameof(block));

        return DecodePayload(block, out consumed);
    }

    internal PlaBlock? ReadDirectoryBlock(long origin, ObjectDirectoryRecord record)
    {
        if (origin < 0 || origin > Length || record.Position > (ulong)(Length - origin) / 16) return null;
        long offset = origin + (long)record.Position * 16;
        long length = (long)record.Count * 16;
        if (length < 11 || length > Length - offset) return null;

        Span<byte> header = stackalloc byte[43];
        header = header[..(int)Math.Min(header.Length, length)];
        StreamReads.ReadExactlyAt(_stream, offset, header, $"a directory block header at 0x{offset:x}");
        return BlockHeaderParser.TryParse(header, offset, offset + length, out var block) &&
            block.Tag == "BL" && block.Version == 1 && block.Guid == record.ObjectId && block.Kind == record.ClassNumber
            ? block : null;
    }

    internal byte[]? ReadDirectoryPayload(PlaBlock block) =>
        block.Mode == PlaBlockMode.Lz ? ReadStandalonePayload(block) : DecodePayload(block, out _);

    private byte[] DecodePayload(PlaBlock block, out int consumed)
    {
        switch (block.Mode)
        {
            case PlaBlockMode.Raw:
                {
                    // The index accepts raw payloads of at most 2^28 bytes, so the size fits an array.
                    var payload = new byte[block.PackedSize];
                    StreamReads.ReadExactlyAt(_stream, block.PayloadOffset, payload, $"the payload of the block at 0x{block.Offset:x}");
                    consumed = payload.Length;
                    return payload;
                }
            case PlaBlockMode.ZeroMask:
                {
                    // A mask byte yields at most 8 bytes, so a larger declared size cannot decode; reject it before allocating.
                    if ((block.UnpackedSize + 7) / 8 > block.PackedSize)
                        throw new InvalidDataException($"Mode-1 block at 0x{block.Offset:x} declares {block.UnpackedSize} unpacked bytes from {block.PackedSize} packed bytes; a mask byte yields at most 8.");
                    long needed = Math.Min(block.PackedSize, block.UnpackedSize + (block.UnpackedSize + 7) / 8);
                    var source = new byte[needed];
                    StreamReads.ReadExactlyAt(_stream, block.PayloadOffset, source, $"the payload of the block at 0x{block.Offset:x}");
                    var payload = new byte[block.UnpackedSize];
                    try
                    {
                        consumed = PayloadDecoder.DecodeZeroMask(source, payload);
                    }
                    catch (InvalidDataException e)
                    {
                        throw new InvalidDataException($"Block at 0x{block.Offset:x}: {e.Message}", e);
                    }
                    return payload;
                }
            case PlaBlockMode.Lz:
                {
                    // The mode-2 token stream references the decompressed output of all preceding blocks, so the whole
                    // file is decoded from the start and the requested block's output is returned. The cost of a call
                    // therefore grows with the size of the file. A preceding block that does not decode is a scanner
                    // false positive and not part of the real stream, so it is skipped.
                    var window = GlobalStreamDecoder.DecodePrefix(this, block, _options.MaxGlobalStreamBytes);
                    // The cap is a property of the whole window and the requested block is part of it, so the check runs
                    // before the block's buffer is allocated.
                    if (window.Count + block.UnpackedSize > _options.MaxGlobalStreamBytes)
                        throw new InvalidDataException($"The decoded global stream would grow past {_options.MaxGlobalStreamBytes} bytes (the reader's cap) at the block at 0x{block.Offset:x}.");
                    return ReadLzPayload(block, window, out _, out consumed);
                }
            default:
                throw new NotSupportedException($"Block at 0x{block.Offset:x} uses an unknown payload mode {block.Mode}.");
        }
    }

    /// <summary>Decodes the whole file once into the global stream: the raw payloads, the full zero-mask decodes and the
    /// mode-2 outputs, in block order. If any indexed block fails to decode, the stream rejects reads that reach
    /// the resulting unreliable range. The stream holds the decoded bytes in memory independently of the document's
    /// lifetime. Object directory records address the stream by position and count.</summary>
    public PlaStream OpenStream()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var window = GlobalStreamDecoder.DecodeAll(this, _options.MaxGlobalStreamBytes, out var skipped);
        return new PlaStream(window, skipped);
    }

    /// <summary>Reads the packed payload of a mode-2 block and decodes it against <paramref name="window"/>, the decoded
    /// output of every preceding block, which the token stream's back-references reach into. Returns the declared
    /// unpacked buffer — the produced bytes at its head and a zero tail when the stream produces less than declared (the
    /// writer reserved a buffer larger than its output); <paramref name="produced"/> receives the produced count and
    /// <paramref name="consumed"/> the body bytes the stream consumed.</summary>
    /// <exception cref="InvalidDataException">The token stream does not decode.</exception>
    internal byte[] ReadLzPayload(PlaBlock block, List<byte> window, out int produced, out int consumed)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var payload = new byte[block.PackedSize];
        StreamReads.ReadExactlyAt(_stream, block.PayloadOffset, payload, $"the payload of the block at 0x{block.Offset:x}");
        // Mode 2 (LZ): the token stream produces the declared unpacked size (some blocks declare a buffer
        // larger than the stream produces — the tail of the buffer stays zero) and may reference the window;
        // the body tail after the output is complete is writer slack.
        var output = new byte[block.UnpackedSize];
        try
        {
            consumed = LzPayloadDecoder.Decode(payload, output, window, block.Offset, out produced);
        }
        catch (InvalidDataException e)
        {
            throw new InvalidDataException($"Block at 0x{block.Offset:x}: {e.Message}", e);
        }
        return output;
    }

    /// <summary>Searches every raw block large enough for 64 records for an object directory (at most one per block).
    /// Computed on each call; reads the raw blocks one at a time. Mode-1 payloads are not searched.</summary>
    /// <remarks>The work grows with the total size of the raw blocks: each block gets a linear pre-check at all 30 record
    /// alignments, and each alignment that passes costs one sort of its records; a block needs about 1.5 times its size in
    /// memory while it is searched.</remarks>
    public IReadOnlyList<ObjectDirectory> FindDirectories()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var found = new List<ObjectDirectory>();
        foreach (var block in Blocks)
        {
            if (block.Mode != PlaBlockMode.Raw || block.PackedSize < DirectoryFinder.MinRecords * DirectoryFinder.RecordSize) continue;
            if (DirectoryFinder.FindInPayload(ReadPayload(block), block) is { } directory) found.Add(directory);
        }
        return found.AsReadOnly();
    }

    /// <summary>Whether the block index contains an object class table, before checking its contents.</summary>
    public bool HasObjectClassTable => ElementReader.HasClassTable(this);

    /// <summary>Reads the file's object class numbers and GUIDs, with names for recognized classes.</summary>
    /// <exception cref="InvalidDataException">A supported class table is missing, malformed or ambiguous.</exception>
    public IReadOnlyList<PlaObjectClass> ReadObjectClasses()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return ElementReader.ReadClasses(this);
    }

    /// <summary>Reads supported embedded GSM library parts and reports unreadable asset blocks.</summary>
    /// <remarks>The catalog reads archived data directly. The GSM revision may differ from the revision in a placed
    /// element's library reference. The method does not load linked libraries or execute GSM scripts.</remarks>
    /// <exception cref="InvalidDataException">The object class table is unusable.</exception>
    public PlaEmbeddedLibraryCatalog ReadEmbeddedLibraryCatalog()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return EmbeddedLibraryReader.Read(this, ReadObjectClasses());
    }

    /// <summary>Reads recognized model elements and the basic parameters available in their saved records.</summary>
    /// <remarks>See the element reader documentation for supported types and parameters.</remarks>
    /// <exception cref="InvalidDataException">The class table is unusable, an element has conflicting types,
    /// a recognized element or grid list is truncated, a recognized classification catalog or property record is invalid,
    /// or a compressed pool cannot be decoded.</exception>
    public IReadOnlyList<PlaElement> ReadElements() => ElementReader.Read(this, ReadObjectClasses());

    /// <summary>Reads the saved project stories in ascending story index order.</summary>
    /// <remarks>Returns an empty list if there is no supported story table.</remarks>
    /// <exception cref="InvalidDataException">The object class table or a recognized story table is invalid.</exception>
    public IReadOnlyList<PlaStory> ReadStories() => ElementReader.ReadStoryCatalog(this, ReadObjectClasses());

    /// <summary>Reads supported straight and circular grid axes in GUID order.</summary>
    /// <remarks>Returns the full reference geometry from verified model placements, including axes drawn in segments or hidden on the floor plan.</remarks>
    /// <exception cref="InvalidDataException">The class table, grid store or a recognized story table is invalid,
    /// or a pool cannot be decoded.</exception>
    public IReadOnlyList<PlaGridAxis> ReadGridAxes() => ElementReader.ReadGridAxes(this, ReadObjectClasses());

    /// <summary>Reads the identifiable saved project layers in ascending layer index order.</summary>
    /// <exception cref="InvalidDataException">The object class table is invalid or layer records conflict.</exception>
    public IReadOnlyList<PlaLayer> ReadLayers() => ElementReader.ReadLayerCatalog(this, ReadObjectClasses());

    /// <summary>Reads saved building material and composite attributes in ascending project-local index order.</summary>
    /// <exception cref="InvalidDataException">The object class table is invalid or material attribute records conflict.</exception>
    public PlaMaterialCatalog ReadMaterialCatalog() => ElementReader.ReadMaterialCatalog(this, ReadObjectClasses());

    /// <summary>Reads the material catalog and identifies composite records whose definitions could not be decoded.</summary>
    /// <param name="rejectedComposites">Distinct project-local index and GUID pairs, sorted by index then GUID, of encountered composite records
    /// whose class, name and positive index were recognized, but whose complete definition was unreadable, whose GUID
    /// names a different catalog entry or whose definition differs from the listed composite with that GUID. A composite
    /// found only through the file directory, whose GUID is already listed and whose payload cannot be decoded, is
    /// reported with index 0. Either identifier may also appear in the readable catalog. Decoded records without a
    /// recognized class, name and positive index are not reported.</param>
    /// <returns>The same readable catalog as <see cref="ReadMaterialCatalog()"/>.</returns>
    /// <exception cref="InvalidDataException">The object class table is invalid or material attribute records conflict.</exception>
    public PlaMaterialCatalog ReadMaterialCatalog(out IReadOnlyList<(int Index, Guid Guid)> rejectedComposites)
    {
        var rejected = new HashSet<(int Index, Guid Guid)>();
        var catalog = ElementReader.ReadMaterialCatalog(this, ReadObjectClasses(), rejected);
        rejectedComposites = rejected.Count == 0 ? [] : Array.AsReadOnly(rejected.Order().ToArray());
        return catalog;
    }


    /// <summary>Reads the saved complex profile definitions in ascending project-local index order.</summary>
    /// <exception cref="InvalidDataException">The class table is invalid or profile attribute records conflict.</exception>
    public IReadOnlyList<PlaProfileAttribute> ReadProfileCatalog() => ElementReader.ReadProfileCatalog(this, ReadObjectClasses());

    /// <summary>Reads saved classification systems in GUID order and their items in depth-first order.</summary>
    /// <remarks>Returns an empty list if the file has no supported classification catalog.</remarks>
    /// <exception cref="InvalidDataException">The class table, a recognized classification record or its tree is invalid.</exception>
    public IReadOnlyList<PlaClassificationSystem> ReadClassificationSystems()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return ClassificationSystemCache ??= ElementReader.ReadClassificationCatalog(this, ReadObjectClasses()).Systems;
    }

    /// <summary>Systems already validated while reading elements, so a later catalog read does not decode them again.</summary>
    internal IReadOnlyList<PlaClassificationSystem>? ClassificationSystemCache { get; set; }

    /// <summary>Reads saved user-defined property groups and definitions in GUID order.</summary>
    /// <remarks>Includes definitions that are unused by the recognized model elements.</remarks>
    /// <exception cref="InvalidDataException">The class table, a recognized property record or its group link is invalid.</exception>
    public PlaPropertyCatalog ReadPropertyCatalog() => ElementReader.ReadPropertyCatalog(this, ReadObjectClasses());

    /// <summary>Reads the saved layout book, its layouts and placed drawing entries in navigator order.</summary>
    /// <returns>The layout book, or null if the file has no supported layout book.</returns>
    /// <exception cref="InvalidDataException">A recognized layout record or navigator link is invalid.</exception>
    public PlaLayoutBook? ReadLayoutBook() => ElementReader.ReadLayoutBook(this, ReadObjectClasses());

    /// <summary>Finds compressed pools whose marker and frame headers parse. When the allocation walk covered the whole file
    /// (<see cref="PlaBlockIndexInfo.IsComplete"/>), these are the compressed sections it stepped over; otherwise the first
    /// call searches the file outside indexed block payloads. Later calls return the cached list, so the pool objects stay
    /// identical.</summary>
    public IReadOnlyList<CompressedPool> FindCompressedPools()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_pools is null)
            _pools = (_walkedSections ?? PoolReader.Find(_stream, Length, Blocks))
                .Select((range, index) => new CompressedPool(this, range, index)).ToList().AsReadOnly();
        return _pools;
    }

    internal byte[] DecodePool(long offset)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return PoolReader.Decode(_stream, Length, offset, _options.MaxDecodedPoolBytes);
    }

    internal void ReadStoredPoolBlocks(CompressedPool pool, Func<PlaBlock, bool> select, Action<PlaBlock, byte[]> visit) =>
        PoolReader.ReadStoredBlocks(_stream, Length, pool, _options.MaxDecodedPoolBytes, select, visit);

    internal long MaxDecodedPoolBytes => _options.MaxDecodedPoolBytes;

    internal byte[] ReadPoolPrefix(long offset, int size) =>
        PoolReader.ReadPrefix(_stream, Length, offset, size, _options.MaxDecodedPoolBytes);

    /// <summary>The window that <see cref="Model.PoolSubgroup"/> decoding builds while the pools are read in order:
    /// the tail of the pool-stream reconstruction up to the pool with index <see cref="_poolWindowThrough"/> (that
    /// pool excluded). Reading the pools in file order advances the window, so every pool decodes once; a read that
    /// names an earlier pool rebuilds the window from the start.</summary>
    private List<byte>? _poolWindow;
    private int _poolWindowThrough;

    /// <summary>Reads the subgroups of one pool of this document, decoding the pool stream up to it (see
    /// <see cref="Model.CompressedPool.ReadSubgroups"/>). A preceding pool that fails to decode resets the
    /// history. Subgroups of the named pool can still use bytes decoded after that gap.</summary>
    internal IReadOnlyList<PoolSubgroup> ReadPoolSubgroups(CompressedPool pool)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var pools = FindCompressedPools();
        int target = pool.Index;
        if ((uint)target >= (uint)pools.Count || !ReferenceEquals(pools[target], pool))
            throw new ArgumentException("The pool is not one of the compressed pools of this document.", nameof(pool));

        if (_poolWindow is null || target < _poolWindowThrough)
        {
            _poolWindow = new List<byte>();
            _poolWindowThrough = 0;
        }
        for (; _poolWindowThrough < target; _poolWindowThrough++)
        {
            try
            {
                PoolSubgroupReader.ReadPool(pools[_poolWindowThrough].Decode(), _poolWindow);
            }
            catch (InvalidDataException)
            {
                _poolWindow.Clear();
            }
        }
        var subgroups = PoolSubgroupReader.ReadPool(pools[target].Decode(), _poolWindow);
        _poolWindowThrough = target + 1;
        return subgroups;
    }

    /// <summary>Releases the stream unless the document was opened with leaveOpen.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!_leaveOpen) _stream.Dispose();
    }
}
