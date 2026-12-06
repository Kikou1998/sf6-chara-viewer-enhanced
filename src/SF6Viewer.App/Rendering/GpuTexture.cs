using SF6Viewer.Formats.Tex;
using Silk.NET.OpenGL;

namespace SF6Viewer.App.Rendering;

/// <summary>Uploads a RE Engine texture straight to the GPU. BC formats stay compressed (S3TC / RGTC / BPTC), with no CPU decode.</summary>
public static class GpuTexture
{
    // GL compressed formats (EXT_texture_compression_s3tc / sRGB / RGTC / BPTC)
    private const int Dxt1 = 0x83F1, Dxt3 = 0x83F2, Dxt5 = 0x83F3;
    private const int SrgbDxt1 = 0x8C4D, SrgbDxt3 = 0x8C4E, SrgbDxt5 = 0x8C4F;
    private const int Rgtc1 = 0x8DBB, SignedRgtc1 = 0x8DBC, Rgtc2 = 0x8DBD, SignedRgtc2 = 0x8DBE;
    private const int Bptc = 0x8E8C, SrgbBptc = 0x8E8D, BptcSf = 0x8E8E, BptcUf = 0x8E8F;
    private const int MaxAnisotropy = 0x84FE;

    private static int CompressedFormat(DxgiFormat f) => f switch
    {
        DxgiFormat.BC1_UNORM => Dxt1, DxgiFormat.BC1_UNORM_SRGB => SrgbDxt1,
        DxgiFormat.BC2_UNORM => Dxt3, DxgiFormat.BC2_UNORM_SRGB => SrgbDxt3,
        DxgiFormat.BC3_UNORM => Dxt5, DxgiFormat.BC3_UNORM_SRGB => SrgbDxt5,
        DxgiFormat.BC4_UNORM => Rgtc1, DxgiFormat.BC4_SNORM => SignedRgtc1,
        DxgiFormat.BC5_UNORM => Rgtc2, DxgiFormat.BC5_SNORM => SignedRgtc2,
        DxgiFormat.BC6H_UF16 => BptcUf, DxgiFormat.BC6H_SF16 => BptcSf,
        DxgiFormat.BC7_UNORM => Bptc, DxgiFormat.BC7_UNORM_SRGB => SrgbBptc,
        _ => 0,
    };

    /// <param name="maxSize">Skips mips larger than this (to save VRAM)</param>
    public static unsafe uint Upload(GL gl, TexFile tex, int maxSize = 8192)
    {
        int baseMip = 0;
        while (baseMip < tex.MipCount - 1 && Math.Max(tex.Images[0][baseMip].Width, tex.Images[0][baseMip].Height) > maxSize)
            baseMip++;

        int compressed = CompressedFormat(tex.Format);
        uint handle = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, handle);
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);

        int levels = 0;
        for (int m = baseMip; m < tex.MipCount; m++, levels++)
        {
            var mip = tex.Images[0][m];
            var data = tex.GetMipData(0, m);
            // A mod texture with less data than its size says would make the driver read past the array, and that
            // kills the program without any error: keep the mips that are complete and stop there
            if (data.Length < UploadBytes(tex.Format, compressed, mip.Width, mip.Height))
            {
                if (levels == 0) { gl.DeleteTexture(handle); throw new InvalidDataException($"texture data too short ({data.Length} bytes for {mip.Width}x{mip.Height} {tex.Format})"); }
                break;
            }
            fixed (byte* p = data)
            {
                if (compressed != 0)
                {
                    gl.CompressedTexImage2D(TextureTarget.Texture2D, levels, (InternalFormat)compressed,
                        (uint)mip.Width, (uint)mip.Height, 0, (uint)data.Length, p);
                }
                else
                {
                    var (internalFmt, fmt) = tex.Format switch
                    {
                        DxgiFormat.R8G8B8A8_UNORM_SRGB => (InternalFormat.Srgb8Alpha8, PixelFormat.Rgba),
                        DxgiFormat.B8G8R8A8_UNORM => (InternalFormat.Rgba8, PixelFormat.Bgra),
                        DxgiFormat.B8G8R8A8_UNORM_SRGB => (InternalFormat.Srgb8Alpha8, PixelFormat.Bgra),
                        DxgiFormat.R8_UNORM => (InternalFormat.R8, PixelFormat.Red),
                        DxgiFormat.R8G8_UNORM => (InternalFormat.RG8, PixelFormat.RG),
                        _ => (InternalFormat.Rgba8, PixelFormat.Rgba),
                    };
                    gl.TexImage2D(TextureTarget.Texture2D, levels, internalFmt, (uint)mip.Width, (uint)mip.Height, 0, fmt, PixelType.UnsignedByte, p);
                }
            }
        }

        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureBaseLevel, 0);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMaxLevel, Math.Max(0, levels - 1));
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
        gl.TexParameter(GLEnum.Texture2D, (GLEnum)MaxAnisotropy, 8f);   // nearly every desktop GPU supports this; it's what keeps zoomed-in textures sharp
        gl.GetError();                                                 // clear the error if anisotropy isn't supported
        return handle;
    }

    /// <summary>Bytes the GL upload of one mip reads (uncompressed formats other than the listed ones go up as RGBA8).</summary>
    private static long UploadBytes(DxgiFormat f, int compressed, int w, int h)
    {
        if (w <= 0 || h <= 0) return long.MaxValue;
        if (compressed != 0) { var (rowBytes, rows) = f.TightLayout(w, h); return (long)rowBytes * rows; }
        int bpp = f switch { DxgiFormat.R8_UNORM => 1, DxgiFormat.R8G8_UNORM => 2, _ => 4 };
        return (long)w * h * bpp;
    }

    /// <summary>Uploads already-decoded RGBA8 and has the GPU generate mipmaps (for single-mip textures).</summary>
    public static unsafe uint UploadRgbaWithMips(GL gl, int width, int height, byte[] rgba, bool srgb)
    {
        if (width <= 0 || height <= 0 || rgba.Length < (long)width * height * 4)
            throw new InvalidDataException($"texture data too short ({rgba.Length} bytes for {width}x{height})");
        uint handle = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, handle);
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (byte* p = rgba)
            gl.TexImage2D(TextureTarget.Texture2D, 0, srgb ? InternalFormat.Srgb8Alpha8 : InternalFormat.Rgba8,
                (uint)width, (uint)height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        gl.GenerateMipmap(TextureTarget.Texture2D);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
        gl.TexParameter(GLEnum.Texture2D, (GLEnum)MaxAnisotropy, 8f);
        gl.GetError();
        return handle;
    }

    public static unsafe uint Solid(GL gl, byte r, byte g, byte b, byte a, bool srgb = false)
    {
        uint handle = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, handle);
        byte* px = stackalloc byte[] { r, g, b, a };
        gl.TexImage2D(TextureTarget.Texture2D, 0, srgb ? InternalFormat.Srgb8Alpha8 : InternalFormat.Rgba8, 1, 1, 0, PixelFormat.Rgba, PixelType.UnsignedByte, px);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        return handle;
    }
}
