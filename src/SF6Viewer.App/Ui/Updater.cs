using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Numerics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using ImGuiNET;

namespace SF6Viewer.App.Ui;

/// <summary>
/// Checks GitHub for a newer release and installs it in place. There is no installer: the release zip holds the exe
/// and its two DLLs. Windows lets a running exe (and loaded DLLs) be renamed but not overwritten, so each file is
/// renamed to "*.old", the new one moved in, and the program restarted; the next start deletes the .old files.
/// Settings (viewer_settings.json, pet_settings.json, color_edits.json) aren't in the zip, so they stay.
/// Only GitHub's public API is contacted, with a generic User-Agent.
/// </summary>
public static class Updater
{
    // Fork: this must point at YOUR repository, otherwise the viewer offers the original author's
    // releases and "Update now" would replace this build with the upstream one.
    private const string Repo = "Kikou1998/sf6-chara-viewer-enhanced";
    public const string ReleasesPage = $"https://github.com/{Repo}/releases/latest";

    public enum State { Idle, Checking, UpToDate, Available, Downloading, Installing, Installed, Failed }

    public static State Status { get; private set; }
    public static string Error { get; private set; } = "";
    public static string LatestTag { get; private set; } = "";
    public static string Notes { get; private set; } = "";
    public static string ReleaseUrl { get; private set; } = ReleasesPage;
    /// <summary>0..1 while downloading</summary>
    public static float Progress { get; private set; }
    /// <summary>The "update available" window is open</summary>
    public static bool ShowPrompt { get; set; }

    private const string ReplacedList = "_update_replaced.txt";   // the "*.old" files the last update left
    private const string UpdateMarker = ".sf6modviewer_update";     // marks the "_update" work folder as ours
    /// <summary>The release zip's files an update replaces: the program and its DLLs. Text files (README, LICENSE) are left
    /// alone, as a same-named file next to the exe may be the user's own.</summary>
    private static bool Replaceable(string name) =>
        name.Equals("SF6ModViewer.exe", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

    private static string _assetUrl = "", _assetSha256 = "";
    private static long _assetSize;

    public static Version Current
    {
        get
        {
            var v = Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
        }
    }
    public static string CurrentText => $"v{Current}";

    private static readonly HttpClient Http = CreateClient();
    private static HttpClient CreateClient()
    {
        var h = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        h.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SF6ModViewer", Current.ToString()));
        return h;
    }

    /// <summary>Removes the files the last update replaced (still in use if an old pet window runs: tried again next time)</summary>
    public static void CleanUp()
    {
        try
        {
            // Only the files the update itself renamed (listed when it ran): the program may sit in a folder like
            // Downloads, where other "*.old" files belong to someone else
            var list = Path.Combine(AppContext.BaseDirectory, ReplacedList);
            if (File.Exists(list))
            {
                var left = new List<string>();
                foreach (var name in File.ReadAllLines(list).Where(l => l.EndsWith(".old") && Path.GetFileName(l) == l))
                {
                    var f = Path.Combine(AppContext.BaseDirectory, name);
                    try { if (File.Exists(f)) File.Delete(f); } catch { left.Add(name); }
                }
                if (left.Count > 0) File.WriteAllLines(list, left); else File.Delete(list);
            }
            var tmp = Path.Combine(AppContext.BaseDirectory, "_update");
            if (Directory.Exists(tmp) && File.Exists(Path.Combine(tmp, UpdateMarker))) Directory.Delete(tmp, true);
        }
        catch { }
    }

    /// <param name="manual">From the "Check now" button: opens the window even for a skipped version</param>
    public static void Check(ViewerSettings settings, bool manual)
    {
        if (Status is State.Checking or State.Downloading or State.Installing) return;
        Status = State.Checking;
        Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repo}/releases/latest");
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                using var resp = await Http.SendAsync(req, cts.Token);
                resp.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
                var root = doc.RootElement;
                var tag = root.GetProperty("tag_name").GetString() ?? "";
                if (!Version.TryParse(tag.TrimStart('v', 'V'), out var latest)) throw new InvalidDataException($"Unknown version \"{tag}\"");
                latest = new Version(latest.Major, latest.Minor, Math.Max(latest.Build, 0));
                LatestTag = tag;
                Notes = PlainText(root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "");
                ReleaseUrl = root.TryGetProperty("html_url", out var u) ? u.GetString() ?? ReleasesPage : ReleasesPage;
                _assetUrl = _assetSha256 = "";
                foreach (var a in root.GetProperty("assets").EnumerateArray())
                {
                    var name = a.GetProperty("name").GetString() ?? "";
                    if (!name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase)) continue;
                    _assetUrl = a.GetProperty("browser_download_url").GetString() ?? "";
                    _assetSize = a.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                    // GitHub lists "sha256:..." for each uploaded file
                    if (a.TryGetProperty("digest", out var d) && d.GetString() is { } dg && dg.StartsWith("sha256:"))
                        _assetSha256 = dg["sha256:".Length..].ToLowerInvariant();
                    break;
                }
                if (latest <= Current) { Status = State.UpToDate; return; }
                Status = State.Available;
                ShowPrompt = manual || settings.SkippedVersion != tag;
            }
            catch (Exception e)
            {
                Error = e is TaskCanceledException ? Loc.T("No answer from GitHub") : e.Message;
                Status = State.Failed;
            }
        });
    }

    public static bool CanInstall => _assetUrl.Length > 0;

    /// <summary>Release notes are Markdown: shown as plain text (no **, `, heading marks; tables left out)</summary>
    private static string PlainText(string md)
    {
        var lines = md.ReplaceLineEndings("\n").Split('\n')
            .Where(l => !l.TrimStart().StartsWith('|'))
            .Select(l => l.TrimStart().StartsWith('#') ? l.TrimStart('#', ' ') : l)
            .Select(l => l.Replace("**", "").Replace("`", ""))
            .Select(l => l.Replace("→", "->"));   // the UI font has no arrow
        return string.Join('\n', lines).Trim();
    }

    /// <summary>Downloads the release zip, swaps the program's files and restarts it.</summary>
    /// <param name="restart">false only for --update-test: the files are swapped, nothing restarts</param>
    public static void Install(ViewerSettings settings, bool restart = true)
    {
        if (Status != State.Available || !CanInstall) return;
        Status = State.Downloading;
        Progress = 0;
        Task.Run(async () =>
        {
            var dir = AppContext.BaseDirectory;
            var work = Path.Combine(dir, "_update");   // same drive as the program, so files can be moved in
            var moved = new List<(string target, string old)>();
            try
            {
                if (Directory.Exists(work))
                {
                    if (!File.Exists(Path.Combine(work, UpdateMarker)))
                        throw new IOException(Loc.F("A folder named \"{0}\" is next to the program; move or rename it, then try again.", "_update"));
                    Directory.Delete(work, true);
                }
                Directory.CreateDirectory(work);   // also fails early when the folder isn't writable
                File.WriteAllText(Path.Combine(work, UpdateMarker), "SF6 Mod Viewer update download (deleted after the update)");
                var zip = Path.Combine(work, "update.zip");
                using (var resp = await Http.GetAsync(_assetUrl, HttpCompletionOption.ResponseHeadersRead))
                {
                    resp.EnsureSuccessStatusCode();
                    long total = resp.Content.Headers.ContentLength ?? _assetSize;
                    await using var src = await resp.Content.ReadAsStreamAsync();
                    await using var dst = File.Create(zip);
                    var buf = new byte[1 << 16];
                    long done = 0;
                    int n;
                    while ((n = await src.ReadAsync(buf)) > 0)
                    {
                        await dst.WriteAsync(buf.AsMemory(0, n));
                        done += n;
                        if (total > 0) Progress = (float)done / total;
                    }
                }
                if (_assetSha256.Length > 0)
                {
                    await using var f = File.OpenRead(zip);
                    var hash = Convert.ToHexString(await SHA256.HashDataAsync(f)).ToLowerInvariant();
                    if (hash != _assetSha256) throw new InvalidDataException(Loc.T("The download is damaged (checksum does not match)"));
                }

                Status = State.Installing;
                var files = Path.Combine(work, "files");
                ZipFile.ExtractToDirectory(zip, files);
                // The zip holds the files at its top (or inside one folder)
                var top = Directory.GetFiles(files).Length == 0 && Directory.GetDirectories(files) is [var only] ? only : files;
                var exeName = Path.GetFileName(Environment.ProcessPath ?? "SF6ModViewer.exe");
                if (!File.Exists(Path.Combine(top, "SF6ModViewer.exe"))) throw new InvalidDataException("SF6ModViewer.exe is not in the download");

                foreach (var file in Directory.GetFiles(top))
                {
                    var name = Path.GetFileName(file);
                    if (!Replaceable(name)) continue;
                    // The program keeps the name the user gave it
                    var target = Path.Combine(dir, name.Equals("SF6ModViewer.exe", StringComparison.OrdinalIgnoreCase) ? exeName : name);
                    if (File.Exists(target))
                    {
                        var old = target + ".old";
                        File.Move(target, old, true);
                        moved.Add((target, old));
                    }
                    File.Move(file, target, true);
                }
                File.WriteAllLines(Path.Combine(dir, ReplacedList), moved.Select(m => Path.GetFileName(m.old)));
                settings.Save();
                if (!restart) { Directory.Delete(work, true); Status = State.Installed; return; }
                Process.Start(new ProcessStartInfo(Path.Combine(dir, exeName)) { UseShellExecute = false, WorkingDirectory = dir });
                Environment.Exit(0);
            }
            catch (Exception e)
            {
                // Put the old files back
                foreach (var (target, old) in moved) { try { File.Move(old, target, true); } catch { } }
                try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { }
                Error = e is UnauthorizedAccessException ? Loc.T("This folder can't be written to. Download the new version from the release page instead.") : e.Message;
                Status = State.Failed;
                ShowPrompt = true;
            }
        });
    }

    public static void OpenReleasePage()
    {
        try { Process.Start(new ProcessStartInfo(ReleaseUrl) { UseShellExecute = true }); } catch { }
    }

    /// <summary>The "update available" window (also shows the download and errors from it)</summary>
    public static void DrawPrompt(ViewerSettings settings)
    {
        if (!ShowPrompt) return;
        var io = ImGui.GetIO();
        var size = new Vector2(MathF.Min(520, io.DisplaySize.X - 40), MathF.Min(420, io.DisplaySize.Y - 40));
        ImGui.SetNextWindowPos(io.DisplaySize * 0.5f, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSize(size, ImGuiCond.Appearing);
        bool open = true;
        bool busy = Status is State.Downloading or State.Installing;
        if (!ImGui.Begin(Loc.T("Update available") + "##update", ref open, ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings))
        { ImGui.End(); if (!open && !busy) ShowPrompt = false; return; }
        if (!open && !busy) ShowPrompt = false;

        ImGui.TextWrapped(Loc.F("Version {0} is out (you have {1}).", LatestTag, CurrentText));
        ImGui.Spacing();
        float buttonsH = ImGui.GetFrameHeightWithSpacing() * 2 + ImGui.GetStyle().ItemSpacing.Y;
        ImGui.BeginChild("##notes", new Vector2(0, -buttonsH), ImGuiChildFlags.Border, ImGuiWindowFlags.None);
        ImGui.TextWrapped(Notes.Length > 0 ? Notes : Loc.T("(no release notes)"));
        ImGui.EndChild();

        switch (Status)
        {
            case State.Downloading:
                ImGui.ProgressBar(Progress, new Vector2(-1, 0), Loc.F("Downloading... {0:0}%", Progress * 100));
                break;
            case State.Installing:
                ImGui.TextUnformatted(Loc.T("Installing, the program restarts in a moment..."));
                break;
            case State.Failed:
                ImGui.TextColored(Theme.Warn, Loc.F("Update failed: {0}", Error));
                break;
            default:
                ImGui.TextDisabled(Loc.T("Your settings and color edits are kept."));
                break;
        }

        ImGui.BeginDisabled(busy);
        if (Status == State.Available && CanInstall)
        {
            if (Theme.PrimaryButton(Loc.T("Update now") + "##upd", Vector2.Zero)) Install(settings);
            ImGui.SameLine();
        }
        if (ImGui.Button(Loc.T("Release page") + "##updpage")) OpenReleasePage();
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("Later") + "##updlater")) ShowPrompt = false;
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("Skip this version") + "##updskip")) { settings.SkippedVersion = LatestTag; settings.Save(); ShowPrompt = false; }
        ImGui.EndDisabled();
        ImGui.End();
    }

    /// <summary>Tools tab section: version, check at startup, check now</summary>
    public static void DrawSettings(ViewerSettings settings)
    {
        ImGui.SeparatorText(Loc.T("Updates"));
        ImGui.TextUnformatted(Loc.F("This version: {0}", CurrentText));
        bool auto = settings.CheckUpdates;
        if (ImGui.Checkbox(Loc.T("Check for updates at startup"), ref auto)) { settings.CheckUpdates = auto; settings.Save(); }
        ImGui.BeginDisabled(Status is State.Checking or State.Downloading or State.Installing);
        if (ImGui.Button(Loc.T("Check now") + "##updcheck")) Check(settings, manual: true);
        ImGui.EndDisabled();
        ImGui.SameLine();
        switch (Status)
        {
            case State.Checking: ImGui.TextDisabled(Loc.T("Checking...")); break;
            case State.UpToDate: ImGui.TextColored(Theme.Mod, Loc.T("You have the latest version")); break;
            case State.Available:
                if (ImGui.SmallButton(Loc.F("{0} is available", LatestTag) + "##updshow")) ShowPrompt = true;
                break;
            case State.Failed: ImGui.TextColored(Theme.Warn, Loc.F("Check failed: {0}", Error)); break;
            default: ImGui.TextUnformatted(""); break;   // ends the line the button started
        }
    }
}
