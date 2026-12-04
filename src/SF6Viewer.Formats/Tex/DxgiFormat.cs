namespace SF6Viewer.Formats.Tex;

/// <summary>The DXGI_FORMAT values RE Engine .tex files commonly use.</summary>
public enum DxgiFormat : uint
{
    Unknown = 0,
    R8G8B8A8_UNORM = 28, R8G8B8A8_UNORM_SRGB = 29,
    R8_UNORM = 61, R8G8_UNORM = 49,
    BC1_UNORM = 71, BC1_UNORM_SRGB = 72,
    BC2_UNORM = 74, BC2_UNORM_SRGB = 75,
    BC3_UNORM = 77, BC3_UNORM_SRGB = 78,
    BC4_UNORM = 80, BC4_SNORM = 81,
    BC5_UNORM = 83, BC5_SNORM = 84,
    B8G8R8A8_UNORM = 87, B8G8R8A8_UNORM_SRGB = 91,
    BC6H_UF16 = 95, BC6H_SF16 = 96,
    BC7_UNORM = 98, BC7_UNORM_SRGB = 99,
}

public static class DxgiFormatInfo
{
    public static bool IsBlockCompressed(this DxgiFormat f) => f is >= DxgiFormat.BC1_UNORM and <= DxgiFormat.BC5_SNORM
                                                              or >= DxgiFormat.BC6H_UF16 and <= DxgiFormat.BC7_UNORM_SRGB;

    public static bool IsSrgb(this DxgiFormat f) => f is DxgiFormat.BC1_UNORM_SRGB or DxgiFormat.BC2_UNORM_SRGB
        or DxgiFormat.BC3_UNORM_SRGB or DxgiFormat.BC7_UNORM_SRGB or DxgiFormat.R8G8B8A8_UNORM_SRGB or DxgiFormat.B8G8R8A8_UNORM_SRGB;

    /// <summary>Bytes per 4x4 block for BC formats, or bytes per pixel otherwise.</summary>
    public static int BlockOrPixelSize(this DxgiFormat f) => f switch
    {
        DxgiFormat.BC1_UNORM or DxgiFormat.BC1_UNORM_SRGB or DxgiFormat.BC4_UNORM or DxgiFormat.BC4_SNORM => 8,
        _ when f.IsBlockCompressed() => 16,
        DxgiFormat.R8_UNORM => 1,
        DxgiFormat.R8G8_UNORM => 2,
        _ => 4,
    };

    public static (int rowBytes, int rows) TightLayout(this DxgiFormat f, int width, int height)
    {
        if (f.IsBlockCompressed())
            return (Math.Max(1, (width + 3) / 4) * f.BlockOrPixelSize(), Math.Max(1, (height + 3) / 4));
        return (width * f.BlockOrPixelSize(), height);
    }
}
