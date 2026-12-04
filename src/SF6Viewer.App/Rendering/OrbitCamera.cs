using System.Numerics;

namespace SF6Viewer.App.Rendering;

/// <summary>Orbit camera: left drag orbits, right drag pans, wheel zooms. Reload never resets it.</summary>
public sealed class OrbitCamera
{
    public Vector3 Target = new(0, 1.0f, 0);
    public float Yaw = 0f;
    public float Pitch = 0.15f;
    public float Distance = 3.5f;
    public float FovY = MathF.PI / 4f;
    public const float MinDistance = 0.02f;   // lets you zoom right up to texture seams

    public Vector3 Position => Target + Distance * new Vector3(
        MathF.Cos(Pitch) * MathF.Sin(Yaw), MathF.Sin(Pitch), MathF.Cos(Pitch) * MathF.Cos(Yaw));

    /// <summary>Mirror the picture left-right (desktop pet facing the other way). Shading stays in world space.</summary>
    public bool Mirror;

    public Matrix4x4 View => Mirror
        ? Matrix4x4.CreateLookAt(Position, Target, Vector3.UnitY) * Matrix4x4.CreateScale(-1, 1, 1)
        : Matrix4x4.CreateLookAt(Position, Target, Vector3.UnitY);

    /// <summary>Moves the picture's center sideways, in NDC units (the viewer's side panel covers the left of the window)</summary>
    public float ShiftX;

    public Matrix4x4 Projection(float aspect)
    {
        var p = Matrix4x4.CreatePerspectiveFieldOfView(FovY, aspect, MathF.Max(0.001f, Distance * 0.01f), 500f);
        p.M31 -= ShiftX;   // clip.x += -z * ShiftX → ndc.x += ShiftX (w = -z)
        return p;
    }

    public void Orbit(float dx, float dy)
    {
        Yaw -= dx * 0.008f;
        Pitch = Math.Clamp(Pitch + dy * 0.008f, -1.55f, 1.55f);
    }

    public void Pan(float dx, float dy)
    {
        var fwd = Vector3.Normalize(Target - Position);
        var right = Vector3.Normalize(Vector3.Cross(fwd, Vector3.UnitY));
        var up = Vector3.Cross(right, fwd);
        float s = Distance * 0.0015f;
        Target += (-dx * right + dy * up) * s;
    }

    public void Zoom(float wheel) => Distance = MathF.Max(MinDistance, Distance * MathF.Pow(0.88f, wheel));
}
