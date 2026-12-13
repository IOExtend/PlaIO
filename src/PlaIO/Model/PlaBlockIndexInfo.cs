namespace PlaIO.Model;

/// <summary>How <see cref="PlaDocument.Blocks"/> was built. The index comes from a walk over the container's 16-byte
/// allocation units; where the bytes stop following that layout, the rest of the index comes from the byte scan and
/// <see cref="ScanStartOffset"/> and <see cref="WalkStopReason"/> say from where and why.</summary>
public sealed class PlaBlockIndexInfo
{
    internal PlaBlockIndexInfo(long? scanStartOffset, string? walkStopReason, int compressedSections, int gapUnits,
        int unparsedAllocations)
    {
        ScanStartOffset = scanStartOffset;
        WalkStopReason = walkStopReason;
        CompressedSections = compressedSections;
        GapUnits = gapUnits;
        UnparsedAllocations = unparsedAllocations;
    }

    /// <summary>Null when the allocation walk covered the whole file. Otherwise the file offset where the walk's last
    /// accepted allocation or section ends: blocks before it come from the walk, blocks from it on come from the byte
    /// scan, which can take a byte run for a block header.</summary>
    public long? ScanStartOffset { get; }

    /// <summary>Why the walk stopped early, in plain words with the file offset; null when it did not.</summary>
    public string? WalkStopReason { get; }

    /// <summary>Whether every block of the index comes from the allocation walk.</summary>
    public bool IsComplete => ScanStartOffset is null;

    /// <summary>Compressed sections (pools) the walk stepped over, before any fallback.</summary>
    public int CompressedSections { get; }

    /// <summary>16-byte units the walk skipped because they start neither a block nor a section, before any fallback.</summary>
    public int GapUnits { get; }

    /// <summary>Allocations the walk stepped over whose block header this reader does not parse; they are not indexed.
    /// Counted before any fallback.</summary>
    public int UnparsedAllocations { get; }
}
