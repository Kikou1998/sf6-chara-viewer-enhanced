using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace SF6Viewer.Formats.Hashing;

/// <summary>
/// MurmurHash3 x86_32, as RE Engine uses it for .pak path lookup.
/// A path hash is two murmur3 hashes of the UTF-16LE path (one lowercased, one uppercased),
/// each with seed 0xFFFFFFFF, combined as (upper &lt;&lt; 32) | lower.
/// </summary>
public static class Murmur3
{
    public const uint ReSeed = 0xFFFFFFFF;

    public static uint Hash32(ReadOnlySpan<byte> data, uint seed = ReSeed)
    {
        const uint c1 = 0xcc9e2d51, c2 = 0x1b873593;
        uint h = seed;
        int nblocks = data.Length / 4;

        for (int i = 0; i < nblocks; i++)
        {
            uint k = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i * 4, 4));
            k *= c1; k = BitOperations.RotateLeft(k, 15); k *= c2;
            h ^= k; h = BitOperations.RotateLeft(h, 13); h = h * 5 + 0xe6546b64;
        }

        var tail = data[(nblocks * 4)..];
        uint k1 = 0;
        switch (data.Length & 3)
        {
            case 3: k1 ^= (uint)tail[2] << 16; goto case 2;
            case 2: k1 ^= (uint)tail[1] << 8; goto case 1;
            case 1:
                k1 ^= tail[0];
                k1 *= c1; k1 = BitOperations.RotateLeft(k1, 15); k1 *= c2; h ^= k1;
                break;
        }

        h ^= (uint)data.Length;
        h ^= h >> 16; h *= 0x85ebca6b;
        h ^= h >> 13; h *= 0xc2b2ae35;
        h ^= h >> 16;
        return h;
    }

    /// <summary>Path hash for a pak entry. Pass the full path, e.g. "natives/stm/.../x.tex.143230113".</summary>
    public static ulong PathHash(string path)
    {
        path = PathUtil.Normalize(path);
        uint lower = Hash32(Encoding.Unicode.GetBytes(path.ToLowerInvariant()));
        uint upper = Hash32(Encoding.Unicode.GetBytes(path.ToUpperInvariant()));
        return ((ulong)upper << 32) | lower;
    }
}

public static class PathUtil
{
    /// <summary>Uses forward slashes and drops a leading slash. Case is left alone; the hash handles case.</summary>
    public static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');
}
