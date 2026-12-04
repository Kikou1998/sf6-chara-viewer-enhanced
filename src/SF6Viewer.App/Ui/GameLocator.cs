using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace SF6Viewer.App.Ui;

/// <summary>Validates the SF6 game folder, finds it automatically through Steam, and opens the folder picker.</summary>
public static partial class GameLocator
{
    private const string GameFolderName = "Street Fighter 6";

    public static bool IsGameRoot(string? dir) =>
        !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) &&
        (File.Exists(Path.Combine(dir, "re_chunk_000.pak")) || File.Exists(Path.Combine(dir, "StreetFighter6.exe")));

    /// <summary>If the user picked a subfolder (natives, dlc, ...), walks up to the actual game root.</summary>
    public static string? Normalize(string? dir)
    {
        for (var d = string.IsNullOrWhiteSpace(dir) ? null : new DirectoryInfo(dir.Trim().Trim('"')); d is not null; d = d.Parent)
            if (IsGameRoot(d.FullName)) return d.FullName;
        return null;
    }

    /// <summary>Checks every Steam library listed in libraryfolders.vdf, then falls back to X:\SteamLibrary on each drive.</summary>
    public static string? FindSf6()
    {
        var libraries = new List<string>();
        try
        {
            var steam = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string
                        ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string;
            if (steam is not null)
            {
                libraries.Add(steam);
                var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf))
                    foreach (Match m in VdfPathRegex().Matches(File.ReadAllText(vdf)))
                        libraries.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
            }
        }
        catch { /* registry or file unreadable: fall through to the drive scan */ }

        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
            libraries.Add(Path.Combine(drive.Name, "SteamLibrary"));

        return libraries
            .Select(lib => Path.Combine(lib, "steamapps", "common", GameFolderName))
            .FirstOrDefault(IsGameRoot);
    }

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"")]
    private static partial Regex VdfPathRegex();

    /// <summary>
    /// Opens the Windows folder picker on its own STA thread so the render loop keeps running.
    /// The caller checks IsCompleted each frame.
    /// </summary>
    public static Task<string?> PickFolderAsync(string? initialDir)
    {
        var tcs = new TaskCompletionSource<string?>();
        var thread = new Thread(() =>
        {
            try
            {
                using var dlg = new System.Windows.Forms.FolderBrowserDialog
                {
                    Description = "選擇 Street Fighter 6 遊戲資料夾（裡面有 StreetFighter6.exe / re_chunk_000.pak）",
                    UseDescriptionForTitle = true,
                    ShowNewFolderButton = false,
                    InitialDirectory = Directory.Exists(initialDir) ? initialDir! : "",
                };
                tcs.SetResult(dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dlg.SelectedPath : null);
            }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }
}
