using System.Text.Json;

namespace SF6Viewer.App.Ui;

public sealed class ViewerSettings
{
    public string GameRoot { get; set; } = "";
    /// <summary>"auto", "zh" or "en"</summary>
    public string Language { get; set; } = "auto";
    public string LastTexPath { get; set; } = "";
    public string LastManualMesh { get; set; } = "";
    public int LastCharacter { get; set; } = 1;
    public int LastCostume { get; set; } = 1;
    public int LastColor { get; set; } = 1;   // -1 = no tint
    public float AmbientIntensity { get; set; } = 0.35f;
    public float LightYaw { get; set; } = 0.6f;
    public float LightPitch { get; set; } = 0.8f;
    public bool Wireframe { get; set; }
    public bool NormalMaps { get; set; } = true;
    public int ViewMode { get; set; }
    public int MaxTextureSize { get; set; } = 4096;
    public float Specular { get; set; } = 1f;
    public float RoughnessScale { get; set; } = 1f;
    public float SkinBump { get; set; } = 0.5f;
    public bool Physics { get; set; } = true;
    public bool Shadows { get; set; } = true;
    public bool PostEffects { get; set; } = true;
    public bool AmbientOcclusion { get; set; } = true;
    public float AoStrength { get; set; } = 0.7f;
    public float Bloom { get; set; } = 0.15f;
    public float Exposure { get; set; } = 1f;
    public float Vignette { get; set; } = 0.3f;
    public int Tonemap { get; set; }
    public float PhysicsAmount { get; set; } = 1f;
    public float PhysicsGravityScale { get; set; } = 1f;
    /// <summary>Show no model when files have problems that commonly make the game show none (see CpuModel.Errors)</summary>
    public bool StrictMode { get; set; }
    /// <summary>Key-light yaw relative to the camera when the desktop pet was launched, so the pet is lit as the viewer looked</summary>
    public float? PetLightRelYaw { get; set; }
    /// <summary>Look for a newer release on GitHub at startup (see Updater)</summary>
    public bool CheckUpdates { get; set; } = true;
    /// <summary>"Skip this version": no reminder for this release tag</summary>
    public string SkippedVersion { get; set; } = "";

    // Auto camera (Motion tab): keep the character in view and turn around it while a motion plays
    public bool AutoCamera { get; set; } = true;
    public bool AutoCamOrbit { get; set; } = true;
    public bool AutoCamPingPong { get; set; }
    /// <summary>Degrees per second</summary>
    public float AutoCamSpeed { get; set; } = 18f;

    // Background (Look tab): behind the character
    /// <summary>0 = solid colour, 1 = gradient, 2 = picture</summary>
    public int BackgroundMode { get; set; } = 1;
    public string BackgroundSolid { get; set; } = "#1c1e24";
    public string BackgroundTop { get; set; } = "#2b3242";
    public string BackgroundBottom { get; set; } = "#090a0d";
    public string BackgroundImage { get; set; } = "";
    public float BackgroundBrightness { get; set; } = 0.7f;
    /// <summary>Lower part of the screen that fades into the bottom colour (0 = off)</summary>
    public float BackgroundHorizon { get; set; } = 0.25f;
    public bool ShowGrid { get; set; } = true;
    // Interface
    /// <summary>0 = automatic (from the screen height), otherwise 100..200 (percent)</summary>
    public int UiScale { get; set; }
    public bool PanelVisible { get; set; } = true;

    private static string FilePath => Path.Combine(AppContext.BaseDirectory, "viewer_settings.json");

    public static ViewerSettings Load()
    {
        try { return JsonSerializer.Deserialize<ViewerSettings>(File.ReadAllText(FilePath)) ?? new(); }
        catch { return new(); }
    }

    /// <summary>The desktop pet reads the viewer's settings but never writes them.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool ReadOnly { get; set; }

    public void Save()
    {
        if (ReadOnly) return;
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })); }
        catch { /* best effort */ }
    }
}
