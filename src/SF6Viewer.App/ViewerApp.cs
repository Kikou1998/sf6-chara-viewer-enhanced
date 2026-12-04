using System.Diagnostics;
using System.Numerics;
using ImGuiNET;
using SF6Viewer.App.Rendering;
using SF6Viewer.App.Ui;
using SF6Viewer.Formats.Pak;
using SF6Viewer.Formats.Rsz;
using SF6Viewer.Formats.Tex;
using SF6Viewer.Formats.Vfs;
using Silk.NET.OpenGL;

namespace SF6Viewer.App;

/// <summary>
/// App state and UI. Reload() follows the hot-reload contract: camera, selection, and part visibility all stay
/// in this object; only resources read from disk are rebuilt (and unchanged textures are not even re-read).
/// </summary>
public sealed class ViewerApp : IDisposable
{

    private readonly GL _gl;
    public OrbitCamera Camera { get; } = new();
    private readonly GridRenderer _grid;
    private readonly ModelRenderer _model;
    private readonly ViewerSettings _settings = ViewerSettings.Load();

    private GameFileSystem? _vfs;
    private string _status = Loc.T("Choose the game folder");
    private Task<string?>? _folderPick;

    // Model source and loading state
    private enum Source { None, Costume, Manual }
    private Source _source;
    private SortedDictionary<int, List<int>> _catalog = new();
    private Task<CpuModel>? _loading;
    private bool _reloadQueued, _frameOnLoad;
    private readonly Stopwatch _loadTimer = new();
    private List<string> _warnings = [];
    private Vector3 _boundsMin, _boundsMax;
    private readonly PostProcess _post;
    private string _manualMeshInput;
    private List<int> _colors = [];   // color presets available for the current costume
    private readonly AnimationController _anim = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastFrameTime;

    // Texture test
    private string _texPathInput;
    private uint _texHandle;
    private TexFile? _tex;
    private FileLocation? _texLocation;

    public bool IsLoading => _loading is not null;
    public string Status => _status;

    // ------------------------------------------------------------------ desktop pet
    /// <summary>Desktop pet mode: transparent background, no grid, motion driven by <see cref="Pet"/>.</summary>
    public bool PetMode { get; }
    public DesktopPet.PetAnimator? Pet { get; set; }
    public GameFileSystem? Vfs => _vfs;
    public int Character => _settings.LastCharacter;
    public bool HasModel => _model.Parts.Count > 0 && _loading is null;
    public (Vector3 min, Vector3 max) Bounds => (_boundsMin, _boundsMax);
    public bool Physics { get => _settings.Physics; set => _settings.Physics = value; }
    /// <summary>Model coverage (0..1) around a framebuffer pixel of the last frame (y up). Used for click-through.</summary>
    public float CoverageAt(int x, int y, int radius) => _post.CoverageAt(x, y, radius);
    public IReadOnlyList<string> Warnings => _warnings;
    public void Update() => PollLoading();
    public void SelectCostume(int character, int costume, int color = 1)
    {
        _settings.LastColor = color;
        LoadCostume(character, costume, frame: true);
    }

    /// <summary>Camera setup for --snapshot: whole body or a head close-up, rotated by yaw.</summary>
    public void FrameForSnapshot(float yawDegrees, string mode)
    {
        FrameModel(_boundsMin, _boundsMax);
        float cx = (_boundsMin.X + _boundsMax.X) * 0.5f, cz = (_boundsMin.Z + _boundsMax.Z) * 0.5f;
        if (mode == "head") { Camera.Target = new Vector3(cx, _boundsMax.Y - 0.13f, cz); Camera.Distance = 0.55f; }
        if (mode == "face" && _model.Skeleton is { } sk)
        {
            int hi = -1;
            for (int i = 0; i < sk.Names.Count; i++) if (sk.Names[i] == "C_Head") { hi = i; break; }
            if (hi >= 0 && hi < sk.World.Length) { Camera.Target = sk.World[hi].Translation + new Vector3(0, 0.07f, 0); Camera.Distance = 0.45f; Camera.Pitch = 0.05f; }
        }
        if (mode == "legs") { Camera.Target = new Vector3(cx, _boundsMin.Y + 0.5f, cz); Camera.Distance = 1.0f; }
        if (mode == "torso") { Camera.Target = new Vector3(cx, _boundsMax.Y - 0.45f, cz); Camera.Distance = 1.1f; }
        Camera.Yaw = yawDegrees * MathF.PI / 180f;
    }

    /// <summary>For --snapshot: pose the model with a clip (motion list label substring, clip index, frame).</summary>
    public void SetAnimationForSnapshot(string motlistLabel, int clip, float frame)
    {
        if (_vfs is not null) _anim.SelectForSnapshot(_vfs, _settings.LastCharacter, motlistLabel, clip, frame);
    }

    /// <summary>For --snapshot: play the animation (and physics) for a number of 60 fps frames before capturing.</summary>
    public void WarmUpForSnapshot(int frames)
    {
        _anim.Playing = true;
        for (int i = 0; i < frames; i++)
        {
            _anim.Update(1f / 60f, _model.Skeleton);
            if (_settings.Physics) _model.Skeleton.Simulate(1f / 60f, _settings.PhysicsAmount, _settings.PhysicsGravityScale);
        }
        _anim.Playing = false;
    }

    /// <summary>Set by Program.cs; reads the system clipboard.</summary>
    public Func<string?> GetClipboard { get; set; } = () => null;

    /// <param name="initial">Character, costume and color to open instead of the last one used</param>
    public ViewerApp(GL gl, (int character, int costume, int color)? initial = null, bool petMode = false)
    {
        _gl = gl;
        PetMode = petMode;
        if (petMode) _settings.ReadOnly = true;
        if (initial is { } sel) (_settings.LastCharacter, _settings.LastCostume, _settings.LastColor) = sel;
        _grid = new GridRenderer(gl);
        _model = new ModelRenderer(gl);
        _post = new PostProcess(gl);
        _texPathInput = _settings.LastTexPath;
        _manualMeshInput = _settings.LastManualMesh;
        if (!GameLocator.IsGameRoot(_settings.GameRoot) && GameLocator.FindSf6() is { } found)
            _settings.GameRoot = found;   // first launch or wrong path: find the game automatically through Steam
        if (GameLocator.IsGameRoot(_settings.GameRoot)) OpenGame();
    }

    // ------------------------------------------------------------------ game folder

    private void OpenGame()
    {
        var root = GameLocator.Normalize(_settings.GameRoot);
        if (root is null)
        {
            _status = Loc.F("No SF6 game files (re_chunk_000.pak) in this folder:\n{0}", _settings.GameRoot);
            return;
        }
        if (_loading is not null) { _status = Loc.T("Still loading. Try again in a moment"); return; }

        _settings.GameRoot = root;
        _vfs?.Dispose();
        _model.Clear();
        _source = Source.None;
        try
        {
            var keys = PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json"));
            _vfs = GameFileSystem.Open(_settings.GameRoot, keys);
            _catalog = CostumeScanner.Scan(_vfs);
            _status = Loc.F("Loaded {0} paks, found {1} characters", _vfs.Paks.Count, _catalog.Count);
            _settings.Save();

            if (_catalog.TryGetValue(_settings.LastCharacter, out var costumes))
                LoadCostume(_settings.LastCharacter, costumes.Contains(_settings.LastCostume) ? _settings.LastCostume : costumes[0], frame: true);
        }
        catch (Exception ex) { _vfs = null; _status = Loc.F("Failed to open: {0}", ex.Message); }
    }

    // ------------------------------------------------------------------ loading

    private void LoadCostume(int character, int costume, bool frame)
    {
        if (_vfs is null) return;
        _settings.LastCharacter = character;
        _settings.LastCostume = costume;
        _source = Source.Costume;
        _colors = CostumeColorPreset.Available(_vfs, character, costume);
        _anim.SetCharacter(_vfs, character);
        // Keep the current color number; if this costume doesn't have it, use Color 1 (or the first one)
        if (_settings.LastColor >= 0 && !_colors.Contains(_settings.LastColor))
            _settings.LastColor = _colors.Contains(1) ? 1 : _colors.Count > 0 ? _colors[0] : -1;
        var preset = _settings.LastColor >= 0 ? CostumeColorPreset.PresetPath(character, costume, _settings.LastColor) : null;
        StartLoad(CostumeScanner.Resolve(_vfs, character, costume), frame, preset);
    }

    private void LoadManual(string input, bool frame)
    {
        if (_vfs is null) return;
        var vpath = ToVirtualPath(input);
        var loc = _vfs.Locate(vpath);
        if (loc is null) { _status = Loc.F("File not found: {0}", vpath); return; }
        _settings.LastManualMesh = _manualMeshInput = vpath;
        _source = Source.Manual;
        StartLoad([new CostumePart(Path.GetFileName(vpath), vpath, loc)], frame);
    }

    private void StartLoad(List<CostumePart> parts, bool frame, string? presetPath = null)
    {
        if (_vfs is null) return;
        if (_loading is not null) { _reloadQueued = true; return; }
        if (parts.Count == 0) { _status = Loc.T("No model files for this costume"); return; }

        var vfs = _vfs;
        var gpuKeys = _model.TextureKeys.ToHashSet();
        _frameOnLoad = frame;
        _loadTimer.Restart();
        _loading = Task.Run(() => ModelLoader.Load(vfs, parts, gpuKeys, presetPath));
        _settings.Save();
    }

    /// <summary>Called once per frame: when the background load finishes, upload the result to the GPU.</summary>
    private void PollLoading()
    {
        if (_loading is not { IsCompleted: true } task) return;
        _loading = null;

        if (task.IsCompletedSuccessfully)
        {
            var m = task.Result;
            _model.Apply(m, _settings.MaxTextureSize);
            _warnings = m.Warnings;
            if (m.Parts.Count > 0) (_boundsMin, _boundsMax) = (m.BoundsMin, m.BoundsMax);
            if (_frameOnLoad && m.Parts.Count > 0) FrameModel(m.BoundsMin, m.BoundsMax);
            int tris = _model.Parts.Sum(p => p.Triangles);
            _status = Loc.F("Loaded {0} parts, {1} triangles ({2}s)", m.Parts.Count, tris.ToString("N0"), _loadTimer.Elapsed.TotalSeconds.ToString("F1"))
                      + (m.Warnings.Count > 0 ? Loc.F(", {0} warnings", m.Warnings.Count) : "");
        }
        else
        {
            _status = Loc.F("Load failed: {0}", task.Exception?.GetBaseException().Message ?? "");
        }

        if (_reloadQueued) { _reloadQueued = false; Reload(); }
    }

    /// <summary>F5 / Reload button. Keeps the camera, selection, and part visibility; only changed files are re-read.</summary>
    public void Reload()
    {
        if (_vfs is null) { OpenGame(); return; }
        if (_loading is not null) { _reloadQueued = true; return; }

        bool paksChanged = _vfs.RefreshPaks();
        _catalog = CostumeScanner.Scan(_vfs);
        if (_tex is not null && !string.IsNullOrWhiteSpace(_texPathInput)) LoadTexture(_texPathInput);

        switch (_source)
        {
            case Source.Costume: LoadCostume(_settings.LastCharacter, _settings.LastCostume, frame: false); _anim.Reload(_vfs); break;
            case Source.Manual: LoadManual(_manualMeshInput, frame: false); break;
        }
        _status = $"{Loc.T("Reloading...")} {DateTime.Now:HH:mm:ss}" + (paksChanged ? " (pak list changed)" : "");
    }

    private void FrameModel(Vector3 min, Vector3 max)
    {
        var center = (min + max) * 0.5f;
        float radius = MathF.Max(0.05f, (max - min).Length() * 0.5f);
        Camera.Target = center;
        Camera.Yaw = 0f;
        Camera.Pitch = 0.08f;
        Camera.Distance = radius / MathF.Sin(Camera.FovY * 0.5f) * 0.9f;
    }

    private string ToVirtualPath(string input)
    {
        var p = input.Trim().Trim('"');
        if (_vfs is not null && Path.IsPathRooted(p))
        {
            var full = Path.GetFullPath(p);
            if (full.StartsWith(_vfs.GameRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return Path.GetRelativePath(_vfs.GameRoot, full).Replace(Path.DirectorySeparatorChar, '/');
        }
        return p.Replace('\\', '/');
    }

    // ------------------------------------------------------------------ rendering

    public void RenderScene(int fbWidth, int fbHeight)
    {
        PollLoading();

        // The caller's framebuffer (window or --snapshot target) receives the final image
        _gl.GetInteger(GetPName.DrawFramebufferBinding, out int outFbo);
        double now = _clock.Elapsed.TotalSeconds;
        float dt = (float)Math.Min(now - _lastFrameTime, 0.1);
        _lastFrameTime = now;
        if (Pet is not null) Pet.Update(dt, _model.Skeleton);
        else _anim.Update(dt, _model.Skeleton);
        if (_settings.Physics) _model.Skeleton.Simulate(dt, _settings.PhysicsAmount, _settings.PhysicsGravityScale);
        else _model.Skeleton.ResetPhysics();

        float aspect = fbHeight > 0 ? fbWidth / (float)fbHeight : 1f;
        var proj = Camera.Projection(aspect);
        var vp = Camera.View * proj;
        float ly = _settings.LightYaw, lp = _settings.LightPitch;
        if (PetMode && _settings.PetLightRelYaw is float rel) ly = Camera.Yaw + rel;   // the light keeps the angle it had to the viewer's camera
        var lightDir = Vector3.Normalize(new Vector3(MathF.Cos(lp) * MathF.Sin(ly), MathF.Sin(lp), MathF.Cos(lp) * MathF.Cos(ly)));
        var bg = new Vector3(0.11f, 0.12f, 0.14f);
        bool post = (_settings.PostEffects || PetMode) && fbWidth > 0 && fbHeight > 0;

        Matrix4x4? lightVP = null;
        if (_settings.Shadows && _model.Parts.Count > 0)
        {
            lightVP = LightViewProjection(lightDir);
            _model.RenderShadowMap(lightVP.Value, 2048, (uint)outFbo, fbWidth, fbHeight);
        }

        if (post) _post.Begin(fbWidth, fbHeight, new Vector3(MathF.Pow(bg.X, 2.2f), MathF.Pow(bg.Y, 2.2f), MathF.Pow(bg.Z, 2.2f)), transparent: PetMode);
        else
        {
            _gl.Viewport(0, 0, (uint)fbWidth, (uint)fbHeight);
            _gl.ClearColor(bg.X, bg.Y, bg.Z, 1f);
            _gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
        }
        _gl.Enable(EnableCap.DepthTest);
        if (!PetMode) _grid.Draw(vp, linear: post);
        // Pet: every covered sample is fully opaque, so the resolved alpha is the model's coverage
        if (PetMode) _gl.Enable(EnableCap.SampleAlphaToOne);
        _model.Draw(vp, Camera.Position, lightDir, _settings.AmbientIntensity, _settings.Wireframe, _settings.NormalMaps, (ViewMode)_settings.ViewMode,
            specular: _settings.Specular, roughScale: _settings.RoughnessScale, lightViewProj: lightVP, hdr: post, skinBump: _settings.SkinBump);
        _gl.Disable(EnableCap.SampleAlphaToOne);
        if (post)
            _post.End((uint)outFbo, proj, new PostSettings(_settings.AmbientOcclusion, _settings.AoStrength, 0.12f, _settings.Bloom,
                _settings.Exposure, _settings.Tonemap, PetMode ? 0 : _settings.Vignette, bg, Transparent: PetMode));
    }

    /// <summary>Orthographic key-light camera that covers the model (with room for animation).</summary>
    private Matrix4x4 LightViewProjection(Vector3 lightDir)
    {
        var center = (_boundsMin + _boundsMax) * 0.5f;
        float radius = MathF.Max(0.5f, Vector3.Distance(_boundsMin, _boundsMax) * 0.5f * 1.25f);
        var up = MathF.Abs(lightDir.Y) > 0.98f ? Vector3.UnitZ : Vector3.UnitY;
        var view = Matrix4x4.CreateLookAt(center + lightDir * radius * 2f, center, up);
        var proj = Matrix4x4.CreateOrthographic(radius * 2f, radius * 2f, 0.05f, radius * 4f);
        return view * proj;
    }

    // ------------------------------------------------------------------ UI

    private const float PanelWidth = 400;
    private string _search = "";
    /// <summary>--uishot: open this tab (char, motion, look, tools)</summary>
    public string? ForceTab { get; set; }
    private ImGuiTabItemFlags TabFlags(string id) => ForceTab == id ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;

    /// <summary>Side panel (left, full height) with tabs, plus hints over the 3D view.</summary>
    public void DrawUi()
    {
        var io = ImGui.GetIO();
        float panelW = MathF.Min(PanelWidth, io.DisplaySize.X * 0.5f);
        Camera.ShiftX = io.DisplaySize.X > 0 ? panelW / io.DisplaySize.X : 0;   // center the character in the free area

        ImGui.SetNextWindowPos(Vector2.Zero, ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(panelW, io.DisplaySize.Y), ImGuiCond.Always);
        ImGui.Begin("##panel", ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove
                               | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoScrollbar);

        DrawHeader();
        if (ImGui.BeginTabBar("tabs", ImGuiTabBarFlags.FittingPolicyResizeDown))
        {
            if (Theme.Tab(Loc.T("Character") + "##tchar", TabFlags("char"))) { Scroll("c", DrawCharacterTab); ImGui.EndTabItem(); }
            if (Theme.Tab(Loc.T("Motion") + "##tmot", TabFlags("motion"))) { Scroll("m", () => { _anim.DrawUi(_vfs, _model.Skeleton); DrawPhysics(); }); ImGui.EndTabItem(); }
            if (Theme.Tab(Loc.T("Look") + "##tlook", TabFlags("look"))) { Scroll("l", DrawLook); ImGui.EndTabItem(); }
            if (Theme.Tab(Loc.T("Tools") + "##ttools", _vfs is null && ForceTab is null ? ImGuiTabItemFlags.SetSelected : TabFlags("tools")))
            { Scroll("t", DrawTools); ImGui.EndTabItem(); }
            ImGui.EndTabBar();
        }
        // Desktop pet: a big card always at the bottom of the panel
        ImGui.SetCursorPosY(ImGui.GetWindowHeight() - ImGui.GetStyle().WindowPadding.Y - PetCardHeight);
        DrawPetCard();
        ImGui.End();

        DrawViewportOverlay(panelW);
    }

    private const float PetCardHeight = 80;

    private void DrawPetCard()
    {
        var pos = ImGui.GetCursorScreenPos();
        var size = new Vector2(ImGui.GetContentRegionAvail().X, PetCardHeight);
        bool enabled = _vfs is not null && _model.Parts.Count > 0 && _loading is null;
        bool clicked = ImGui.InvisibleButton("##petcard", size) && enabled;
        bool hover = ImGui.IsItemHovered() && enabled, active = ImGui.IsItemActive() && enabled;
        if (hover) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        Theme.HelpTip(Loc.T("Put this character on the desktop (transparent, always on top).\nDrag to move, click to attack, double-click to taunt,\nwheel to resize, right-click for the menu."));

        var dl = ImGui.GetWindowDrawList();
        var bg = !enabled ? new Vector4(0.2f, 0.21f, 0.24f, 1f) : active ? Theme.Pet * new Vector4(0.85f, 0.85f, 0.85f, 1f)
                 : hover ? Theme.PetHover : Theme.Pet;
        dl.AddRectFilled(pos, pos + size, ImGui.GetColorU32(bg), 12);
        // Soft highlight on the upper half
        dl.AddRectFilled(pos, pos + new Vector2(size.X, size.Y * 0.5f), ImGui.GetColorU32(new Vector4(1, 1, 1, 0.07f)), 12, ImDrawFlags.RoundCornersTop);

        var text = new Vector4(1, 1, 1, enabled ? 1f : 0.45f);
        ImGui.PushFont(Theme.Title);
        dl.AddText(pos + new Vector2(20, 13), ImGui.GetColorU32(text), Loc.T("Desktop pet"));
        ImGui.PopFont();
        string sub = Loc.F("Put {0} on your desktop", Loc.Fighter(_settings.LastCharacter));
        dl.AddText(pos + new Vector2(20, 47), ImGui.GetColorU32(text with { W = text.W * 0.8f }), sub);

        // Play badge on the right
        var c = pos + new Vector2(size.X - 42, size.Y / 2);
        dl.AddCircleFilled(c, 24, ImGui.GetColorU32(new Vector4(1, 1, 1, enabled ? 0.95f : 0.3f)), 32);
        dl.AddTriangleFilled(c + new Vector2(-7, -11), c + new Vector2(-7, 11), c + new Vector2(12, 0), ImGui.GetColorU32(bg));

        if (clicked) LaunchPet();
    }

    private static void Scroll(string id, Action body)
    {
        ImGui.BeginChild("scroll" + id, new Vector2(0, -(PetCardHeight + ImGui.GetStyle().ItemSpacing.Y)), ImGuiChildFlags.None, ImGuiWindowFlags.None);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0.12f, 0.125f, 0.145f, 1f));
        body();
        ImGui.PopStyleColor();
        ImGui.Dummy(new Vector2(0, 8));
        ImGui.EndChild();
    }

    private void DrawHeader()
    {
        ImGui.PushFont(Theme.Title);
        ImGui.TextColored(Theme.Accent, "SF6");
        ImGui.SameLine();
        ImGui.TextUnformatted(Loc.T("SF6 Mod & Costume Viewer").Replace("SF6 ", ""));
        ImGui.PopFont();

        // Language (top right)
        string[] langs = ["auto", "zh", "en"];
        string[] langNames = [Loc.T("Auto"), "中文", "English"];
        int li = Math.Max(0, Array.IndexOf(langs, _settings.Language));
        float comboW = 108;
        ImGui.SameLine(ImGui.GetContentRegionMax().X - comboW);
        ImGui.SetNextItemWidth(comboW);
        if (ImGui.BeginCombo("##lang", langNames[li]))
        {
            for (int i = 0; i < langs.Length; i++)
                if (ImGui.Selectable(langNames[i], i == li)) { _settings.Language = langs[i]; Loc.Set(langs[i]); _settings.Save(); }
            ImGui.EndCombo();
        }
        Theme.HelpTip(Loc.T("Language"));

        if (Theme.PrimaryButton((_loading is null ? Loc.T("Reload") + "  (F5)" : Loc.T("Loading...")) + "##reload", new Vector2(-1, 38))) Reload();
        Theme.HelpTip(Loc.T("Re-read changed files (F5). Use it after installing or changing a mod."));

        ImGui.PushStyleColor(ImGuiCol.Text, Theme.TextDim);
        ImGui.TextWrapped(_loading is null ? _status : $"{Loc.T("Loading...")} {_loadTimer.Elapsed.TotalSeconds:F1}s");
        ImGui.PopStyleColor();
        ImGui.Spacing();
    }

    private void DrawViewportOverlay(float panelW)
    {
        var io = ImGui.GetIO();
        var dl = ImGui.GetBackgroundDrawList();
        float freeW = io.DisplaySize.X - panelW;
        if (freeW < 100) return;

        // Character name and costume, top of the view
        if (_source == Source.Costume && _vfs is not null)
        {
            ImGui.PushFont(Theme.Title);
            string title = Loc.Fighter(_settings.LastCharacter);
            string sub = $"{Loc.T("Costume")} {_settings.LastCostume}" + (_settings.LastColor >= 0 ? $"  ·  {Loc.T("Color")} {_settings.LastColor}" : "");
            var ts = ImGui.CalcTextSize(title);
            dl.AddText(new Vector2(panelW + 24, 18), ImGui.GetColorU32(new Vector4(1, 1, 1, 0.92f)), title);
            ImGui.PopFont();
            dl.AddText(new Vector2(panelW + 24, 18 + ts.Y + 2), ImGui.GetColorU32(Theme.TextDim), sub);
        }
        if (_loading is not null)
        {
            string t = Loc.T("Loading...");
            var sz = ImGui.CalcTextSize(t);
            var c = new Vector2(panelW + freeW / 2, io.DisplaySize.Y / 2);
            dl.AddRectFilled(c - sz / 2 - new Vector2(18, 10), c + sz / 2 + new Vector2(18, 10), ImGui.GetColorU32(new Vector4(0, 0, 0, 0.55f)), 8);
            dl.AddText(c - sz / 2, ImGui.GetColorU32(Theme.Accent), t);
        }

        // Mouse hints, bottom of the view
        string hint = Loc.T("Left drag: orbit    Right drag: pan    Wheel: zoom    F5: reload");
        var hs = ImGui.CalcTextSize(hint);
        var p = new Vector2(panelW + (freeW - hs.X) / 2, io.DisplaySize.Y - hs.Y - 16);
        dl.AddRectFilled(p - new Vector2(14, 7), p + hs + new Vector2(14, 7), ImGui.GetColorU32(new Vector4(0, 0, 0, 0.4f)), 8);
        dl.AddText(p, ImGui.GetColorU32(new Vector4(1, 1, 1, 0.7f)), hint);
    }

    // ---------------------------------------------------------- Character tab

    private void DrawCharacterTab()
    {
        if (_vfs is null) { ImGui.TextDisabled(Loc.T("Open the game folder first (Tools tab)")); return; }
        int ch = _settings.LastCharacter, cos = _settings.LastCostume;

        // Fighter grid with search
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##search", Loc.T("Search fighters..."), ref _search, 64);
        var fighters = _catalog.Keys.Where(id => _search.Length == 0
            || Loc.Fighter(id).Contains(_search, StringComparison.OrdinalIgnoreCase)
            || Loc.FighterEnglish(id).Contains(_search, StringComparison.OrdinalIgnoreCase)
            || id.ToString().Contains(_search)).ToList();
        float gridH = (fighters.Count + 2) / 3 * 40 + 8;
        ImGui.BeginChild("fighters", new Vector2(-1, MathF.Max(gridH, 60)), ImGuiChildFlags.None, ImGuiWindowFlags.NoScrollbar);
        ImGui.SetCursorPos(new Vector2(6, 6));
        ImGui.BeginGroup();
        float cellW = (ImGui.GetContentRegionAvail().X - 6 - 2 * ImGui.GetStyle().ItemSpacing.X) / 3;
        var flow = new Theme.Flow(cellW);
        foreach (var id in fighters)
        {
            flow.Next();
            if (Theme.Chip($"{Loc.Fighter(id)}##f{id}", id == ch, new Vector2(cellW, 32)) && id != ch)
                LoadCostume(id, _catalog[id].Contains(1) ? 1 : _catalog[id][0], frame: true);
            Theme.HelpTip($"{Loc.FighterEnglish(id)}  ·  esf{id:000}  ·  {Loc.F("{0} costumes", _catalog[id].Count)}");
        }
        ImGui.EndGroup();
        ImGui.EndChild();

        // Costumes
        ImGui.SeparatorText(Loc.T("Costume"));
        if (_catalog.TryGetValue(ch, out var list))
        {
            var cf = new Theme.Flow(52);
            foreach (var c in list)
            {
                cf.Next();
                if (Theme.Chip($"{c}##cos{c}", c == cos, new Vector2(52, 32)) && c != cos)
                    LoadCostume(ch, c, frame: false);   // keep the camera when switching costumes, for easy comparison
                Theme.HelpTip($"{Loc.T("Costume")} {c:000}");
            }
        }

        // Colors (the in-game color presets, from cmd_NNN.user.2)
        ImGui.SeparatorText(Loc.T("Color"));
        if (_colors.Count == 0) ImGui.TextDisabled(Loc.T("This costume has no color presets"));
        else
        {
            int col = _settings.LastColor;
            var kf = new Theme.Flow(44);
            foreach (var c in _colors)
            {
                kf.Next();
                if (Theme.Chip($"{c}##col{c}", c == col, new Vector2(44, 32)) && c != col) { _settings.LastColor = c; LoadCostume(ch, cos, frame: false); }
            }
            kf.Next();
            if (Theme.Chip(Loc.T("Off") + "##coloff", col < 0, new Vector2(44, 32)) && col >= 0) { _settings.LastColor = -1; LoadCostume(ch, cos, frame: false); }
            Theme.HelpTip(Loc.T("No color (gray)"));
        }

        // Parts
        ImGui.Spacing();
        if (_model.Parts.Count > 0 && ImGui.CollapsingHeader(Loc.T("Parts") + "##parts"))
            DrawPartsTable();

        if (_warnings.Count > 0 && ImGui.CollapsingHeader(Loc.F("Warnings ({0})", _warnings.Count) + "##warn"))
        {
            ImGui.PushTextWrapPos(0);
            foreach (var w in _warnings.Take(50)) ImGui.TextColored(Theme.Warn, w);
            ImGui.PopTextWrapPos();
        }
    }

    private void DrawPartsTable()
    {
        if (!ImGui.BeginTable("parts", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.PadOuterX)) return;
        ImGui.TableSetupColumn(Loc.T("Part"), ImGuiTableColumnFlags.WidthStretch, 1.4f);
        ImGui.TableSetupColumn(Loc.T("Source"), ImGuiTableColumnFlags.WidthStretch, 1.2f);
        ImGui.TableSetupColumn(Loc.T("Triangles"), ImGuiTableColumnFlags.WidthStretch, 0.8f);
        ImGui.TableHeadersRow();
        foreach (var part in _model.Parts)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.Checkbox($"{part.Label}##{part.Label}", ref part.Visible);
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            if (part.Location.Origin == FileOrigin.Loose) ImGui.TextColored(Theme.Mod, Loc.T("Mod"));
            else ImGui.TextColored(Theme.Pak, Path.GetFileName(part.Location.Container));
            Theme.HelpTip((part.Location.Origin == FileOrigin.Loose ? Loc.T("Mod file (loose)") + "\n" : "") + part.Location.Path);
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled($"{part.Triangles:N0}");
            var groups = part.Groups.ToList();
            if (groups.Count > 1)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                if (ImGui.TreeNode(Loc.F("Mesh groups ({0})", groups.Count) + $"##g{part.Label}"))
                {
                    foreach (int g in groups)
                    {
                        bool on = !part.HiddenGroups.Contains(g);
                        if (ImGui.Checkbox(Loc.F("group {0}", g) + $"##{part.Label}{g}", ref on))
                            if (on) part.HiddenGroups.Remove(g); else part.HiddenGroups.Add(g);
                        if (ImGui.IsItemHovered()) ImGui.SetTooltip(part.GroupMaterials(g));
                    }
                    ImGui.TreePop();
                }
            }
        }
        ImGui.EndTable();
    }

    private void LaunchPet()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is null) return;
            // The pet reads the settings file once at start: save the current look (light, exposure, ...) for it
            _settings.PetLightRelYaw = _settings.LightYaw - Camera.Yaw;
            _settings.Save();
            var args = $"--pet {_settings.LastCharacter} {_settings.LastCostume} {_settings.LastColor}";
            // "dotnet SF6Viewer.App.dll" when started through dotnet run without an apphost
            if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                args = $"\"{typeof(ViewerApp).Assembly.Location}\" " + args;
            Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory });
            _status = Loc.T("Desktop pet started");
        }
        catch (Exception ex) { _status = Loc.F("Could not start the desktop pet: {0}", ex.Message); }
    }

    // ---------------------------------------------------------- Motion tab (physics part)

    private void DrawPhysics()
    {
        ImGui.SeparatorText(Loc.T("Physics"));
        bool on = _settings.Physics;
        if (ImGui.Checkbox(Loc.T("Hair / cloth / jiggle physics") + "##phys", ref on)) _settings.Physics = on;
        ImGui.SameLine(ImGui.GetContentRegionMax().X - 64);
        if (ImGui.Button(Loc.T("Reset") + "##physreset", new Vector2(64, 0))) _model.Skeleton.ResetPhysics();
        ImGui.BeginDisabled(!on);
        float am = _settings.PhysicsAmount, gr = _settings.PhysicsGravityScale;
        Theme.Row(Loc.T("Swing amount"), LabelW);
        if (ImGui.SliderFloat("##swing", ref am, 0.1f, 1.5f, "%.2fx")) _settings.PhysicsAmount = am;
        Theme.HelpTip(Loc.T("Scales how far hair, cloth and jiggle may move (1 = game settings)"));
        Theme.Row(Loc.T("Gravity"), LabelW);
        if (ImGui.SliderFloat("##gravity", ref gr, 0f, 2f, "%.2fx")) _settings.PhysicsGravityScale = gr;
        ImGui.EndDisabled();
        ImGui.TextDisabled(Loc.F("{0} swinging bones", _model.Skeleton.SpringCount)
            + Loc.T(_model.Skeleton.UsesGameData ? " (game physics data)" : " (guessed from bone names)"));
    }

    // ---------------------------------------------------------- Look tab

    private const float LabelW = 130;

    private void DrawLook()
    {
        ImGui.SeparatorText(Loc.T("Lighting"));
        float ly = _settings.LightYaw, lp = _settings.LightPitch, amb = _settings.AmbientIntensity, ex = _settings.Exposure;
        Theme.Row(Loc.T("Light direction"), LabelW);
        if (ImGui.SliderAngle("##ly", ref ly, -180, 180)) _settings.LightYaw = ly;
        Theme.Row(Loc.T("Light height"), LabelW);
        if (ImGui.SliderAngle("##lp", ref lp, -89, 89)) _settings.LightPitch = lp;
        Theme.Row(Loc.T("Ambient light"), LabelW);
        if (ImGui.SliderFloat("##amb", ref amb, 0, 1, "%.2f")) _settings.AmbientIntensity = amb;
        Theme.Row(Loc.T("Exposure"), LabelW);
        if (ImGui.SliderFloat("##exp", ref ex, 0.3f, 3f, "%.2f")) _settings.Exposure = ex;

        ImGui.SeparatorText(Loc.T("Materials"));
        float spec = _settings.Specular, rs = _settings.RoughnessScale, sb = _settings.SkinBump;
        Theme.Row(Loc.T("Specular"), LabelW);
        if (ImGui.SliderFloat("##spec", ref spec, 0, 3, "%.2fx")) _settings.Specular = spec;
        Theme.HelpTip(Loc.T("Strength of highlights and reflections"));
        Theme.Row(Loc.T("Roughness"), LabelW);
        if (ImGui.SliderFloat("##rough", ref rs, 0.3f, 1.5f, "%.2fx")) _settings.RoughnessScale = rs;
        Theme.HelpTip(Loc.T("Below 1 = glossier / oilier skin and cloth (scales the material roughness)"));
        Theme.Row(Loc.T("Skin bumps"), LabelW);
        if (ImGui.SliderFloat("##skinbump", ref sb, 0f, 1f, "%.2f")) _settings.SkinBump = sb;
        Theme.HelpTip(Loc.T("Strength of the skin normal map (muscles, veins, knees). Lower = smoother skin; 1 = full map"));
        bool nm = _settings.NormalMaps;
        if (ImGui.Checkbox(Loc.T("Normal maps") + "##nm", ref nm)) _settings.NormalMaps = nm;

        ImGui.SeparatorText(Loc.T("Effects"));
        bool sh = _settings.Shadows, pe = _settings.PostEffects, ao = _settings.AmbientOcclusion;
        if (ImGui.Checkbox(Loc.T("Shadows") + "##sh", ref sh)) _settings.Shadows = sh;
        Theme.HelpTip(Loc.T("Shadows from the key light (hair on the face, arms on the body)"));
        ImGui.SameLine(ImGui.GetContentRegionAvail().X * 0.5f + 16);
        if (ImGui.Checkbox(Loc.T("Post effects") + "##pe", ref pe)) _settings.PostEffects = pe;
        Theme.HelpTip(Loc.T("HDR rendering with ambient occlusion, bloom, filmic tone mapping and vignette"));
        ImGui.BeginDisabled(!pe);
        if (ImGui.Checkbox(Loc.T("Ambient occlusion") + "##ao", ref ao)) _settings.AmbientOcclusion = ao;
        float aos = _settings.AoStrength;
        ImGui.BeginDisabled(!ao);
        Theme.Row(Loc.T("AO strength"), LabelW);
        if (ImGui.SliderFloat("##aos", ref aos, 0f, 1f, "%.2f")) _settings.AoStrength = aos;
        ImGui.EndDisabled();
        float bl = _settings.Bloom, vg = _settings.Vignette;
        Theme.Row(Loc.T("Bloom"), LabelW);
        if (ImGui.SliderFloat("##bloom", ref bl, 0f, 1f, "%.2f")) _settings.Bloom = bl;
        Theme.Row(Loc.T("Vignette"), LabelW);
        if (ImGui.SliderFloat("##vig", ref vg, 0f, 1f, "%.2f")) _settings.Vignette = vg;
        string[] tm = [Loc.T("Filmic (ACES)"), Loc.T("Soft")];
        int t = _settings.Tonemap;
        Theme.Row(Loc.T("Tone mapping"), LabelW);
        if (ImGui.Combo("##tm", ref t, tm, tm.Length)) _settings.Tonemap = t;
        ImGui.EndDisabled();

        ImGui.Spacing();
        if (ImGui.Button(Loc.T("Frame model") + "##frame", new Vector2(-1, 0)) && _model.Parts.Count > 0)
            FrameModel(_boundsMin, _boundsMax);

        ImGui.Spacing();
        if (ImGui.CollapsingHeader(Loc.T("Debug view") + "##debug"))
        {
            string[] modes = [Loc.T("Lit"), Loc.T("Albedo only"), Loc.T("Normals"), "UV"];
            int mode = _settings.ViewMode;
            Theme.Row(Loc.T("View"), LabelW);
            if (ImGui.Combo("##viewmode", ref mode, modes, modes.Length)) _settings.ViewMode = mode;
            bool wf = _settings.Wireframe;
            if (ImGui.Checkbox(Loc.T("Wireframe") + "##wf", ref wf)) _settings.Wireframe = wf;

            int[] sizes = [1024, 2048, 4096, 8192];
            int sizeIdx = Math.Max(0, Array.IndexOf(sizes, _settings.MaxTextureSize));
            Theme.Row(Loc.T("Max texture size"), LabelW);
            if (ImGui.Combo("##maxtex", ref sizeIdx, ["1024", "2048", "4096", Loc.T("8192 (full)")], sizes.Length))
            {
                _settings.MaxTextureSize = sizes[sizeIdx];
                _model.Clear();   // re-upload every texture at the new size
                Reload();
            }
            ImGui.TextDisabled(Loc.F("{0} textures on GPU", _model.TextureCount));
        }
    }

    // ---------------------------------------------------------- Tools tab

    private void DrawTools()
    {
        if (_folderPick is { IsCompleted: true } pick)
        {
            _folderPick = null;
            if (pick.IsCompletedSuccessfully && pick.Result is { } chosen) { _settings.GameRoot = chosen; OpenGame(); }
            else if (pick.IsFaulted) _status = Loc.F("Folder picker failed: {0}", pick.Exception?.GetBaseException().Message ?? "");
        }

        ImGui.SeparatorText(Loc.T("Game folder"));
        string root = _settings.GameRoot;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.InputText("##gameroot", ref root, 1024)) _settings.GameRoot = root;
        float w = ImGui.GetContentRegionAvail().X, sp = ImGui.GetStyle().ItemSpacing.X, third = (w - 2 * sp) / 3;
        ImGui.BeginDisabled(_folderPick is not null);
        if (ImGui.Button((_folderPick is null ? Loc.T("Browse...") : Loc.T("Choosing...")) + "##browse", new Vector2(third, 0)))
            _folderPick = GameLocator.PickFolderAsync(_settings.GameRoot);
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("Auto-detect") + "##auto", new Vector2(third, 0)))
        {
            if (GameLocator.FindSf6() is { } found) { _settings.GameRoot = found; OpenGame(); }
            else _status = Loc.T("SF6 not found in any Steam library. Use Browse... to pick the folder");
        }
        ImGui.SameLine();
        if (Theme.PrimaryButton(Loc.T("Open") + "##open", new Vector2(third, 0))) OpenGame();
        if (_vfs is not null && ImGui.TreeNode(Loc.F("Paks ({0})", _vfs.Paks.Count) + "##paks"))
        {
            foreach (var p in _vfs.Paks) ImGui.BulletText($"{Path.GetFileName(p.FilePath)}  ({p.Entries.Count:N0})");
            foreach (var wn in _vfs.Warnings) ImGui.TextColored(Theme.Warn, wn);
            ImGui.TreePop();
        }

        ImGui.SeparatorText(Loc.T("Open single .mesh"));
        ImGui.SetNextItemWidth(-1);
        ImGui.InputText("##meshpath", ref _manualMeshInput, 1024);
        float half = (ImGui.GetContentRegionAvail().X - sp) / 2;
        if (ImGui.Button(Loc.T("Paste + Load") + "##mesh", new Vector2(half, 0)))
        {
            var clip = GetClipboard()?.Trim();
            if (!string.IsNullOrEmpty(clip)) { _manualMeshInput = clip; LoadManual(clip, frame: true); }
        }
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("Load") + "##meshload", new Vector2(half, 0))) LoadManual(_manualMeshInput, frame: true);

        ImGui.SeparatorText(Loc.T("Texture test"));
        ImGui.SetNextItemWidth(-1);
        ImGui.InputText("##texpath", ref _texPathInput, 1024);
        if (ImGui.Button(Loc.T("Paste + Load") + "##tex", new Vector2(half, 0)))
        {
            var clip = GetClipboard()?.Trim();
            if (!string.IsNullOrEmpty(clip)) { _texPathInput = clip; LoadTexture(clip); }
            else _status = Loc.T("Clipboard is empty");
        }
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("Load") + "##texload", new Vector2(half, 0))) LoadTexture(_texPathInput);
        if (_tex is not null && _texLocation is not null)
        {
            ImGui.TextDisabled(_tex.ToString());
            ImGui.TextColored(_texLocation.Origin == FileOrigin.Loose ? Theme.Mod : Theme.Pak,
                _texLocation.Origin == FileOrigin.Loose ? Loc.T("Source: loose file (mod)") : Loc.F("Source: {0}", Path.GetFileName(_texLocation.Container)));
            float iw = ImGui.GetContentRegionAvail().X;
            ImGui.Image((nint)_texHandle, new Vector2(iw, iw * _tex.Height / _tex.Width));
        }
    }

    private void LoadTexture(string input)
    {
        if (_vfs is null) return;
        try
        {
            string vpath = ToVirtualPath(input);
            FileLocation loc;
            byte[] bytes;
            if (Path.IsPathRooted(vpath) && File.Exists(vpath))   // a file outside the game folder
            {
                loc = new FileLocation(vpath, FileOrigin.Loose, vpath, File.GetLastWriteTimeUtc(vpath));
                bytes = File.ReadAllBytes(vpath);
            }
            else
            {
                loc = _vfs.Locate(vpath) ?? throw new FileNotFoundException("VFS could not find " + vpath);
                bytes = _vfs.ReadFile(vpath)!;
            }

            var tex = TexFile.Parse(bytes);
            var rgba = TexDecoder.DecodeRgba32(tex);
            if (_texHandle != 0) _gl.DeleteTexture(_texHandle);
            _texHandle = GlUtil.UploadRgba8(_gl, tex.Width, tex.Height, rgba);
            _tex = tex; _texLocation = loc;
            _settings.LastTexPath = vpath; _settings.Save();
        }
        catch (Exception ex) { _status = Loc.F("Texture: {0}", ex.Message); }
    }

    public void Dispose()
    {
        _settings.Save();
        if (_texHandle != 0) _gl.DeleteTexture(_texHandle);
        _model.Dispose();
        _post.Dispose();
        _grid.Dispose();
        _vfs?.Dispose();
    }
}
