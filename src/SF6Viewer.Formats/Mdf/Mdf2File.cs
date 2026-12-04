using System.Buffers.Binary;
using System.Text;

namespace SF6Viewer.Formats.Mdf;

public sealed record MdfTexture(string Type, string Path);

public sealed class MdfMaterial
{
    public required string Name { get; init; }
    public required string ShaderPath { get; init; }    // .mmtr path
    public int ShaderType { get; init; }
    public uint Flags { get; init; }
    public uint FlagsB { get; init; }
    public required List<MdfTexture> Textures { get; init; }
    public required Dictionary<string, float[]> Properties { get; init; }

    public bool TwoSided => (Flags & (1u << 0 | 1u << 8 | 1u << 9)) != 0;      // BaseTwoSide / ForcedTwoSide / TwoSide
    public bool AlphaTest => (Flags & (1u << 1 | 1u << 25 | 1u << 26)) != 0;   // BaseAlphaTest / ForcedAlphaTest / AlphaTest

    public string? FindTexture(params string[] types) =>
        types.Select(t => Textures.FirstOrDefault(x => x.Type.Equals(t, StringComparison.OrdinalIgnoreCase))?.Path)
             .FirstOrDefault(p => !string.IsNullOrEmpty(p));
}

/// <summary>
/// RE Engine .mdf2 (material definition), SF6 = version 31 (.mdf2.31).
/// Ported from NSACloud/RE-Mesh-Editor modules/mdf/file_re_mdf.py.
///   header (16): u32 'MDF\0', u16 version, u16 materialCount, u64 flags
///   material entry (v31, 100 bytes) x materialCount
///   texture binding (32): u64 typeOffset, u32 hashU16, u32 hashU8, u64 pathOffset, u64 pad
///   property (24): u64 nameOffset, u32, u32, i32 dataOffset (relative to propDataOffset), u16 paramCount, u16
/// Strings are null-terminated UTF-16.
/// </summary>
public static class Mdf2File
{
    public const uint Magic = 0x0046444D; // "MDF\0"

    public static List<MdfMaterial> Read(byte[] data)
    {
        var s = data.AsSpan();
        if (s.Length < 16 || BinaryPrimitives.ReadUInt32LittleEndian(s) != Magic)
            throw new InvalidDataException("Not a RE Engine .mdf2 file");
        // The header version field is always 1; the real format version is the file suffix (.mdf2.31)
        int count = BinaryPrimitives.ReadUInt16LittleEndian(s[6..]);

        var list = new List<MdfMaterial>(count);
        int pos = 16;
        for (int m = 0; m < count; m++, pos += 100)
        {
            var e = s.Slice(pos, 100);
            long nameOffset = I64(e, 0);
            int propCount = I32(e, 16);
            int texCount = I32(e, 20);
            int shaderType = I32(e, 36);
            uint flags = (uint)I32(e, 40);
            uint flagsB = (uint)I32(e, 44);
            long propHeaders = I64(e, 52);
            long texHeaders = I64(e, 60);
            long propData = I64(e, 76);
            long mmtrPath = I64(e, 84);

            var textures = new List<MdfTexture>(texCount);
            for (int t = 0; t < texCount; t++)
            {
                var te = s.Slice((int)texHeaders + t * 32, 32);
                textures.Add(new MdfTexture(WString(s, I64(te, 0)), WString(s, I64(te, 16))));
            }

            var props = new Dictionary<string, float[]>(propCount);
            for (int p = 0; p < propCount; p++)
            {
                var pe = s.Slice((int)propHeaders + p * 24, 24);
                string name = WString(s, I64(pe, 0));
                int dataOff = I32(pe, 16);
                int n = BinaryPrimitives.ReadUInt16LittleEndian(pe[20..]);
                var vals = new float[n];
                for (int k = 0; k < n; k++)
                    vals[k] = BinaryPrimitives.ReadSingleLittleEndian(s[(int)(propData + dataOff + k * 4)..]);
                props[name] = vals;
            }

            list.Add(new MdfMaterial
            {
                Name = WString(s, nameOffset),
                ShaderPath = WString(s, mmtrPath),
                ShaderType = shaderType,
                Flags = flags,
                FlagsB = flagsB,
                Textures = textures,
                Properties = props,
            });
        }
        return list;
    }

    private static long I64(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadInt64LittleEndian(s[o..]);
    private static int I32(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadInt32LittleEndian(s[o..]);

    private static string WString(ReadOnlySpan<byte> s, long offset)
    {
        if (offset <= 0 || offset >= s.Length) return "";
        int start = (int)offset, end = start;
        while (end + 1 < s.Length && (s[end] | s[end + 1]) != 0) end += 2;
        return Encoding.Unicode.GetString(s[start..end]);
    }
}
