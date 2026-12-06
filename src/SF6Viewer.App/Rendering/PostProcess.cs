using System.Numerics;
using Silk.NET.OpenGL;

namespace SF6Viewer.App.Rendering;

public sealed record PostSettings(bool Ao, float AoStrength, float AoRadius, float Bloom, float Exposure, int Tonemap, float Vignette, Vector3 Background, bool Transparent = false,
    int BgMode = 0, Vector3 BgTop = default, Vector3 BgBottom = default, bool BgImageOn = false, uint BgTexture = 0,
    float BgBrightness = 1f, float BgHorizon = 0f, float BgFitX = 1f, float BgFitY = 1f);

/// <summary>
/// HDR scene buffer (4x MSAA) and the effects applied when it is shown: screen-space ambient occlusion, bloom,
/// exposure, filmic tone mapping and vignette. Usage: <see cref="Begin"/>, draw the scene in linear HDR, <see cref="End"/>.
/// </summary>
public sealed unsafe class PostProcess : IDisposable
{
    private const int BloomLevels = 5;
    private readonly GL _gl;
    private readonly uint _vao, _aoProg, _blurProg, _downProg, _upProg, _compProg;
    private int _w, _h;
    private uint _msFbo, _msColor, _msDepth;
    private uint _resFbo, _hdrTex, _depthTex;
    private uint _aoFbo, _aoTex, _aoBlurFbo, _aoBlurTex;
    private readonly uint[] _bloomFbo = new uint[BloomLevels], _bloomTex = new uint[BloomLevels];
    private readonly (int w, int h)[] _bloomSize = new (int, int)[BloomLevels];

    private const string FullscreenVs = """
        #version 330 core
        out vec2 vUv;
        void main() {
            vec2 p = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2);
            vUv = p;
            gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
        }
        """;

    public PostProcess(GL gl)
    {
        _gl = gl;
        _vao = gl.GenVertexArray();

        _aoProg = GlUtil.CompileProgram(gl, FullscreenVs, """
            #version 330 core
            in vec2 vUv; out vec4 o;
            uniform sampler2D uDepth;
            uniform mat4 uProj, uInvProj;
            uniform float uRadius;
            vec3 viewPos(vec2 uv) {
                float d = texture(uDepth, uv).r;
                vec4 p = uInvProj * vec4(uv * 2.0 - 1.0, d * 2.0 - 1.0, 1.0);
                return p.xyz / p.w;
            }
            float hash(vec2 p) { return fract(sin(dot(p, vec2(12.9898, 78.233))) * 43758.5453); }
            void main() {
                float d = texture(uDepth, vUv).r;
                if (d >= 1.0) { o = vec4(1.0); return; }
                vec3 P = viewPos(vUv);
                vec3 N = normalize(cross(dFdx(P), dFdy(P)));
                if (dot(N, -P) < 0.0) N = -N;
                float occ = 0.0;
                const int COUNT = 16;
                float rot = hash(gl_FragCoord.xy) * 6.2831;
                for (int i = 0; i < COUNT; i++) {
                    // Spiral of directions in the hemisphere around N, spread at several distances
                    float fi = float(i) + 0.5;
                    float z = fi / float(COUNT);
                    float a = fi * 2.39996 + rot;
                    float r = sqrt(1.0 - z * z);
                    vec3 dir = vec3(cos(a) * r, sin(a) * r, z);
                    vec3 up = abs(N.y) < 0.99 ? vec3(0, 1, 0) : vec3(1, 0, 0);
                    vec3 T = normalize(cross(up, N)), B = cross(N, T);
                    vec3 h = T * dir.x + B * dir.y + N * dir.z;
                    float scale = mix(0.15, 1.0, hash(vec2(fi, rot)) );
                    vec3 S = P + h * uRadius * scale;
                    vec4 c = uProj * vec4(S, 1.0);
                    vec2 suv = c.xy / c.w * 0.5 + 0.5;
                    if (suv.x < 0.0 || suv.y < 0.0 || suv.x > 1.0 || suv.y > 1.0) continue;
                    float sz = viewPos(suv).z;
                    float range = smoothstep(0.0, 1.0, uRadius / max(abs(P.z - sz), 1e-4));
                    occ += (sz >= S.z + 0.004 ? 1.0 : 0.0) * range;
                }
                o = vec4(vec3(1.0 - occ / float(COUNT)), 1.0);
            }
            """);

        _blurProg = GlUtil.CompileProgram(gl, FullscreenVs, """
            #version 330 core
            in vec2 vUv; out vec4 o;
            uniform sampler2D uSrc;
            void main() {
                vec2 t = 1.0 / vec2(textureSize(uSrc, 0));
                float s = 0.0;
                for (int x = -2; x <= 1; x++) for (int y = -2; y <= 1; y++) s += texture(uSrc, vUv + (vec2(x, y) + 0.5) * t).r;
                o = vec4(vec3(s / 16.0), 1.0);
            }
            """);

        _downProg = GlUtil.CompileProgram(gl, FullscreenVs, """
            #version 330 core
            in vec2 vUv; out vec4 o;
            uniform sampler2D uSrc;
            uniform bool uPrefilter;
            void main() {
                vec2 t = 1.0 / vec2(textureSize(uSrc, 0));
                vec3 c = (texture(uSrc, vUv + vec2(-t.x, -t.y)).rgb + texture(uSrc, vUv + vec2(t.x, -t.y)).rgb
                        + texture(uSrc, vUv + vec2(-t.x, t.y)).rgb + texture(uSrc, vUv + vec2(t.x, t.y)).rgb) * 0.25;
                if (uPrefilter) {
                    // Only the bright part glows (soft knee around 1.0)
                    float l = max(c.r, max(c.g, c.b));
                    float k = clamp(l - 0.6, 0.0, 0.8);
                    float w = max(k * k / 3.2, l - 1.0) / max(l, 1e-4);
                    c *= w;
                }
                o = vec4(min(c, vec3(64.0)), 1.0);
            }
            """);

        _upProg = GlUtil.CompileProgram(gl, FullscreenVs, """
            #version 330 core
            in vec2 vUv; out vec4 o;
            uniform sampler2D uSrc;
            void main() {
                vec2 t = 1.0 / vec2(textureSize(uSrc, 0));
                vec3 c = texture(uSrc, vUv).rgb * 4.0;
                c += (texture(uSrc, vUv + vec2(t.x, 0)).rgb + texture(uSrc, vUv - vec2(t.x, 0)).rgb
                    + texture(uSrc, vUv + vec2(0, t.y)).rgb + texture(uSrc, vUv - vec2(0, t.y)).rgb) * 2.0;
                c += texture(uSrc, vUv + t).rgb + texture(uSrc, vUv - t).rgb
                   + texture(uSrc, vUv + vec2(t.x, -t.y)).rgb + texture(uSrc, vUv + vec2(-t.x, t.y)).rgb;
                o = vec4(c / 16.0, 1.0);
            }
            """);

        _compProg = GlUtil.CompileProgram(gl, FullscreenVs, """
            #version 330 core
            in vec2 vUv; out vec4 o;
            uniform sampler2D uHdr, uDepth, uAo, uBloom, uBgImage;
            uniform bool uAoOn, uBgImageOn;
            uniform float uAoStrength, uBloomStrength, uExposure, uVignette;
            uniform int uTonemap;
            uniform vec3 uBackground;
            uniform int uBgMode;               // 0 solid, 1 gradient, 2 picture
            uniform vec3 uBgTop, uBgBottom;
            uniform float uBgBrightness, uBgHorizon;
            uniform vec2 uBgFit;               // cover-fit of the picture, in UV units
            uniform bool uTransparent;   // desktop pet: alpha = model coverage, output premultiplied
            vec3 aces(vec3 x) {   // Narkowicz ACES fit
                return clamp(x * (2.51 * x + 0.03) / (x * (2.43 * x + 0.59) + 0.14), 0.0, 1.0);
            }
            vec3 Backdrop() {
                if (uBgMode == 1)
                    return mix(uBgBottom, uBgTop, smoothstep(0.0, 1.0, vUv.y));
                if (uBgMode == 2 && uBgImageOn) {
                    vec2 uv = (vUv - 0.5) * uBgFit + 0.5;
                    vec3 c = texture(uBgImage, uv).rgb * uBgBrightness;
                    if (uBgHorizon > 0.001)
                        c = mix(c, uBgBottom, 1.0 - smoothstep(0.0, uBgHorizon, vUv.y));
                    return c;
                }
                return uBackground;
            }
            void main() {
                float d = texture(uDepth, vUv).r;
                vec4 hdr = texture(uHdr, vUv);
                vec3 c = hdr.rgb;
                float a = 1.0;
                if (uTransparent) {
                    a = clamp(hdr.a, 0.0, 1.0);
                    if (a < 0.004) { o = vec4(0.0); return; }
                    c /= a;          // edges were averaged with the empty (black) background
                    d = 0.0;
                }
                vec3 bloom = texture(uBloom, vUv).rgb * uBloomStrength;
                vec3 outc;
                if (d >= 1.0) {
                    outc = Backdrop() + bloom;            // the backdrop is shown as it is (no tone mapping)
                } else {
                    if (uAoOn) c *= mix(1.0, texture(uAo, vUv).r, uAoStrength);
                    c = (c + bloom) * uExposure;
                    if (uTonemap == 0) c = aces(c * 0.8);
                    else c = c / (1.0 + c * 0.35) * 1.12;
                    outc = pow(clamp(c, 0.0, 1.0), vec3(1.0 / 2.2));
                }
                vec2 v = vUv - 0.5;
                outc *= 1.0 - uVignette * smoothstep(0.25, 0.85, dot(v, v) * 2.0);
                o = uTransparent ? vec4(outc * a, a) : vec4(outc, 1.0);
            }
            """);
        gl.UseProgram(_compProg);
        gl.Uniform1(gl.GetUniformLocation(_compProg, "uHdr"), 0);
        gl.Uniform1(gl.GetUniformLocation(_compProg, "uDepth"), 1);
        gl.Uniform1(gl.GetUniformLocation(_compProg, "uAo"), 2);
        gl.Uniform1(gl.GetUniformLocation(_compProg, "uBloom"), 3);
        gl.Uniform1(gl.GetUniformLocation(_compProg, "uBgImage"), 4);
    }

    private void Resize(int w, int h)
    {
        if (w == _w && h == _h) return;
        DeleteTargets();
        _w = w; _h = h;
        var gl = _gl;

        _msFbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _msFbo);
        _msColor = gl.GenRenderbuffer();
        gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _msColor);
        gl.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, 4, InternalFormat.Rgba16f, (uint)w, (uint)h);
        gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, _msColor);
        _msDepth = gl.GenRenderbuffer();
        gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _msDepth);
        gl.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, 4, InternalFormat.DepthComponent24, (uint)w, (uint)h);
        gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, RenderbufferTarget.Renderbuffer, _msDepth);

        _resFbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _resFbo);
        _hdrTex = Tex(w, h, InternalFormat.Rgba16f, PixelFormat.Rgba, PixelType.Float);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _hdrTex, 0);
        _depthTex = Tex(w, h, InternalFormat.DepthComponent24, PixelFormat.DepthComponent, PixelType.UnsignedInt, nearest: true);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, TextureTarget.Texture2D, _depthTex, 0);

        int hw = Math.Max(1, w / 2), hh = Math.Max(1, h / 2);
        (_aoFbo, _aoTex) = ColorTarget(hw, hh, InternalFormat.R8, PixelFormat.Red, PixelType.UnsignedByte);
        (_aoBlurFbo, _aoBlurTex) = ColorTarget(hw, hh, InternalFormat.R8, PixelFormat.Red, PixelType.UnsignedByte);
        int bw = hw, bh = hh;
        for (int i = 0; i < BloomLevels; i++)
        {
            _bloomSize[i] = (bw, bh);
            (_bloomFbo[i], _bloomTex[i]) = ColorTarget(bw, bh, InternalFormat.Rgba16f, PixelFormat.Rgba, PixelType.Float);
            bw = Math.Max(1, bw / 2); bh = Math.Max(1, bh / 2);
        }
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
    }

    private uint Tex(int w, int h, InternalFormat fmt, PixelFormat pf, PixelType pt, bool nearest = false)
    {
        uint t = _gl.GenTexture();
        _gl.BindTexture(TextureTarget.Texture2D, t);
        _gl.TexImage2D(TextureTarget.Texture2D, 0, fmt, (uint)w, (uint)h, 0, pf, pt, null);
        var filter = nearest ? (int)TextureMinFilter.Nearest : (int)TextureMinFilter.Linear;
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, filter);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, filter);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        return t;
    }

    private (uint fbo, uint tex) ColorTarget(int w, int h, InternalFormat fmt, PixelFormat pf, PixelType pt)
    {
        uint fbo = _gl.GenFramebuffer();
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
        uint tex = Tex(w, h, fmt, pf, pt);
        _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, tex, 0);
        return (fbo, tex);
    }

    /// <summary>Binds the HDR scene buffer and clears it; draw the scene with linear (not tone-mapped) output next.</summary>
    public void Begin(int w, int h, Vector3 backgroundLinear, bool transparent = false)
    {
        Resize(w, h);
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _msFbo);
        _gl.Viewport(0, 0, (uint)w, (uint)h);
        if (transparent) _gl.ClearColor(0, 0, 0, 0);
        else _gl.ClearColor(backgroundLinear.X, backgroundLinear.Y, backgroundLinear.Z, 1f);
        _gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
    }

    /// <summary>Resolves the scene, runs the effects and writes the final image to <paramref name="target"/>.</summary>
    public void End(uint target, Matrix4x4 projection, PostSettings s)
    {
        var gl = _gl;
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _msFbo);
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _resFbo);
        gl.BlitFramebuffer(0, 0, _w, _h, 0, 0, _w, _h, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        gl.BlitFramebuffer(0, 0, _w, _h, 0, 0, _w, _h, ClearBufferMask.DepthBufferBit, BlitFramebufferFilter.Nearest);

        gl.Disable(EnableCap.DepthTest);
        gl.Disable(EnableCap.Blend);
        gl.Disable(EnableCap.CullFace);
        gl.BindVertexArray(_vao);
        int hw = _bloomSize[0].w, hh = _bloomSize[0].h;

        if (s.Ao)
        {
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, _aoFbo);
            gl.Viewport(0, 0, (uint)hw, (uint)hh);
            gl.UseProgram(_aoProg);
            Matrix4x4.Invert(projection, out var inv);
            gl.UniformMatrix4(gl.GetUniformLocation(_aoProg, "uProj"), 1, false, (float*)&projection);
            gl.UniformMatrix4(gl.GetUniformLocation(_aoProg, "uInvProj"), 1, false, (float*)&inv);
            gl.Uniform1(gl.GetUniformLocation(_aoProg, "uRadius"), s.AoRadius);
            BindTex(0, _depthTex);
            gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, _aoBlurFbo);
            gl.UseProgram(_blurProg);
            BindTex(0, _aoTex);
            gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
        }

        if (s.Bloom > 0)
        {
            gl.UseProgram(_downProg);
            int pre = gl.GetUniformLocation(_downProg, "uPrefilter");
            uint src = _hdrTex;
            for (int i = 0; i < BloomLevels; i++)
            {
                gl.BindFramebuffer(FramebufferTarget.Framebuffer, _bloomFbo[i]);
                gl.Viewport(0, 0, (uint)_bloomSize[i].w, (uint)_bloomSize[i].h);
                gl.Uniform1(pre, i == 0 ? 1 : 0);
                BindTex(0, src);
                gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
                src = _bloomTex[i];
            }
            gl.UseProgram(_upProg);
            gl.Enable(EnableCap.Blend);
            gl.BlendFunc(BlendingFactor.One, BlendingFactor.One);
            for (int i = BloomLevels - 1; i > 0; i--)
            {
                gl.BindFramebuffer(FramebufferTarget.Framebuffer, _bloomFbo[i - 1]);
                gl.Viewport(0, 0, (uint)_bloomSize[i - 1].w, (uint)_bloomSize[i - 1].h);
                BindTex(0, _bloomTex[i]);
                gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
            }
            gl.Disable(EnableCap.Blend);
        }

        gl.BindFramebuffer(FramebufferTarget.Framebuffer, target);
        gl.Viewport(0, 0, (uint)_w, (uint)_h);
        gl.UseProgram(_compProg);
        gl.Uniform1(gl.GetUniformLocation(_compProg, "uAoOn"), s.Ao ? 1 : 0);
        gl.Uniform1(gl.GetUniformLocation(_compProg, "uAoStrength"), s.AoStrength);
        gl.Uniform1(gl.GetUniformLocation(_compProg, "uBloomStrength"), s.Bloom);
        gl.Uniform1(gl.GetUniformLocation(_compProg, "uExposure"), s.Exposure);
        gl.Uniform1(gl.GetUniformLocation(_compProg, "uVignette"), s.Vignette);
        gl.Uniform1(gl.GetUniformLocation(_compProg, "uTonemap"), s.Tonemap);
        gl.Uniform3(gl.GetUniformLocation(_compProg, "uBackground"), s.Background.X, s.Background.Y, s.Background.Z);
        gl.Uniform1(gl.GetUniformLocation(_compProg, "uBgMode"), s.BgMode);
        gl.Uniform3(gl.GetUniformLocation(_compProg, "uBgTop"), s.BgTop.X, s.BgTop.Y, s.BgTop.Z);
        gl.Uniform3(gl.GetUniformLocation(_compProg, "uBgBottom"), s.BgBottom.X, s.BgBottom.Y, s.BgBottom.Z);
        gl.Uniform1(gl.GetUniformLocation(_compProg, "uBgImageOn"), s.BgImageOn ? 1 : 0);
        gl.Uniform1(gl.GetUniformLocation(_compProg, "uBgBrightness"), s.BgBrightness);
        gl.Uniform1(gl.GetUniformLocation(_compProg, "uBgHorizon"), s.BgHorizon);
        gl.Uniform2(gl.GetUniformLocation(_compProg, "uBgFit"), s.BgFitX, s.BgFitY);
        gl.Uniform1(gl.GetUniformLocation(_compProg, "uTransparent"), s.Transparent ? 1 : 0);
        BindTex(0, _hdrTex);
        BindTex(1, _depthTex);
        BindTex(2, _aoBlurTex);
        BindTex(3, _bloomTex[0]);
        if (s.BgImageOn) BindTex(4, s.BgTexture);
        if (s.Bloom <= 0)
        {
            // No bloom this frame: make sure the bloom texture is black
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, _bloomFbo[0]);
            gl.ClearColor(0, 0, 0, 1);
            gl.Clear(ClearBufferMask.ColorBufferBit);
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, target);
        }
        gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
        gl.BindVertexArray(0);
        gl.ActiveTexture(TextureUnit.Texture0);
        gl.Enable(EnableCap.DepthTest);
    }

    /// <summary>Highest scene coverage (0..1) in a square around a pixel of the last frame (GL coordinates, y up).</summary>
    public float CoverageAt(int x, int y, int radius)
    {
        if (_w == 0) return 0;
        int x0 = Math.Clamp(x - radius, 0, _w - 1), y0 = Math.Clamp(y - radius, 0, _h - 1);
        int x1 = Math.Clamp(x + radius, 0, _w - 1), y1 = Math.Clamp(y + radius, 0, _h - 1);
        int w = x1 - x0 + 1, h = y1 - y0 + 1;
        var px = new float[w * h * 4];
        _gl.GetInteger(GetPName.ReadFramebufferBinding, out int prev);
        _gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _resFbo);
        fixed (float* p = px) _gl.ReadPixels(x0, y0, (uint)w, (uint)h, PixelFormat.Rgba, PixelType.Float, p);
        _gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, (uint)prev);
        float best = 0;
        for (int i = 3; i < px.Length; i += 4) best = MathF.Max(best, px[i]);
        return best;
    }

    private void BindTex(int unit, uint tex)
    {
        _gl.ActiveTexture(TextureUnit.Texture0 + unit);
        _gl.BindTexture(TextureTarget.Texture2D, tex);
    }

    private void DeleteTargets()
    {
        if (_w == 0) return;
        _gl.DeleteFramebuffer(_msFbo); _gl.DeleteRenderbuffer(_msColor); _gl.DeleteRenderbuffer(_msDepth);
        _gl.DeleteFramebuffer(_resFbo); _gl.DeleteTexture(_hdrTex); _gl.DeleteTexture(_depthTex);
        _gl.DeleteFramebuffer(_aoFbo); _gl.DeleteTexture(_aoTex); _gl.DeleteFramebuffer(_aoBlurFbo); _gl.DeleteTexture(_aoBlurTex);
        for (int i = 0; i < BloomLevels; i++) { _gl.DeleteFramebuffer(_bloomFbo[i]); _gl.DeleteTexture(_bloomTex[i]); }
        _w = _h = 0;
    }

    public void Dispose()
    {
        DeleteTargets();
        _gl.DeleteVertexArray(_vao);
        foreach (var p in new[] { _aoProg, _blurProg, _downProg, _upProg, _compProg }) _gl.DeleteProgram(p);
    }
}
