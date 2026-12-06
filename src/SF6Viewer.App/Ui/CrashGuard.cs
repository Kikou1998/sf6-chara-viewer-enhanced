using System.Text;

namespace SF6Viewer.App.Ui;

/// <summary>
/// Finds the mod behind a crash. While a costume loads (and for its first frames on screen) a marker file next to the
/// program names the costume and every mod file read so far. A clean finish deletes it; if the program dies instead,
/// even in a way no handler can catch, the next start finds the marker, says which mod files were involved and does
/// not open that costume again by itself. Managed crashes also write crash_log.txt.
/// </summary>
public static class CrashGuard
{
    private static readonly object Lock = new();
    private static readonly List<string> _modFiles = [];
    private static string _what = "";
    private static bool _active;

    /// <summary>Only the main viewer window uses the marker (the pet, editor and test runs share the folder)</summary>
    public static bool MarkerEnabled { get; set; }

    private static string MarkerPath => Path.Combine(AppContext.BaseDirectory, "loading_marker.txt");
    public static string LogPath => Path.Combine(AppContext.BaseDirectory, "crash_log.txt");

    /// <summary>Writes crash_log.txt (and keeps the marker) when the program dies from an unhandled exception.</summary>
    public static void Install()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => e.SetObserved();   // a failed background task is not a crash
    }

    /// <summary>Mod files of the costume on screen, for messages (copy)</summary>
    public static List<string> ModFiles { get { lock (Lock) return [.. _modFiles]; } }

    public static void BeginLoad(string what)
    {
        lock (Lock)
        {
            _what = what;
            _modFiles.Clear();
            _active = true;
            WriteMarker();
        }
    }

    /// <summary>Called by the file system for every file that comes from a mod (any thread).</summary>
    public static void NoteModFile(string description)
    {
        lock (Lock)
        {
            if (_modFiles.Contains(description)) return;
            _modFiles.Add(description);
            if (_active && MarkerEnabled)
                try { File.AppendAllText(MarkerPath, description + Environment.NewLine); } catch (Exception) { }
        }
    }

    /// <summary>The costume showed without a problem: no marker any more.</summary>
    public static void EndLoad()
    {
        lock (Lock)
        {
            if (!_active) return;
            _active = false;
            if (MarkerEnabled) try { File.Delete(MarkerPath); } catch (Exception) { }
        }
    }

    private static void WriteMarker()
    {
        if (!MarkerEnabled) return;
        var sb = new StringBuilder();
        sb.AppendLine(_what);
        foreach (var f in _modFiles) sb.AppendLine(f);
        try { File.WriteAllText(MarkerPath, sb.ToString()); } catch (Exception) { }
    }

    /// <summary>
    /// What the last run was loading when it died: the first line names the costume, the rest are its mod files.
    /// Null when the last run ended normally. Reading it removes the marker.
    /// </summary>
    public static string[]? TakePreviousCrash()
    {
        if (!MarkerEnabled) return null;
        try
        {
            if (!File.Exists(MarkerPath)) return null;
            var lines = File.ReadAllLines(MarkerPath).Where(l => l.Length > 0).ToArray();
            File.Delete(MarkerPath);
            return lines.Length > 0 ? lines : null;
        }
        catch (Exception) { return null; }
    }

    private static void Report(Exception? ex)
    {
        string[] files;
        string what;
        lock (Lock) { files = [.. _modFiles]; what = _what; }
        var sb = new StringBuilder();
        sb.AppendLine($"SF6 Mod & Costume Viewer {Updater.CurrentText} crashed at {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Showing: {(what.Length > 0 ? what : "(nothing loaded yet)")}");
        sb.AppendLine(files.Length > 0 ? "Mod files of this costume:" : "No mod files in this costume.");
        foreach (var f in files) sb.AppendLine("  " + f);
        sb.AppendLine();
        sb.AppendLine(ex?.ToString() ?? "(no exception details)");
        try { File.WriteAllText(LogPath, sb.ToString()); } catch (Exception) { }

        // The next start warns about this costume even when the crash came after loading
        lock (Lock)
        {
            if (MarkerEnabled && what.Length > 0) { _active = true; WriteMarker(); }
        }
        if (MarkerEnabled && Environment.GetEnvironmentVariable("SF6_GUARD_TEST") is null)   // no message box in tests
            try
            {
                System.Windows.Forms.MessageBox.Show(
                    Loc.F("The viewer has to close: {0}\n\nShowing: {1}\n{2}\n\nDetails were saved to {3}", ex?.Message ?? "?", what.Length > 0 ? what : "-",
                        files.Length > 0 ? Loc.T("Mod files in this costume:") + "\n" + string.Join("\n", files.Take(10)) : "", LogPath),
                    "SF6 Mod & Costume Viewer", System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Error);
            }
            catch (Exception) { }
    }
}
