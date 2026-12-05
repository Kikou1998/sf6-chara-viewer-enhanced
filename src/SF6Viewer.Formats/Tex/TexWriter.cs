using System.Buffers.Binary;

namespace SF6Viewer.Formats.Tex;

/// <summary>
/// Writes RE Engine .tex files (the layout <see cref="TexFile"/> reads): BC7 with a full mip chain, the header copied
/// from an existing texture of the game so version-specific fields stay as the game expects.
/// </summary>
public static class TexWriter
{
    /// <summary>Encodes RGBA8 pixels to BC7 (sRGB for colors, linear for masks) with mipmaps and builds the file.</summary>
    /// <param name="template">An original .tex of the same game (its header is reused)</param>
    public static byte[] WriteBc7(byte[] template, byte[] rgba, int width, int height, bool srgb)
    {
        // Mips down to 8 pixels on the short side, like the game's own textures (4096: 10 levels)
        int levels = 1;
        while ((Math.Min(width, height) >> levels) >= 8 && levels < 16) levels++;
        return Write(template, srgb ? DxgiFormat.BC7_UNORM_SRGB : DxgiFormat.BC7_UNORM, width, height, Encode(rgba, width, height, levels, null, null));
    }

    /// <summary>
    /// Like <see cref="WriteBc7"/>, but only the 4x4 blocks that hold a changed pixel are encoded again; the rest is copied
    /// from the original BC7 texture, mip by mip, so the untouched parts stay bit for bit as the mod author made them.
    /// Returns null when the original isn't BC7 of the same size (then encode the whole texture).
    /// </summary>
    /// <param name="changed">Per mip-0 pixel: true where rgba differs from the original</param>
    public static byte[]? WriteBc7Changed(byte[] template, TexFile original, byte[] rgba, int width, int height, bool[] changed)
    {
        if (original.Width != width || original.Height != height || original.MipCount < 1 || original.ImageCount < 1) return null;
        if (original.Format is not (DxgiFormat.BC7_UNORM or DxgiFormat.BC7_UNORM_SRGB)) return null;
        try { return Write(template, original.Format, width, height, Encode(rgba, width, height, original.MipCount, original, changed)); }
        catch (InvalidDataException) { return null; }
    }

    /// <summary>BC7 mip chain; with an original and a change mask, blocks without changes are copied from the original</summary>
    private static byte[][] Encode(byte[] rgba, int width, int height, int levels, TexFile? original, bool[]? changed)
    {
        int bw = (width + 3) / 4, bh = (height + 3) / 4;
        bool[]? dirty = null;
        if (original is not null && changed is not null)
        {
            dirty = new bool[bw * bh];
            Parallel.For(0, height, y =>
            {
                for (int x = 0; x < width; x++)
                    if (changed[y * width + x]) dirty[(y / 4) * bw + x / 4] = true;
            });
        }

        var mips = new byte[levels][];
        byte[] px = rgba;
        int w = width, h = height;
        for (int m = 0; m < levels; m++)
        {
            if (m > 0)
            {
                // Next level: 2x2 box filter of the pixels; a block is dirty when any of the 2x2 blocks under it was
                (px, w, h) = Half(px, w, h);
                int nbw = (w + 3) / 4, nbh = (h + 3) / 4;
                if (dirty is not null)
                {
                    var nd = new bool[nbw * nbh];
                    for (int by = 0; by < bh; by++)
                        for (int bx = 0; bx < bw; bx++)
                            if (dirty[by * bw + bx]) nd[Math.Min(by / 2, nbh - 1) * nbw + Math.Min(bx / 2, nbw - 1)] = true;
                    dirty = nd;
                }
                bw = nbw; bh = nbh;
            }
            byte[] data;
            if (original is not null)
            {
                data = original.GetMipData(0, m);
                if (data.Length < bw * bh * 16) throw new InvalidDataException("Mip data is short");
            }
            else data = new byte[bw * bh * 16];
            int cw = w, ch = h, cbw = bw;
            var cpx = px; var cd = dirty;
            Parallel.For(0, bh, by =>
            {
                Span<byte> block = stackalloc byte[64];
                for (int bx = 0; bx < cbw; bx++)
                {
                    if (cd is not null && !cd[by * cbw + bx]) continue;
                    for (int j = 0; j < 4; j++)
                        for (int i = 0; i < 4; i++)
                        {
                            int sx = Math.Min(bx * 4 + i, cw - 1), sy = Math.Min(by * 4 + j, ch - 1), s = (sy * cw + sx) * 4;
                            cpx.AsSpan(s, 4).CopyTo(block[((j * 4 + i) * 4)..]);
                        }
                    Bc7Mode6.EncodeBlock(block, data.AsSpan((by * cbw + bx) * 16, 16));
                }
            });
            mips[m] = data;
        }
        return mips;
    }

    private static (byte[] px, int w, int h) Half(byte[] src, int w, int h)
    {
        int nw = Math.Max(1, w / 2), nh = Math.Max(1, h / 2);
        var dst = new byte[nw * nh * 4];
        Parallel.For(0, nh, y =>
        {
            for (int x = 0; x < nw; x++)
                for (int c = 0; c < 4; c++)
                {
                    int x0 = Math.Min(x * 2, w - 1), x1 = Math.Min(x * 2 + 1, w - 1), y0 = Math.Min(y * 2, h - 1), y1 = Math.Min(y * 2 + 1, h - 1);
                    int sum = src[(y0 * w + x0) * 4 + c] + src[(y0 * w + x1) * 4 + c] + src[(y1 * w + x0) * 4 + c] + src[(y1 * w + x1) * 4 + c];
                    dst[(y * nw + x) * 4 + c] = (byte)((sum + 2) / 4);
                }
        });
        return (dst, nw, nh);
    }

    public static byte[] Write(byte[] template, DxgiFormat format, int width, int height, byte[][] mips)
    {
        var t = template.AsSpan();
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(t[4..]);
        int headerSize = version > 27 ? 0x28 : 0x20;
        int tableSize = mips.Length * 16;
        long total = headerSize + tableSize + mips.Sum(m => (long)m.Length);
        var data = new byte[total];
        var d = data.AsSpan();
        t[..headerSize].CopyTo(d);
        BinaryPrimitives.WriteUInt16LittleEndian(d[8..], (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(d[10..], (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(d[12..], 1);
        d[0x0E] = 1;                                   // one image
        d[0x0F] = (byte)tableSize;                     // mip header size = mips x 16
        BinaryPrimitives.WriteUInt32LittleEndian(d[0x10..], (uint)format);
        BinaryPrimitives.WriteUInt32LittleEndian(d[0x18..], 0);   // not a cubemap
        // Flag bit 0 marks a low-res copy whose full texture lives under natives/stm/streaming/: this file is complete
        d[0x1C] = (byte)(d[0x1C] & ~1);

        long offset = headerSize + tableSize;
        for (int m = 0; m < mips.Length; m++)
        {
            int w = Math.Max(1, width >> m), h = Math.Max(1, height >> m);
            var (rowBytes, _) = format.TightLayout(w, h);
            var e = d.Slice(headerSize + m * 16, 16);
            BinaryPrimitives.WriteInt64LittleEndian(e, offset);
            BinaryPrimitives.WriteInt32LittleEndian(e[8..], rowBytes);
            BinaryPrimitives.WriteInt32LittleEndian(e[12..], mips[m].Length);
            mips[m].CopyTo(d[(int)offset..]);
            offset += mips[m].Length;
        }
        return data;
    }
}
