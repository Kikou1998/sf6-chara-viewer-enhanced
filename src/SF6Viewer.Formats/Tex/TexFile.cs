using System.Buffers.Binary;

namespace SF6Viewer.Formats.Tex;

public readonly record struct TexMip(long Offset, int Pitch, int Size, int Width, int Height);

/// <summary>
/// RE Engine .tex parser for the newer layout (RE2R/RE3R and later; this includes SF6).
///   0x00 u32 'TEX\0'      0x04 u32 version
///   0x08 u16 width        0x0A u16 height       0x0C u16 depth
///   0x0E u8 imageCount    0x0F u8 mipHeaderSize (= mipCount * 16)
///   0x10 u32 DXGI format  0x14 i32 swizzleControl  0x18 u32 cubemapMarker  0x1C u16 flags, u16 pad
///   [version > 27] 8 more bytes of swizzle info  -> mip table at 0x28 (otherwise 0x20)
///   mip table, imageCount * mipCount entries: u64 offset (absolute), u32 pitch, u32 size
/// The offsets are based on the 010 templates and Noesis fmt_RE_MESH. When a new game version changes
/// the layout, Validate() reports it.
/// </summary>
public sealed class TexFile
{
    public const uint Magic = 0x00584554; // "TEX\0"

    public uint Version { get; private init; }
    public int Width { get; private init; }
    public int Height { get; private init; }
    public int Depth { get; private init; }
    public int ImageCount { get; private init; }
    public int MipCount { get; private init; }
    public DxgiFormat Format { get; private init; }
    public bool IsCubemap { get; private init; }
    public TexMip[][] Images { get; private init; } = [];
    private byte[] _data = [];

    public static TexFile Parse(byte[] data)
    {
        var s = data.AsSpan();
        if (s.Length < 0x20 || BinaryPrimitives.ReadUInt32LittleEndian(s) != Magic)
            throw new InvalidDataException("Not a RE Engine .tex file");

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(s[4..]);
        int width = BinaryPrimitives.ReadUInt16LittleEndian(s[8..]);
        int height = BinaryPrimitives.ReadUInt16LittleEndian(s[10..]);
        int depth = BinaryPrimitives.ReadUInt16LittleEndian(s[12..]);
        int imageCount = s[0x0E];
        int mipCount = s[0x0F] / 16;
        var format = (DxgiFormat)BinaryPrimitives.ReadUInt32LittleEndian(s[0x10..]);
        bool cubemap = BinaryPrimitives.ReadUInt32LittleEndian(s[0x18..]) != 0;
        int mipTable = version > 27 ? 0x28 : 0x20;

        if (imageCount == 0 || mipCount == 0 || mipCount > 16 || mipTable + imageCount * mipCount * 16 > s.Length)
            throw new InvalidDataException($"Unexpected .tex header (version {version}, images {imageCount}, mips {mipCount}); the layout may need updating");

        var images = new TexMip[imageCount][];
        for (int img = 0; img < imageCount; img++)
        {
            images[img] = new TexMip[mipCount];
            for (int m = 0; m < mipCount; m++)
            {
                var e = s.Slice(mipTable + (img * mipCount + m) * 16, 16);
                var mip = new TexMip(
                    BinaryPrimitives.ReadInt64LittleEndian(e),
                    BinaryPrimitives.ReadInt32LittleEndian(e[8..]),
                    BinaryPrimitives.ReadInt32LittleEndian(e[12..]),
                    Math.Max(1, width >> m), Math.Max(1, height >> m));
                if (mip.Offset < 0 || mip.Offset + mip.Size > s.Length)
                    throw new InvalidDataException($"Mip {m} of image {img} is outside the file");
                images[img][m] = mip;
            }
        }

        return new TexFile
        {
            Version = version, Width = width, Height = height, Depth = depth,
            ImageCount = imageCount, MipCount = mipCount, Format = format, IsCubemap = cubemap,
            Images = images, _data = data,
        };
    }

    /// <summary>
    /// Returns one mip's data with tightly packed rows. Some versions pad the row pitch;
    /// this removes the padding so the result can go to BCnEncoder or glCompressedTexImage2D.
    /// </summary>
    public byte[] GetMipData(int image = 0, int mip = 0)
    {
        var m = Images[image][mip];
        var (rowBytes, rows) = Format.TightLayout(m.Width, m.Height);
        var src = _data.AsSpan((int)m.Offset, m.Size);

        if (m.Pitch == rowBytes || m.Pitch <= 0 || m.Size == rowBytes * rows)
            return src[..Math.Min(src.Length, rowBytes * rows)].ToArray();

        var dst = new byte[rowBytes * rows];
        for (int r = 0; r < rows; r++)
            src.Slice(r * m.Pitch, rowBytes).CopyTo(dst.AsSpan(r * rowBytes));
        return dst;
    }

    public override string ToString() =>
        $"TEX v{Version} {Width}x{Height} {Format} mips={MipCount} images={ImageCount}{(IsCubemap ? " cubemap" : "")}";
}
