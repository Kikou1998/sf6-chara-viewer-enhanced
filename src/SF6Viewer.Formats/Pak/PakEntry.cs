namespace SF6Viewer.Formats.Pak;

public enum PakCompression : byte { None = 0, Deflate = 1, Zstd = 2 }

public readonly record struct PakEntry(
    ulong Hash,
    long Offset,
    long CompressedSize,
    long DecompressedSize,
    ulong Attributes,
    ulong Checksum)
{
    public PakCompression Compression => (PakCompression)(Attributes & 0xF);

    /// <summary>Encryption on the resource itself, separate from table encryption. 0 means none.</summary>
    public int ResourceEncryption => (int)((Attributes >> 16) & 0xFF);
}
