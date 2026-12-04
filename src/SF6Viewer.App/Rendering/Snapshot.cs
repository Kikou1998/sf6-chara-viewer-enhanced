using Silk.NET.OpenGL;

namespace SF6Viewer.App.Rendering;

/// <summary>Renders into an offscreen framebuffer (4x MSAA) and saves a PNG. Used by --snapshot for automated render checks.</summary>
public static class Snapshot
{
    public static unsafe void Capture(GL gl, int width, int height, Action<int, int> render, string pngPath)
    {
        uint msFbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, msFbo);
        uint msColor = gl.GenRenderbuffer();
        gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, msColor);
        gl.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, 4, InternalFormat.Rgba8, (uint)width, (uint)height);
        gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, msColor);
        uint msDepth = gl.GenRenderbuffer();
        gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, msDepth);
        gl.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, 4, InternalFormat.DepthComponent24, (uint)width, (uint)height);
        gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, RenderbufferTarget.Renderbuffer, msDepth);

        render(width, height);

        uint resolveFbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, resolveFbo);
        uint resolveColor = gl.GenRenderbuffer();
        gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, resolveColor);
        gl.RenderbufferStorage(RenderbufferTarget.Renderbuffer, InternalFormat.Rgba8, (uint)width, (uint)height);
        gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, resolveColor);

        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, msFbo);
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, resolveFbo);
        gl.BlitFramebuffer(0, 0, width, height, 0, 0, width, height, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);

        var pixels = new byte[width * height * 4];
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, resolveFbo);
        fixed (byte* p = pixels)
            gl.ReadPixels(0, 0, (uint)width, (uint)height, PixelFormat.Bgra, PixelType.UnsignedByte, p);

        gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        gl.DeleteFramebuffer(msFbo); gl.DeleteFramebuffer(resolveFbo);
        gl.DeleteRenderbuffer(msColor); gl.DeleteRenderbuffer(msDepth); gl.DeleteRenderbuffer(resolveColor);

        using var bmp = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, width, height), System.Drawing.Imaging.ImageLockMode.WriteOnly, bmp.PixelFormat);
        for (int y = 0; y < height; y++)   // OpenGL rows are bottom-up
            System.Runtime.InteropServices.Marshal.Copy(pixels, (height - 1 - y) * width * 4, data.Scan0 + y * data.Stride, width * 4);
        bmp.UnlockBits(data);
        bmp.Save(pngPath, System.Drawing.Imaging.ImageFormat.Png);
    }
}
