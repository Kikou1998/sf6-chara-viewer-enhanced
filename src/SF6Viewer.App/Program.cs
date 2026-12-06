using System.Numerics;
using ImGuiNET;
using SF6Viewer.App;
using Silk.NET.Input;
using Silk.NET.Maths;
using Silk.NET.OpenGL;
using Silk.NET.OpenGL.Extensions.ImGui;
using Silk.NET.Windowing;

// --snapshot <out.png> <character> <costume> [yawDegrees] [full|head] [color] [motlistLabel clipIndex frame [warmupFrames]]
//   Renders one costume offscreen, saves a PNG, and exits (used for automated render checks; no window appears)
// Single-file builds can't find the GLFW backends by reflection: register them explicitly
Silk.NET.Windowing.Glfw.GlfwWindowing.RegisterPlatform();
Silk.NET.Input.Glfw.GlfwInput.RegisterPlatform();

string[] cli = Environment.GetCommandLineArgs().Skip(1).ToArray();
SF6Viewer.App.Ui.CrashGuard.Install();
// SF6_TUNE="knob=value;...": physics knobs for tests (see Skeleton.PhysTune)
if (Environment.GetEnvironmentVariable("SF6_TUNE") is { } tune) SF6Viewer.App.Rendering.Skeleton.Tune = new SF6Viewer.App.Rendering.Skeleton.PhysTune().With(tune);

// --update-test [install]: checks GitHub for a newer release (and installs it without restarting), no window
if (cli.Length > 0 && cli[0] == "--update-test")
{
    var us = SF6Viewer.App.Ui.ViewerSettings.Load();
    SF6Viewer.App.Ui.Updater.CleanUp();
    Console.WriteLine($"this version {SF6Viewer.App.Ui.Updater.CurrentText}");
    SF6Viewer.App.Ui.Updater.Check(us, manual: true);
    while (SF6Viewer.App.Ui.Updater.Status == SF6Viewer.App.Ui.Updater.State.Checking) Thread.Sleep(100);
    Console.WriteLine($"{SF6Viewer.App.Ui.Updater.Status} {SF6Viewer.App.Ui.Updater.LatestTag} {SF6Viewer.App.Ui.Updater.Error}");
    if (cli.Length > 1 && cli[1] == "install" && SF6Viewer.App.Ui.Updater.Status == SF6Viewer.App.Ui.Updater.State.Available)
    {
        SF6Viewer.App.Ui.Updater.Install(us, restart: false);
        while (SF6Viewer.App.Ui.Updater.Status is SF6Viewer.App.Ui.Updater.State.Available or SF6Viewer.App.Ui.Updater.State.Downloading or SF6Viewer.App.Ui.Updater.State.Installing) Thread.Sleep(200);
        Console.WriteLine($"{SF6Viewer.App.Ui.Updater.Status} {SF6Viewer.App.Ui.Updater.Error}");
    }
    return;
}
bool snapshotMode = cli.Length >= 4 && cli[0] == "--snapshot";
// --uishot <out.png> [auto|zh|en] [char|motion|look|tools]: the whole window with its UI, offscreen (UI checks)
bool uiShot = cli.Length >= 2 && cli[0] == "--uishot";
// --editor [character costume color]: the mod color editor window (import / recolor / export a mod)
bool editorMode = cli.Length > 0 && cli[0] == "--editor";
(int, int, int)? editorStart = editorMode && cli.Length >= 4 && int.TryParse(cli[1], out var ec) && int.TryParse(cli[2], out var eco) && int.TryParse(cli[3], out var ecl) ? (ec, eco, ecl) : null;

// --check [character]: loads every costume (color 1) without a window and prints the strict-mode errors (CpuModel.Errors)
if (cli.Length > 0 && cli[0] == "--check")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    if (Environment.GetEnvironmentVariable("SF6_OVERLAY") is { } checkOverlay) vfs.SetOverlay(checkOverlay.Split(';'));
    foreach (var (ch, costumes) in SF6Viewer.Formats.Vfs.CostumeScanner.Scan(vfs))
    {
        if (cli.Length > 1 && int.Parse(cli[1]) != ch) continue;
        foreach (int co in costumes)
        {
            var preset = SF6Viewer.Formats.Rsz.CostumeColorPreset.Available(vfs, ch, co).Contains(1) ? SF6Viewer.Formats.Rsz.CostumeColorPreset.PresetPath(ch, co, 1) : null;
            var m = SF6Viewer.App.Rendering.ModelLoader.Load(vfs, SF6Viewer.Formats.Vfs.CostumeScanner.Resolve(vfs, ch, co), new HashSet<string>(), preset);
            Console.WriteLine($"esf{ch:000} {co:000}: {m.Errors.Count} errors, {m.Warnings.Count} warnings");
            foreach (var e in m.Errors) Console.WriteLine("    " + e);
        }
    }
    return;
}

// --physcmp <character> <costume> <capturePrefix> [csvOut]: drives the costume's skeleton with a game capture
// (tools/reframework/sf6viewer_capture.lua) and prints how far the viewer's physics bones are from the game's
if (cli.Length >= 4 && cli[0] == "--physcmp")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    int ch = int.Parse(cli[1]), co = int.Parse(cli[2]);
    var m = SF6Viewer.App.Rendering.ModelLoader.Load(vfs, SF6Viewer.Formats.Vfs.CostumeScanner.Resolve(vfs, ch, co), new HashSet<string>(), null, readTextures: false);
    var sk = new SF6Viewer.App.Rendering.Skeleton();
    foreach (var p in m.Parts.OrderBy(p => p.Label.StartsWith("01") ? 0 : 1)) sk.Add(p.Mesh);
    foreach (var p in m.Parts) if (p.Chain is not null) sk.Chains.Add(p.Chain);
    sk.AttachSimulatedBones();
    Console.WriteLine($"esf{ch:000} {co:000}: parts {string.Join(", ", m.Parts.Select(p => p.Label + (p.Chain is null ? "" : " (chain)")))}");
    var cap = SF6Viewer.App.Rendering.PhysicsCapture.Load(cli[3], $"esf{ch:000}v00");
    float amount = Environment.GetEnvironmentVariable("SF6_PHYS_AMOUNT") is { } am ? float.Parse(am, System.Globalization.CultureInfo.InvariantCulture) : 1f;
    // SF6_SWEEP=file: one knob set per line (see Skeleton.PhysTune), one result line each
    if (Environment.GetEnvironmentVariable("SF6_SWEEP") is { } sweep)
        SF6Viewer.App.Rendering.PhysicsCompare.Sweep(sk, cap, File.ReadAllLines(sweep).Where(l => !l.StartsWith('#')));
    else
        SF6Viewer.App.Rendering.PhysicsCompare.Run(sk, cap, cli.Length > 4 ? cli[4] : null, amount);
    return;
}

// --physinfo <character> <costume>: what the physics simulates for a costume (SF6_DEBUG_SIM=1 adds the Havok/cloth groups)
if (cli.Length >= 3 && cli[0] == "--physinfo")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    int ch = int.Parse(cli[1]), co = int.Parse(cli[2]);
    var m = SF6Viewer.App.Rendering.ModelLoader.Load(vfs, SF6Viewer.Formats.Vfs.CostumeScanner.Resolve(vfs, ch, co), new HashSet<string>(), null, readTextures: false);
    foreach (var p in m.Parts) Console.WriteLine($"part {p.Label}: {p.MeshPath} chain {p.ChainPath ?? "-"} ({(p.Location is { } l && vfs.IsModFile(l) ? "mod" : "game")})");
    var sk = new SF6Viewer.App.Rendering.Skeleton();
    foreach (var p in m.Parts.OrderBy(p => p.Label.StartsWith("01") ? 0 : 1)) sk.Add(p.Mesh);
    foreach (var p in m.Parts) if (p.Chain is not null) sk.Chains.Add(p.Chain);
    sk.AttachSimulatedBones();
    foreach (var line in sk.PhysicsReport()) Console.WriteLine(line);
    return;
}

// --motlists <character>: the motion lists the Motion tab offers for a character (tests / debugging)
if (cli.Length >= 2 && cli[0] == "--motlists")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    foreach (var e in SF6Viewer.Formats.Motion.MotionCatalog.Find(vfs, int.Parse(cli[1]))) Console.WriteLine($"{e.Label}  ({e.Path})");
    return;
}

// --clips <character> <motlistLabel>: the clips of one motion list (tests / debugging)
if (cli.Length >= 3 && cli[0] == "--clips")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    var entry = SF6Viewer.Formats.Motion.MotionCatalog.Find(vfs, int.Parse(cli[1]))
        .FirstOrDefault(e => e.Label.Contains(cli[2], StringComparison.OrdinalIgnoreCase));
    if (entry is null) { Console.WriteLine("no motion list matches " + cli[2]); return; }
    var clips = SF6Viewer.Formats.Motion.MotlistFile.Read(vfs.ReadFile(entry.Path) ?? throw new FileNotFoundException(entry.Path));
    foreach (var c in clips) Console.WriteLine($"{c.Name}  {c.FrameCount:0}f  {c.Bones.Count} tracks");
    return;
}

// --camtest <character> <costume> [motlistLabel clipIndex frames inPlace]: drives the auto camera with a motion,
// without a window (render / CI check). Prints the tracked bone focus, the camera target and the yaw over time.
if (cli.Length >= 3 && cli[0] == "--camtest")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    int ch = int.Parse(cli[1]), co = int.Parse(cli[2]);
    var m = SF6Viewer.App.Rendering.ModelLoader.Load(vfs, SF6Viewer.Formats.Vfs.CostumeScanner.Resolve(vfs, ch, co), new HashSet<string>(), null, readTextures: false);
    var sk = new SF6Viewer.App.Rendering.Skeleton();
    foreach (var p in m.Parts.OrderBy(p => p.Label.StartsWith("01") ? 0 : 1)) sk.Add(p.Mesh);
    foreach (var p in m.Parts) if (p.Chain is not null) sk.Chains.Add(p.Chain);
    sk.AttachSimulatedBones();

    var anim = new SF6Viewer.App.AnimationController();
    anim.SetCharacter(vfs, ch);
    if (cli.Length > 3) anim.SelectForSnapshot(vfs, ch, cli[3], cli.Length > 4 ? int.Parse(cli[4]) : 0, 0f);
    anim.InPlace = cli.Length > 6 && bool.TryParse(cli[6], out bool ip) && ip;
    anim.Playing = true;
    Console.WriteLine($"clip {anim.Clip?.Name ?? "(none)"} frames {anim.Clip?.FrameCount ?? 0} inPlace {anim.InPlace}");

    var cam = new SF6Viewer.App.Rendering.OrbitCamera();
    var mn = m.BoundsMin;
    var mx = m.BoundsMax;
    float radius = MathF.Max(0.05f, (mx - mn).Length() * 0.5f);
    cam.Target = (mn + mx) * 0.5f;
    cam.Pitch = 0.08f;
    cam.Distance = radius / MathF.Sin(cam.FovY * 0.5f) * 0.9f;
    var auto = new SF6Viewer.App.Rendering.AutoCamera { Enabled = true, Orbit = true, OrbitSpeed = cli.Length > 7 ? float.Parse(cli[7]) : 18f };

    int frames = cli.Length > 5 ? int.Parse(cli[5]) : 240;
    float yaw0 = cam.Yaw;
    Vector3 startHip = default, focus = default;
    for (int f = 0; f < frames; f++)
    {
        anim.Update(1f / 60f, sk);
        focus = SF6Viewer.App.Rendering.AutoCamera.Focus(sk, mn, mx);
        if (f == 0) startHip = focus;
        auto.Update(1f / 60f, cam, focus, false);
        if (f % 60 == 0 || f == frames - 1)
            Console.WriteLine($"frame {f,4}: focus {Vec(focus)} target {Vec(cam.Target)} yaw {(cam.Yaw - yaw0) * 180f / MathF.PI,7:F1}deg dist {cam.Distance:F2}");
    }
    float yawDeg = (cam.Yaw - yaw0) * 180f / MathF.PI;
    Console.WriteLine($"character moved {Vec(focus - startHip)}");
    Console.WriteLine($"follow error {Vector3.Distance(cam.Target, focus):F4}  yaw turned {yawDeg:F1}deg  expected {auto.OrbitSpeed * frames / 60f:F1}deg");
    return;
}

static string Vec(Vector3 v) => $"({v.X,6:F2},{v.Y,6:F2},{v.Z,6:F2})";

// --physfit <listFile> [startKnobs]: fits the physics knobs to several captures; each line of the list: character costume capturePrefix
if (cli.Length >= 2 && cli[0] == "--physfit")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    var sets = new List<(string, SF6Viewer.App.Rendering.Skeleton, SF6Viewer.App.Rendering.PhysicsCapture)>();
    foreach (var line in File.ReadAllLines(cli[1]).Where(l => l.Trim().Length > 0 && !l.StartsWith('#')))
    {
        var f = line.Split(' ', 3);
        int ch = int.Parse(f[0]), co = int.Parse(f[1]);
        var m = SF6Viewer.App.Rendering.ModelLoader.Load(vfs, SF6Viewer.Formats.Vfs.CostumeScanner.Resolve(vfs, ch, co), new HashSet<string>(), null, readTextures: false);
        var sk = new SF6Viewer.App.Rendering.Skeleton();
        foreach (var p in m.Parts.OrderBy(p => p.Label.StartsWith("01") ? 0 : 1)) sk.Add(p.Mesh);
        foreach (var p in m.Parts) if (p.Chain is not null) sk.Chains.Add(p.Chain);
        sk.AttachSimulatedBones();
        sets.Add(($"esf{ch:000} {co:000} {Path.GetFileName(f[2])}", sk, SF6Viewer.App.Rendering.PhysicsCapture.Load(f[2], $"esf{ch:000}v00")));
    }
    var knobs = (Environment.GetEnvironmentVariable("SF6_KNOBS") ?? "DampAdd:0.05:0:0.6,Carry:0.2:0:1,LimitScale:0.2:0.2:1.5,SpringAdd:0.02:0:0.3,GravScale:0.2:0:2,HavokKeep:0.05:0.3:0.99,HavokPull:0.01:0:0.3,HavokMax:15:10:120,ClothKeep:0.05:0.3:0.99")
        .Split(',').Select(k => k.Split(':')).Select(k => (k[0], float.Parse(k[1], System.Globalization.CultureInfo.InvariantCulture), float.Parse(k[2], System.Globalization.CultureInfo.InvariantCulture), float.Parse(k[3], System.Globalization.CultureInfo.InvariantCulture))).ToArray();
    SF6Viewer.App.Rendering.PhysicsCompare.Fit(sets, cli.Length > 2 ? cli[2] : "", knobs, int.Parse(Environment.GetEnvironmentVariable("SF6_ROUNDS") ?? "8"));
    return;
}

// --export <character> <costume> <color> <outFolder> [modName]: exports the saved recolor of a costume as a mod (tests;
// SF6_EXPORT_SLOT=n: to costume slot n)
if (cli.Length >= 5 && cli[0] == "--export")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    if (Environment.GetEnvironmentVariable("SF6_OVERLAY") is { } ovl) vfs.SetOverlay(ovl.Split(';'));
    int ch = int.Parse(cli[1]), co = int.Parse(cli[2]), col = int.Parse(cli[3]);
    var edits = SF6Viewer.App.Rendering.MaterialEditStore.Load(true).For(SF6Viewer.App.Rendering.MaterialEditStore.CostumeKey(ch, co));
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var res = SF6Viewer.App.Editing.RecolorExporter.Run(new(vfs, ch, co, col > 0 ? SF6Viewer.Formats.Rsz.CostumeColorPreset.PresetPath(ch, co, col) : null, edits,
        cli[4], cli.Length > 5 ? cli[5] : "Test Recolor", "tester", "", null, Environment.GetEnvironmentVariable("SF6_EXPORT_ONLY_RECOLOR") is null,
        Environment.GetEnvironmentVariable("SF6_EXPORT_FORMAT") switch { "pak" => SF6Viewer.App.Editing.ExportFormat.Pak, "folder" => SF6Viewer.App.Editing.ExportFormat.Folder, _ => SF6Viewer.App.Editing.ExportFormat.Auto },
        Environment.GetEnvironmentVariable("SF6_EXPORT_SLOT") is { } slot ? int.Parse(slot) : null), s => Console.WriteLine($"[{sw.Elapsed.TotalSeconds:F1}s] {s}"));
    Console.WriteLine(res.Ok ? $"OK {res.ModFolder}" : "FAILED");
    return;
}

// --physfiles <character> <costume>...: the costumes' cloth / joint driver files (tests)
if (cli.Length >= 3 && cli[0] == "--physfiles")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    if (Environment.GetEnvironmentVariable("SF6_OVERLAY") is { } ovl) vfs.SetOverlay(ovl.Split(';'));
    int ch = int.Parse(cli[1]);
    foreach (var c in cli.Skip(2))
    {
        Console.WriteLine($"== {ch:000}/{int.Parse(c):000}");
        foreach (var f in SF6Viewer.App.Editing.RecolorExporter.PhysicsFiles(vfs, ch, int.Parse(c)))
            Console.WriteLine($"  {f}  {(vfs.Locate(f) is { } l && vfs.IsModFile(l) ? "(mod)" : "")}");
    }
    return;
}

// --pet [character costume color]: desktop pet window (see PetHost)
if (cli.Length > 0 && cli[0] == "--pet") { SF6Viewer.App.DesktopPet.PetHost.Run(cli); return; }

// Only the main viewer window keeps the "what was loading" marker (it remembers the costume that crashed it)
SF6Viewer.App.Ui.CrashGuard.MarkerEnabled = (!snapshotMode && !uiShot && !editorMode) || Environment.GetEnvironmentVariable("SF6_GUARD_TEST") is not null;

var bootSettings = SF6Viewer.App.Ui.ViewerSettings.Load();
float bootScale = SF6Viewer.App.Ui.Theme.ResolveScale(bootSettings.UiScale);
int bootW = (int)(1600 * bootScale), bootH = (int)(900 * bootScale);
try
{
    var screen = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);
    if (bootH > screen.Height * 0.92f) { float k = screen.Height * 0.92f / bootH; bootW = (int)(bootW * k); bootH = (int)(bootH * k); }
    if (bootW > screen.Width * 0.92f) { float k = screen.Width * 0.92f / bootW; bootW = (int)(bootW * k); bootH = (int)(bootH * k); }
}
catch { /* keep 1600x900 */ }

var options = WindowOptions.Default with
{
    IsVisible = !snapshotMode && !uiShot,
    Size = new Vector2D<int>(snapshotMode || uiShot ? 1600 : bootW, snapshotMode || uiShot ? 900 : bootH),
    Title = editorMode ? "SF6 Mod Color Editor" : "SF6 Mod & Costume Viewer",
    API = new GraphicsAPI(ContextAPI.OpenGL, ContextProfile.Core, ContextFlags.ForwardCompatible, new APIVersion(3, 3)),
    Samples = 4,
};

// --uishot on a bigger virtual screen (e.g. SF6_UISHOT_SIZE=2560x1440) to preview the UI at 4K
if (uiShot && Environment.GetEnvironmentVariable("SF6_UISHOT_SIZE") is { } shotSize)
{
    var sizeParts = shotSize.Split('x');
    if (sizeParts.Length == 2 && int.TryParse(sizeParts[0], out int sw) && int.TryParse(sizeParts[1], out int sh))
        options = options with { Size = new Vector2D<int>(sw, sh) };
}
using var window = Window.Create(options);
GL gl = null!;
IInputContext? input = null;
ImGuiController? imgui = null;
SF6Viewer.App.Rendering.OffscreenUi? ui = null;   // --uishot: ImGui without an input context
ViewerApp app = null!;
Vector2? lastMouse = null;

window.Load += () =>
{
    if (!snapshotMode && !uiShot) SF6Viewer.App.Ui.WindowIcon.Apply(window);
    gl = window.CreateOpenGL();
    var uiSettings = SF6Viewer.App.Ui.ViewerSettings.Load();
    SF6Viewer.App.Ui.Loc.Set(uiShot && cli.Length > 2 ? cli[2] : uiSettings.Language);
    SF6Viewer.App.Ui.Theme.Scale = SF6Viewer.App.Ui.Theme.ResolveScale(uiSettings.UiScale);
    // --snapshot draws one offscreen frame and never looks at the mouse or keyboard: skip the input window entirely
    if (uiShot)
    {
        // Offscreen UI check: no input context (machines without a gamepad cannot create one), just ImGui + a renderer
        ui = new SF6Viewer.App.Rendering.OffscreenUi(gl, uiSettings.GameRoot);
    }
    else if (!snapshotMode)
    {
        input = window.CreateInput();
        imgui = new ImGuiController(gl, window, input, () => SF6Viewer.App.Ui.Theme.Setup(uiSettings.GameRoot));
    }
    app = new ViewerApp(gl, editorStart, editorMode: editorMode || (uiShot && cli.Length > 3 && cli[3] == "mod"));
    if (uiShot) app.ForceTab = cli.Length > 3 ? cli[3] : "char";
    // Fullscreen button in the 3D view: same window, toggled with F11-style semantics
    // Borderless fullscreen (like WoW / Dota 2): no video mode switch, just an undecorated window at monitor size
    bool fullscreen = false;
    var savedBorder = WindowBorder.Resizable;
    var savedPosition = new Vector2D<int>(0, 0);
    var savedSize = new Vector2D<int>(1600, 900);
    bool savedTopMost = false;
    // Only stay above the desktop while the viewer itself is focused: Alt-Tab (or clicking another window)
    // must bring that window to the front instead of leaving a topmost fullscreen window in the way.
    window.FocusChanged += focused =>
    {
        if (!fullscreen) return;
        try { window.TopMost = focused; } catch { }
    };
    app.IsFullscreen = () => fullscreen;
    app.ToggleFullscreen = () =>
    {
        try
        {
            if (!fullscreen)
            {
                savedBorder = window.WindowBorder;
                savedPosition = window.Position;
                savedSize = window.Size;
                savedTopMost = window.TopMost;
                // Silk's IMonitor.Bounds is the WORK area (taskbar excluded); the video mode is the full screen.
                var monitor = window.Monitor;
                var area = monitor?.Bounds ?? new Rectangle<int>(0, 0, savedSize.X, savedSize.Y);
                var resolution = area.Size;
                if (monitor is { } m && m.VideoMode.Resolution is { } modeSize) resolution = modeSize;
                if (resolution.X <= 0 || resolution.Y <= 0) resolution = area.Size;
                window.WindowBorder = WindowBorder.Hidden;
                window.Position = new Vector2D<int>(area.Origin.X, area.Origin.Y);
                window.Size = new Vector2D<int>(resolution.X, resolution.Y);
                window.TopMost = true;   // raise after resizing, so the window covers the taskbar area
                fullscreen = true;
            }
            else
            {
                window.TopMost = savedTopMost;
                window.WindowBorder = savedBorder;
                window.Position = savedPosition;
                window.Size = savedSize;
                fullscreen = false;
            }
        }
        catch { /* the backend refused; keep the current state */ }
    };
    if (uiShot) app.AutoCam.Enabled = false;   // UI screenshots compare the layout, not a turning camera
    // SF6_UPDATE_PREVIEW: --uishot with the "update available" window (needs a build with an older -p:Version)
    if (uiShot && Environment.GetEnvironmentVariable("SF6_UPDATE_PREVIEW") is not null)
    {
        SF6Viewer.App.Ui.Updater.Check(app.Settings, manual: true);
        while (SF6Viewer.App.Ui.Updater.Status == SF6Viewer.App.Ui.Updater.State.Checking) Thread.Sleep(100);
    }
    // Updates: only the main viewer window looks (not the editor, pet or test runs)
    if (!snapshotMode && !uiShot && !editorMode)
    {
        SF6Viewer.App.Ui.Updater.CleanUp();
        if (app.Settings.CheckUpdates) SF6Viewer.App.Ui.Updater.Check(app.Settings, manual: false);
    }

    if (input is null) return;   // --snapshot
    var keyboard = input.Keyboards.FirstOrDefault();
    if (keyboard is not null) app.GetClipboard = () => keyboard.ClipboardText;

    foreach (var kb in input.Keyboards)
        kb.KeyDown += (k, key, _) =>
        {
            if (key == Key.F5) app.Reload();

            // Silk.NET's ImGuiController doesn't connect the clipboard, so handle Ctrl+V here
            bool ctrl = k.IsKeyPressed(Key.ControlLeft) || k.IsKeyPressed(Key.ControlRight);
            if (ctrl && key == Key.V && ImGui.GetIO().WantTextInput)
            {
                var text = k.ClipboardText;
                if (!string.IsNullOrEmpty(text))
                    ImGui.GetIO().AddInputCharactersUTF8(text.ReplaceLineEndings("").Trim());
            }
        };

    foreach (var mouse in input.Mice)
    {
        mouse.MouseMove += (m, pos) =>
        {
            var prev = lastMouse ?? pos;
            lastMouse = pos;
            if (ImGui.GetIO().WantCaptureMouse) return;
            var d = pos - prev;
            if (m.IsButtonPressed(MouseButton.Left)) app.Camera.Orbit(d.X, d.Y);
            else if (m.IsButtonPressed(MouseButton.Right) || m.IsButtonPressed(MouseButton.Middle)) app.Camera.Pan(d.X, d.Y);
        };
        mouse.Scroll += (_, wheel) =>
        {
            if (!ImGui.GetIO().WantCaptureMouse) app.Camera.Zoom(wheel.Y);
        };
    }
};

int snapStage = 0, uiFrames = 0;
window.Render += dt =>
{
    if (snapshotMode)
    {
        // Wait for the startup load, switch to the requested costume, wait again, then capture
        app.Update();
        if (app.IsLoading) return;
        if (snapStage == 0) { app.SelectCostume(int.Parse(cli[2]), int.Parse(cli[3]), cli.Length > 6 ? int.Parse(cli[6]) : 1); snapStage = 1; return; }
        if (cli.Length > 7) app.SetAnimationForSnapshot(cli[7], cli.Length > 8 ? int.Parse(cli[8]) : 0, cli.Length > 9 ? float.Parse(cli[9]) : 0f);
        if (cli.Length > 10) app.WarmUpForSnapshot(int.Parse(cli[10]));
        app.FrameForSnapshot(cli.Length > 4 ? float.Parse(cli[4]) : 0f, cli.Length > 5 ? cli[5] : "full");
        // SF6_AUTOCAM=<frames>: run the auto camera before the capture (render checks for the follow / orbit feature)
        if (Environment.GetEnvironmentVariable("SF6_AUTOCAM") is { } autoCamFrames)
            app.AutoCamForSnapshot(int.TryParse(autoCamFrames, out int acn) ? acn : 120);
        else app.AutoCam.Enabled = false;   // --snapshot keeps the framing it asked for
        SF6Viewer.App.Rendering.Snapshot.Capture(gl, 1024, 1024, (w, h) => app.RenderScene(w, h), cli[1]);
        Console.WriteLine(app.Status);
        foreach (var w in app.Warnings) Console.WriteLine("  warning: " + w);
        window.Close();
        return;
    }

    var fb = window.FramebufferSize;
    if (uiShot)
    {
        app.ApplyPendingUiScale();
        // SF6_UISHOT_SCALE_TEST=<scale>: change the UI scale mid-screenshot (tests the live font rebuild)
        if (uiFrames == 60 && Environment.GetEnvironmentVariable("SF6_UISHOT_SCALE_TEST") is { } scaleTest)
            SF6Viewer.App.Ui.Theme.Rebuild(gl, app.Settings.GameRoot, float.Parse(scaleTest, System.Globalization.CultureInfo.InvariantCulture));
        ui!.NewFrame(fb.X, fb.Y, (float)dt);
        app.Update();
        app.DrawUi();
        if (app.IsLoading || ++uiFrames < 120) { ui.Render(fb.X, fb.Y); return; }
        SF6Viewer.App.Rendering.Snapshot.Capture(gl, fb.X, fb.Y, (w, h) => { app.RenderScene(w, h); ui.Render(w, h); }, cli[1]);
        window.Close();
        return;
    }
    app.ApplyPendingUiScale();
    imgui!.Update((float)dt);
    app.RenderScene(fb.X, fb.Y);
    app.DrawUi();
    imgui!.Render();
};

window.FramebufferResize += size => gl.Viewport(size);

window.Closing += () =>
{
    app.Dispose();
    ui?.Dispose();
    imgui?.Dispose();
    input?.Dispose();
    gl.Dispose();
};

window.Run();
