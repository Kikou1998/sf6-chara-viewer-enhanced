using System.Numerics;

namespace SF6Viewer.Formats.Tex;

/// <summary>
/// A fast BC7 encoder that uses only mode 6 (one RGBA line per block, 4-bit indices). Each block takes a few microseconds,
/// so a 4K texture encodes in about a second. That's well over 50x faster than a full BC7 search, and close in quality
/// for smooth, painted surfaces.
/// </summary>
public static class Bc7Mode6
{
    private static readonly int[] Weights = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

    /// <summary>Encodes 16 RGBA pixels (row-major, 64 bytes) into one 16-byte BC7 block</summary>
    public static void EncodeBlock(ReadOnlySpan<byte> px, Span<byte> block)
    {
        Span<Vector4> p = stackalloc Vector4[16];
        var mean = Vector4.Zero;
        for (int i = 0; i < 16; i++) { p[i] = new Vector4(px[i * 4], px[i * 4 + 1], px[i * 4 + 2], px[i * 4 + 3]); mean += p[i]; }
        mean /= 16f;

        // Principal axis by power iteration on the covariance
        float c00 = 0, c01 = 0, c02 = 0, c03 = 0, c11 = 0, c12 = 0, c13 = 0, c22 = 0, c23 = 0, c33 = 0;
        for (int i = 0; i < 16; i++)
        {
            var d = p[i] - mean;
            c00 += d.X * d.X; c01 += d.X * d.Y; c02 += d.X * d.Z; c03 += d.X * d.W;
            c11 += d.Y * d.Y; c12 += d.Y * d.Z; c13 += d.Y * d.W; c22 += d.Z * d.Z; c23 += d.Z * d.W; c33 += d.W * d.W;
        }
        var axis = new Vector4(1, 1, 1, 0.5f);
        for (int it = 0; it < 6; it++)
        {
            var n = new Vector4(
                c00 * axis.X + c01 * axis.Y + c02 * axis.Z + c03 * axis.W,
                c01 * axis.X + c11 * axis.Y + c12 * axis.Z + c13 * axis.W,
                c02 * axis.X + c12 * axis.Y + c22 * axis.Z + c23 * axis.W,
                c03 * axis.X + c13 * axis.Y + c23 * axis.Z + c33 * axis.W);
            float len = n.Length();
            if (len < 1e-6f) break;
            axis = n / len;
        }
        float lo = float.MaxValue, hi = float.MinValue;
        for (int i = 0; i < 16; i++) { float t = Vector4.Dot(p[i] - mean, axis); lo = MathF.Min(lo, t); hi = MathF.Max(hi, t); }
        var e0 = mean + axis * lo;
        var e1 = mean + axis * hi;

        Span<int> idx = stackalloc int[16];
        Quantize(e0, out var q0, out int p0);
        Quantize(e1, out var q1, out int p1);
        float err = Fit(p, q0, p0, q1, p1, idx);

        // One least-squares refinement of the endpoints from the chosen indices
        float aa = 0, ab = 0, bb = 0; Vector4 ax = Vector4.Zero, bx = Vector4.Zero;
        for (int i = 0; i < 16; i++)
        {
            float w = Weights[idx[i]] / 64f, a = 1 - w;
            aa += a * a; ab += a * w; bb += w * w; ax += p[i] * a; bx += p[i] * w;
        }
        float det = aa * bb - ab * ab;
        if (MathF.Abs(det) > 1e-6f)
        {
            var r0 = (ax * bb - bx * ab) / det;
            var r1 = (bx * aa - ax * ab) / det;
            Quantize(r0, out var s0, out int sp0);
            Quantize(r1, out var s1, out int sp1);
            Span<int> idx2 = stackalloc int[16];
            float err2 = Fit(p, s0, sp0, s1, sp1, idx2);
            if (err2 < err) { q0 = s0; p0 = sp0; q1 = s1; p1 = sp1; idx2.CopyTo(idx); }
        }

        // The first pixel's index has an implied top bit of 0: swap the endpoints if needed
        if (idx[0] >= 8)
        {
            (q0, q1) = (q1, q0); (p0, p1) = (p1, p0);
            for (int i = 0; i < 16; i++) idx[i] = 15 - idx[i];
        }
        Pack(block, q0, p0, q1, p1, idx);
    }

    private static void Quantize(Vector4 c, out (int r, int g, int b, int a) q, out int pbit)
    {
        c = Vector4.Clamp(c, Vector4.Zero, new Vector4(255));
        (int, int, int, int) best = default; int bestP = 0; float bestErr = float.MaxValue;
        for (int pb = 0; pb < 2; pb++)
        {
            int Q(float v) => Math.Clamp((int)MathF.Round((v - pb) / 2f), 0, 127);
            var t = (Q(c.X), Q(c.Y), Q(c.Z), Q(c.W));
            float E(int q7, float v) { float d = (q7 << 1 | pb) - v; return d * d; }
            float e = E(t.Item1, c.X) + E(t.Item2, c.Y) + E(t.Item3, c.Z) + E(t.Item4, c.W);
            if (e < bestErr) { bestErr = e; best = t; bestP = pb; }
        }
        q = best; pbit = bestP;
    }

    private static float Fit(ReadOnlySpan<Vector4> p, (int r, int g, int b, int a) q0, int p0, (int r, int g, int b, int a) q1, int p1, Span<int> idx)
    {
        var a = new Vector4(q0.r << 1 | p0, q0.g << 1 | p0, q0.b << 1 | p0, q0.a << 1 | p0);
        var b = new Vector4(q1.r << 1 | p1, q1.g << 1 | p1, q1.b << 1 | p1, q1.a << 1 | p1);
        Span<Vector4> pal = stackalloc Vector4[16];
        for (int k = 0; k < 16; k++)
        {
            int w = Weights[k];
            pal[k] = new Vector4(
                ((64 - w) * (int)a.X + w * (int)b.X + 32) >> 6, ((64 - w) * (int)a.Y + w * (int)b.Y + 32) >> 6,
                ((64 - w) * (int)a.Z + w * (int)b.Z + 32) >> 6, ((64 - w) * (int)a.W + w * (int)b.W + 32) >> 6);
        }
        float total = 0;
        for (int i = 0; i < 16; i++)
        {
            int bi = 0; float be = float.MaxValue;
            for (int k = 0; k < 16; k++)
            {
                float e = Vector4.DistanceSquared(p[i], pal[k]);
                if (e < be) { be = e; bi = k; }
            }
            idx[i] = bi; total += be;
        }
        return total;
    }

    private static void Pack(Span<byte> block, (int r, int g, int b, int a) q0, int p0, (int r, int g, int b, int a) q1, int p1, ReadOnlySpan<int> idx)
    {
        UInt128 v = 0;
        int bit = 0;
        void Put(int value, int bits) { v |= (UInt128)(uint)value << bit; bit += bits; }
        Put(1 << 6, 7);                                // mode 6: six 0 bits, then a 1
        Put(q0.r, 7); Put(q1.r, 7); Put(q0.g, 7); Put(q1.g, 7);
        Put(q0.b, 7); Put(q1.b, 7); Put(q0.a, 7); Put(q1.a, 7);
        Put(p0, 1); Put(p1, 1);
        Put(idx[0], 3);
        for (int i = 1; i < 16; i++) Put(idx[i], 4);
        for (int i = 0; i < 16; i++) block[i] = (byte)(v >> (i * 8));
    }
}
