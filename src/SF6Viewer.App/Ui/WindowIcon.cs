using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using Silk.NET.Core;
using Silk.NET.Windowing;

namespace SF6Viewer.App.Ui;

/// <summary>
/// Loads the embedded app icon PNG and applies it to a Silk.NET/GLFW window
/// so the title bar, taskbar and Alt+Tab switcher all display the custom icon.
/// </summary>
public static class WindowIcon
{
    public static void Apply(IWindow window)
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("SF6Viewer.App.app_icon.png");
            if (stream is null) return;

            using var src = new Bitmap(stream);
            ReadOnlySpan<RawImage> icons =
            [
                ToRawImage(src, 32),
                ToRawImage(src, 64),
                ToRawImage(src, 128),
            ];
            window.SetWindowIcon(icons);
        }
        catch
        {
            // Non-fatal: executable still has its Win32 <ApplicationIcon>
        }
    }

    private static RawImage ToRawImage(Bitmap src, int size)
    {
        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.Clear(Color.Transparent);
            g.DrawImage(src, 0, 0, size, size);
        }

        var rect = new Rectangle(0, 0, size, size);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte[] bgra = new byte[size * size * 4];
            Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);

            // Convert BGRA (GDI+) -> RGBA (GLFW / Silk.NET RawImage)
            for (int i = 0; i < bgra.Length; i += 4)
            {
                (bgra[i], bgra[i + 2]) = (bgra[i + 2], bgra[i]);
            }

            return new RawImage(size, size, bgra);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }
}
