using System.Numerics;
using Silk.NET.OpenGL;

namespace SF6Viewer.App.Rendering;

/// <summary>Ground grid: confirms the camera works and gives a sense of scale (1 line = 0.5 m).</summary>
public sealed unsafe class GridRenderer : IDisposable
{
    private readonly GL _gl;
    private readonly uint _vao, _vbo, _prog;
    private readonly int _vertexCount, _uVp, _uLinear;

    public GridRenderer(GL gl)
    {
        _gl = gl;
        var v = new List<float>();
        const int n = 10; const float step = 0.5f;
        for (int i = -n; i <= n; i++)
        {
            float t = i * step, e = n * step;
            var c = i == 0 ? new Vector3(0.55f) : new Vector3(0.28f);
            v.AddRange([t, 0, -e, c.X, c.Y, c.Z, t, 0, e, c.X, c.Y, c.Z]);
            v.AddRange([-e, 0, t, c.X, c.Y, c.Z, e, 0, t, c.X, c.Y, c.Z]);
        }
        _vertexCount = v.Count / 6;

        _vao = gl.GenVertexArray(); gl.BindVertexArray(_vao);
        _vbo = gl.GenBuffer(); gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        var arr = v.ToArray();
        fixed (float* p = arr) gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(arr.Length * 4), p, BufferUsageARB.StaticDraw);
        gl.EnableVertexAttribArray(0); gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 24, (void*)0);
        gl.EnableVertexAttribArray(1); gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, 24, (void*)12);
        gl.BindVertexArray(0);

        _prog = GlUtil.CompileProgram(gl, """
            #version 330 core
            layout(location=0) in vec3 aPos; layout(location=1) in vec3 aCol;
            uniform mat4 uVP; out vec3 vCol;
            void main(){ vCol = aCol; gl_Position = uVP * vec4(aPos, 1.0); }
            """, """
            #version 330 core
            in vec3 vCol; out vec4 o;
            uniform bool uLinear;
            void main(){ o = vec4(uLinear ? pow(vCol, vec3(2.2)) : vCol, 1.0); }
            """);
        _uVp = gl.GetUniformLocation(_prog, "uVP");
        _uLinear = gl.GetUniformLocation(_prog, "uLinear");
    }

    /// <param name="linear">Output linear color (HDR scene buffer) instead of display color</param>
    public void Draw(Matrix4x4 viewProj, bool linear = false)
    {
        _gl.UseProgram(_prog);
        _gl.Uniform1(_uLinear, linear ? 1 : 0);
        // System.Numerics uses row vectors; without a transpose, GLSL's uVP * v gives the same result.
        _gl.UniformMatrix4(_uVp, 1, false, (float*)&viewProj);
        _gl.BindVertexArray(_vao);
        _gl.DrawArrays(PrimitiveType.Lines, 0, (uint)_vertexCount);
    }

    public void Dispose()
    {
        _gl.DeleteBuffer(_vbo); _gl.DeleteVertexArray(_vao); _gl.DeleteProgram(_prog);
    }
}
