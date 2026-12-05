namespace SF6Viewer.App.Ui;

/// <summary>Windows file and folder pickers on their own STA thread, so the render loop keeps running. Poll IsCompleted.</summary>
public static class Dialogs
{
    private static Task<string?> RunSta(Func<string?> show)
    {
        var tcs = new TaskCompletionSource<string?>();
        var thread = new Thread(() =>
        {
            try { tcs.SetResult(show()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    public static Task<string?> PickFile(string title, string filter) => RunSta(() =>
    {
        using var dlg = new System.Windows.Forms.OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true };
        return dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dlg.FileName : null;
    });

    public static Task<string?> PickFolder(string title, string? initial) => RunSta(() =>
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = title, UseDescriptionForTitle = true, ShowNewFolderButton = true,
            InitialDirectory = Directory.Exists(initial) ? initial! : "",
        };
        return dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dlg.SelectedPath : null;
    });

    /// <summary>Opens a folder in Explorer</summary>
    public static void Reveal(string path)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true }); }
        catch { }
    }
}
