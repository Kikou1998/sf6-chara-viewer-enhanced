using System.Buffers.Binary;
using System.IO.Compression;

namespace SF6Viewer.Formats.Pak;

/// <summary>
/// Reads an RE Engine "KPKA" pak (v4.x). Only the entry table is held in memory; file data is read on demand.
/// Layout:
///   header (16 bytes): u32 magic 'KPKA', u8 major, u8 minor, u16 features, u32 fileCount, u32 fingerprint
///   entries (v4, 48 bytes each): u32 hashLower, u32 hashUpper, i64 offset, i64 compSize, i64 decompSize, u64 attributes, u64 checksum
///   [features &amp; 0x8] 128-byte encrypted key follows the table
/// </summary>
public sealed class PakFile : IDisposable
{
    public const uint Magic = 0x414B504B; // "KPKA"
    private const ushort FeatureEncryptedTable = 0x8;
    private const int EntrySizeV4 = 48;

    private readonly FileStream _stream;
    private readonly Lock _ioLock = new();
    private readonly Dictionary<ulong, PakEntry> _entries;

    public string FilePath { get; }
    public byte MajorVersion { get; }
    public byte MinorVersion { get; }
    public ushort Features { get; }
    public DateTime LastWriteTimeUtc { get; }
    public IReadOnlyDictionary<ulong, PakEntry> Entries => _entries;

    private PakFile(string path, FileStream fs, byte major, byte minor, ushort features, Dictionary<ulong, PakEntry> entries)
    {
        FilePath = path; _stream = fs; MajorVersion = major; MinorVersion = minor; Features = features; _entries = entries;
        LastWriteTimeUtc = File.GetLastWriteTimeUtc(path);
    }

    public static PakFile Open(string path, PakKeys? keys = null)
    {
        // FileShare.ReadWrite so Fluffy Mod Manager can still write while the viewer has the file open.
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.RandomAccess);
        try
        {
            Span<byte> hdr = stackalloc byte[16];
            fs.ReadExactly(hdr);
            if (BinaryPrimitives.ReadUInt32LittleEndian(hdr) != Magic)
                throw new InvalidDataException($"{Path.GetFileName(path)}: not a KPKA pak");

            byte major = hdr[4], minor = hdr[5];
            ushort features = BinaryPrimitives.ReadUInt16LittleEndian(hdr[6..]);
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(hdr[8..]);

            if (major != 4)
                throw new NotSupportedException($"{Path.GetFileName(path)}: pak v{major}.{minor} not supported (expected 4.x)");
            if ((features & ~FeatureEncryptedTable) != 0)
                throw new NotSupportedException($"{Path.GetFileName(path)}: unknown pak feature flags 0x{features:X}");

            var table = new byte[checked((int)count * EntrySizeV4)];
            fs.ReadExactly(table);

            if ((features & FeatureEncryptedTable) != 0)
            {
                if (keys is null)
                    throw new InvalidOperationException($"{Path.GetFileName(path)}: the entry table is encrypted and pak_keys.json was not found (see README)");
                var encKey = new byte[128];
                fs.ReadExactly(encKey);
                keys.DecryptTable(table, encKey);
            }

            var entries = new Dictionary<ulong, PakEntry>((int)count);
            for (int i = 0; i < count; i++)
            {
                var e = table.AsSpan(i * EntrySizeV4, EntrySizeV4);
                uint lo = BinaryPrimitives.ReadUInt32LittleEndian(e);
                uint hi = BinaryPrimitives.ReadUInt32LittleEndian(e[4..]);
                var entry = new PakEntry(
                    ((ulong)hi << 32) | lo,
                    BinaryPrimitives.ReadInt64LittleEndian(e[8..]),
                    BinaryPrimitives.ReadInt64LittleEndian(e[16..]),
                    BinaryPrimitives.ReadInt64LittleEndian(e[24..]),
                    BinaryPrimitives.ReadUInt64LittleEndian(e[32..]),
                    BinaryPrimitives.ReadUInt64LittleEndian(e[40..]));
                entries[entry.Hash] = entry; // on duplicates, the last one wins
            }
            return new PakFile(path, fs, major, minor, features, entries);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    public bool Contains(ulong hash) => _entries.ContainsKey(hash);

    public byte[] Read(in PakEntry entry)
    {
        if (entry.ResourceEncryption != 0)
            throw new NotSupportedException($"Resource-level encryption type {entry.ResourceEncryption} is not implemented yet");

        var raw = new byte[entry.CompressedSize];
        lock (_ioLock)
        {
            _stream.Position = entry.Offset;
            _stream.ReadExactly(raw);
        }

        switch (entry.Compression)
        {
            case PakCompression.None:
                return raw;
            case PakCompression.Deflate:
            {
                var output = new byte[entry.DecompressedSize];
                using var ds = new DeflateStream(new MemoryStream(raw), CompressionMode.Decompress);
                ds.ReadExactly(output);
                return output;
            }
            case PakCompression.Zstd:
            {
                var output = new byte[entry.DecompressedSize];
                using var z = new ZstdSharp.Decompressor();
                int n = z.Unwrap(raw, output);
                if (n != output.Length) throw new InvalidDataException("zstd: unexpected decompressed size");
                return output;
            }
            default:
                throw new NotSupportedException($"Unknown compression type {entry.Compression}");
        }
    }

    public void Dispose() => _stream.Dispose();
}
