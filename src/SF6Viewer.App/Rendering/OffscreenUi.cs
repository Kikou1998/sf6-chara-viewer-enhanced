using System.Numerics;
using System.Runtime.InteropServices;
using ImGuiNET;
using Silk.NET.OpenGL;

namespace SF6Viewer.App.Rendering;

/// <summary>
/// Minimal ImGui renderer for the offscreen UI screenshots (--uishot): it owns the ImGui context and the font texture
/// and draws ImGui's draw lists, but takes no input. Only the screenshot mode uses it, so the normal viewer keeps
/// Silk.NET's ImGuiController and its mouse/keyboard handling.
/// </summary>
public sealed unsafe class OffscreenUi : IDisposable
{
    private readonly GL _gl;
    private readonly uint _prog, _vao, _vbo, _ibo;
    private readonly int _texLoc, _projLoc;
    private uint _fontTex;

    private const string VertexShader = """
        #version 330
        layout (location = 0) in vec2 Position;
        layout (location = 1) in vec2 UV;
        layout (location = 2) in vec4 Color;
        uniform mat4 ProjMtx;
        out vec2 Frag_UV;
        out vec4 Frag_Color;
        void main()
        {
            Frag_UV = UV;
            Frag_Color = Color;
            gl_Position = ProjMtx * vec4(Position.xy, 0, 1);
        }
        """;

    private const string FragmentShader = """
        #version 330
        in vec2 Frag_UV;
        in vec4 Frag_Color;
        uniform sampler2D Texture;
        layout (location = 0) out vec4 Out_Color;
        void main()
        {
            Out_Color = Frag_Color * texture(Texture, Frag_UV.st);
        }
        """;

    public OffscreenUi(GL gl, string extraText)
    {
        _gl = gl;
        ImGui.SetCurrentContext(ImGui.CreateContext());
        ImGui.GetIO().NativePtr->IniFilename = null;
        Ui.Theme.Setup(extraText);

        var io = ImGui.GetIO();
        io.Fonts.Build();
        io.Fonts.GetTexDataAsRGBA32(out IntPtr pixels, out int w, out int h);
        var rgba = new byte[w * h * 4];
        Marshal.Copy(pixels, rgba, 0, rgba.Length);
        _fontTex = GlUtil.UploadRgba8(gl, w, h, rgba);
        io.Fonts.SetTexID((IntPtr)_fontTex);
        io.Fonts.ClearTexData();

        _prog = GlUtil.CompileProgram(gl, VertexShader, FragmentShader);
        _texLoc = gl.GetUniformLocation(_prog, "Texture");
        _projLoc = gl.GetUniformLocation(_prog, "ProjMtx");

        _vao = gl.GenVertexArray();
        _vbo = gl.GenBuffer();
        _ibo = gl.GenBuffer();
        gl.BindVertexArray(_vao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        const uint stride = 20;   // ImDrawVert: vec2 pos, vec2 uv, u8x4 color
        gl.EnableVertexAttribArray(0);
        gl.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, stride, (void*)0);
        gl.EnableVertexAttribArray(1);
        gl.VertexAttribPointer(1, 2, VertexAttribPointerType.Float, false, stride, (void*)8);
        gl.EnableVertexAttribArray(2);
        gl.VertexAttribPointer(2, 4, VertexAttribPointerType.UnsignedByte, true, stride, (void*)16);
        gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _ibo);
    }

    public void NewFrame(int width, int height, float dt)
    {
        var io = ImGui.GetIO();
        io.DisplaySize = new Vector2(width, height);
        io.DeltaTime = dt > 0 ? dt : 1f / 60f;
        ImGui.NewFrame();
    }

    public void Render(int width, int height)
    {
        ImGui.Render();
        var dd = ImGui.GetDrawData();
        if (dd.CmdListsCount == 0) return;

        var gl = _gl;
        gl.Viewport(0, 0, (uint)width, (uint)height);
        gl.Enable(EnableCap.Blend);
        gl.BlendFuncSeparate(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
        gl.Disable(EnableCap.CullFace);
        gl.Disable(EnableCap.DepthTest);
        gl.Disable(EnableCap.StencilTest);
        gl.Enable(EnableCap.ScissorTest);

        float l = dd.DisplayPos.X, r = dd.DisplayPos.X + dd.DisplaySize.X;
        float t = dd.DisplayPos.Y, b = dd.DisplayPos.Y + dd.DisplaySize.Y;
        float* ortho = stackalloc float[16]
        {
            2f / (r - l), 0, 0, 0,
            0, 2f / (t - b), 0, 0,
            0, 0, -1, 0,
            (r + l) / (l - r), (t + b) / (b - t), 0, 1,
        };

        gl.UseProgram(_prog);
        gl.Uniform1(_texLoc, 0);
        gl.UniformMatrix4(_projLoc, 1, false, ortho);
        gl.BindVertexArray(_vao);

        Vector2 clipOff = dd.DisplayPos;
        Vector2 clipScale = dd.FramebufferScale;
        for (int n = 0; n < dd.CmdListsCount; n++)
        {
            var list = dd.CmdLists[n];
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
            gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(list.VtxBuffer.Size * sizeof(ImDrawVert)), (void*)list.VtxBuffer.Data, BufferUsageARB.StreamDraw);
            gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _ibo);
            gl.BufferData(BufferTargetARB.ElementArrayBuffer, (nuint)(list.IdxBuffer.Size * sizeof(ushort)), (void*)list.IdxBuffer.Data, BufferUsageARB.StreamDraw);

            for (int i = 0; i < list.CmdBuffer.Size; i++)
            {
                var cmd = list.CmdBuffer[i];
                if (cmd.UserCallback != IntPtr.Zero) continue;
                Vector4 cr = cmd.ClipRect;
                int x = (int)((cr.X - clipOff.X) * clipScale.X), y = (int)((cr.Y - clipOff.Y) * clipScale.Y);
                int z = (int)((cr.Z - clipOff.X) * clipScale.X), w2 = (int)((cr.W - clipOff.Y) * clipScale.Y);
                if (z <= x || w2 <= y) continue;
                gl.Scissor(x, height - w2, (uint)(z - x), (uint)(w2 - y));
                gl.BindTexture(TextureTarget.Texture2D, (uint)cmd.TextureId);
                gl.DrawElementsBaseVertex(PrimitiveType.Triangles, cmd.ElemCount, DrawElementsType.UnsignedShort,
                    (void*)(cmd.IdxOffset * sizeof(ushort)), (int)cmd.VtxOffset);
            }
        }
        gl.Disable(EnableCap.ScissorTest);
    }

    public void Dispose()
    {
        var gl = _gl;
        gl.DeleteBuffer(_vbo);
        gl.DeleteBuffer(_ibo);
        gl.DeleteVertexArray(_vao);
        gl.DeleteProgram(_prog);
        if (_fontTex != 0) gl.DeleteTexture(_fontTex);
        ImGui.DestroyContext();
    }
}
