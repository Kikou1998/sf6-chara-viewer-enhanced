using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Silk.NET.OpenGL;

namespace SF6Viewer.App.Rendering;

/// <summary>What is drawn behind the character.</summary>
public enum BackgroundMode { Solid = 0, Gradient = 1, Picture = 2 }

/// <summary>
/// Backdrop of the 3D view: one colour, a vertical gradient, or a picture (for example a screenshot of a stage).
/// The composite pass in <see cref="PostProcess"/> draws it, so it follows the "Post effects" switch; the desktop pet
/// always stays transparent. Colours are kept as sRGB hex strings in the settings file.
/// </summary>
public sealed class Background
{
    public BackgroundMode Mode = BackgroundMode.Gradient;
    public Vector3 Solid = new(0.11f, 0.12f, 0.14f);
    public Vector3 Top = new(0.17f, 0.198f, 0.258f);
    public Vector3 Bottom = new(0.035f, 0.038f, 0.05f);
    public string ImagePath = "";
    public float ImageBrightness = 0.7f;
    /// <summary>Lower part of the screen that fades into <see cref="Bottom"/> (fraction of the height, 0 = off)</summary>
    public float Horizon = 0.25f;
    public bool ShowGrid = true;

    private uint _tex;
    private int _w, _h;
    private string _loaded = "";
    private string _failed = "";

    public uint Texture => _tex;
    public int ImageWidth => _w;
    public int ImageHeight => _h;
    public string LoadedPath => _loaded;
    public bool HasImage => _tex != 0 && ImagePath.Length > 0 && string.Equals(_loaded, ImagePath, StringComparison.OrdinalIgnoreCase);
    /// <summary>A path is set and has not been loaded (or has failed) yet</summary>
    public bool NeedsLoad => ImagePath.Length > 0 && !HasImage && !string.Equals(_failed, ImagePath, StringComparison.OrdinalIgnoreCase);

    /// <summary>Colour used to clear the HDR buffer (the composite pass replaces it where there is no geometry)</summary>
    public Vector3 Average => Mode switch
    {
        BackgroundMode.Gradient => (Top + Bottom) * 0.5f,
        BackgroundMode.Picture when HasImage => Bottom,
        _ => Solid,
    };

    /// <summary>Reads a PNG/JPG/BMP (downscaled to 4096 px) and uploads it as an OpenGL texture.</summary>
    public bool Load(GL gl, string path)
    {
        try
        {
            if (!File.Exists(path)) { _failed = path; return false; }
            using var src = new Bitmap(path);
            int w = src.Width, h = src.Height;
            const int Max = 4096;
            if (w > Max || h > Max)
            {
                float s = Max / (float)Math.Max(w, h);
                w = Math.Max(1, (int)(w * s));
                h = Math.Max(1, (int)(h * s));
            }
            using var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(src, 0, 0, w, h);
            }

            var rgba = new byte[w * h * 4];
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < h; y++)
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), rgba, y * w * 4, w * 4);
            }
            finally { bmp.UnlockBits(data); }

            for (int i = 0; i < rgba.Length; i += 4) (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]);   // BGRA -> RGBA

            if (_tex != 0) gl.DeleteTexture(_tex);
            _tex = GlUtil.UploadRgba8(gl, w, h, rgba);
            gl.BindTexture(TextureTarget.Texture2D, _tex);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            _w = w; _h = h; _loaded = path; _failed = "";
            return true;
        }
        catch { _failed = path; return false; }
    }

    public void Dispose(GL gl)
    {
        if (_tex != 0) { gl.DeleteTexture(_tex); _tex = 0; }
        _loaded = ""; _failed = "";
    }

    // ---- colours in the settings file: "#rrggbb" ----
    public static Vector3 Color(string? hex, Vector3 fallback)
    {
        if (hex is { Length: 7 } && hex[0] == '#'
            && byte.TryParse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r)
            && byte.TryParse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g)
            && byte.TryParse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
            return new Vector3(r / 255f, g / 255f, b / 255f);
        return fallback;
    }

    public static string Hex(Vector3 c) => $"#{Byte(c.X):X2}{Byte(c.Y):X2}{Byte(c.Z):X2}";
    private static int Byte(float v) => (int)MathF.Round(Math.Clamp(v, 0f, 1f) * 255f);
}
