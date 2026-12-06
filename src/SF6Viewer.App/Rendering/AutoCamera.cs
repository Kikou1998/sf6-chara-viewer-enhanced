using System.Numerics;

namespace SF6Viewer.App.Rendering;

/// <summary>
/// Camera helper for watching motions: keeps the character in the middle of the view and, optionally, turns around it.
/// It only drives <see cref="OrbitCamera.Target"/> and <see cref="OrbitCamera.Yaw"/>, so zoom and the rest of the viewer
/// work as before; dragging the mouse pauses the automatic turn while the button is held.
/// </summary>
public sealed class AutoCamera
{
    /// <summary>Master switch: follow the character (and turn around it when <see cref="Orbit"/> is set)</summary>
    public bool Enabled;
    /// <summary>Turn around the character while a motion plays</summary>
    public bool Orbit = true;
    /// <summary>Sweep back and forth instead of going round and round</summary>
    public bool PingPong;
    /// <summary>Degrees per second</summary>
    public float OrbitSpeed = 18f;
    /// <summary>How quickly the camera target catches the character (1/s)</summary>
    public float FollowSpeed = 5f;

    private float _dir = 1f;
    private float _sweep;
    private const float SweepLimit = MathF.PI * 0.75f;   // ping-pong: ±135° from where the turn started

    /// <summary>Where to point the camera: the middle of the body, between the hip and the head bones.</summary>
    public static Vector3 Focus(Skeleton skeleton, Vector3 boundsMin, Vector3 boundsMax)
    {
        if (!skeleton.IsEmpty && skeleton.World.Length > 0)
        {
            int hip = skeleton.IndexOf("C_Hip"), head = skeleton.IndexOf("C_Head");
            if (hip >= 0 && head >= 0)
                return Vector3.Lerp(skeleton.World[hip].Translation, skeleton.World[head].Translation, 0.5f);
            if (hip >= 0) return skeleton.World[hip].Translation;
            if (head >= 0) return skeleton.World[head].Translation;
        }
        return (boundsMin + boundsMax) * 0.5f;
    }

    /// <param name="userDragging">The user is turning the view right now: don't add to the yaw this frame</param>
    public void Update(float dt, OrbitCamera camera, Vector3 focus, bool userDragging)
    {
        if (!Enabled || dt <= 0f) return;

        // Framerate independent smoothing: the target glides after the character instead of snapping to it
        float k = 1f - MathF.Exp(-FollowSpeed * dt);
        camera.Target = Vector3.Lerp(camera.Target, focus, k);

        if (!Orbit || userDragging) return;
        float step = OrbitSpeed * MathF.PI / 180f * dt * _dir;
        if (PingPong)
        {
            _sweep += step;
            if (_sweep > SweepLimit) { _sweep = SweepLimit; _dir = -1f; }
            else if (_sweep < -SweepLimit) { _sweep = -SweepLimit; _dir = 1f; }
        }
        camera.Yaw += step;
    }

    /// <summary>Start a new sweep from the current angle (used when a different motion is picked).</summary>
    public void ResetSweep() => _sweep = 0f;
}
