using SF6Viewer.Formats.Hashing;
using SF6Viewer.Formats.Pak;
using System.Text.RegularExpressions;

namespace SF6Viewer.Formats.Vfs;

public enum FileOrigin { Loose, Pak }

public sealed record FileLocation(string Path, FileOrigin Origin, string Container, DateTime TimestampUtc);

/// <summary>
/// RE Engine virtual file system. Lookup order matches the game:
///   1. Paks: patch paks, highest patch number first (re_chunk_000.pak.patch_012.pak > patch_011 > ...), then base paks
///   2. Loose files under {root}/natives/...  (where Fluffy Mod Manager writes mods)
/// The engine reads a loose file only when no pak has the path. Fluffy Mod Manager installs a mod by writing it
/// loose and invalidating that path's pak entry; a loose file whose pak entry is still valid (left over from an
/// uninstalled mod) is never seen by the game. With REFramework's LooseFileLoader on, loose files win instead.
/// Loose files are read from disk on every call, so a reload always sees the newest mod.
/// </summary>
public sealed partial class GameFileSystem : IDisposable
{
    private readonly PakKeys? _keys;
    private List<PakFile> _paks = [];

    public string GameRoot { get; }
    public IReadOnlyList<PakFile> Paks => _paks;
    public List<string> Warnings { get; } = [];

    private GameFileSystem(string root, PakKeys? keys) { GameRoot = root; _keys = keys; }

    public static GameFileSystem Open(string gameRoot, PakKeys? keys = null)
    {
        if (!Directory.Exists(gameRoot)) throw new DirectoryNotFoundException(gameRoot);
        var vfs = new GameFileSystem(Path.GetFullPath(gameRoot), keys);
        vfs.LoadPaks();
        return vfs;
    }

    /// <summary>Reopens paks whose timestamp changed, or that are new (Fluffy may write patch paks), and drops removed ones.</summary>
    public bool RefreshPaks()
    {
        var current = DiscoverPakPaths();
        bool changed = current.Count != _paks.Count
            || current.Where((p, i) => !string.Equals(p, _paks[i].FilePath, StringComparison.OrdinalIgnoreCase)
                                      || File.GetLastWriteTimeUtc(p) != _paks[i].LastWriteTimeUtc).Any();
        if (changed) LoadPaks();
        return changed;
    }

    private void LoadPaks()
    {
        foreach (var p in _paks) p.Dispose();
        Warnings.Clear();
        var list = new List<PakFile>();
        foreach (var path in DiscoverPakPaths())
        {
            try { list.Add(PakFile.Open(path, _keys)); }
            catch (Exception ex) { Warnings.Add($"{Path.GetFileName(path)}: {ex.Message}"); }
        }
        _paks = list;
    }

    /// <summary>Lists paks from highest to lowest priority.</summary>
    private List<string> DiscoverPakPaths()
    {
        var files = Directory.EnumerateFiles(GameRoot, "*.pak", SearchOption.TopDirectoryOnly).ToList();
        foreach (var sub in new[] { "dlc", "pdlc" })
        {
            var dir = Path.Combine(GameRoot, sub);
            if (Directory.Exists(dir)) files.AddRange(Directory.EnumerateFiles(dir, "*.pak", SearchOption.AllDirectories));
        }

        return files
            .OrderByDescending(PatchNumber)
            .ThenByDescending(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int PatchNumber(string path)
    {
        var m = PatchRegex().Match(Path.GetFileName(path));
        return m.Success ? int.Parse(m.Groups[1].Value) : -1;
    }

    [GeneratedRegex(@"\.patch_(\d+)\.pak$", RegexOptions.IgnoreCase)]
    private static partial Regex PatchRegex();

    private string LoosePath(string vpath) => Path.Combine(GameRoot, vpath.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>REFramework's LooseFileLoader (re2_fw_config.txt) makes the game prefer loose files over paks.</summary>
    public bool LooseFirst
    {
        get
        {
            try
            {
                var cfg = Path.Combine(GameRoot, "re2_fw_config.txt");
                var stamp = File.Exists(cfg) ? File.GetLastWriteTimeUtc(cfg) : DateTime.MinValue;
                if (stamp != _looseCfgStamp)
                {
                    _looseCfgStamp = stamp;
                    _looseFirst = stamp != DateTime.MinValue && File.ReadLines(cfg).Any(l =>
                        l.Replace(" ", "").Equals("LooseFileLoader_Enabled=true", StringComparison.OrdinalIgnoreCase));
                }
            }
            catch (IOException) { }
            return _looseFirst;
        }
    }
    private bool _looseFirst;
    private DateTime _looseCfgStamp = DateTime.MaxValue;

    private PakFile? PakWith(ulong hash)
    {
        foreach (var pak in _paks)
            if (pak.Contains(hash)) return pak;
        return null;
    }

    public FileLocation? Locate(string vpath)
    {
        vpath = PathUtil.Normalize(vpath);
        var loose = LoosePath(vpath);
        var pak = LooseFirst && File.Exists(loose) ? null : PakWith(Murmur3.PathHash(vpath));
        if (pak is not null) return new FileLocation(vpath, FileOrigin.Pak, pak.FilePath, pak.LastWriteTimeUtc);
        if (File.Exists(loose)) return new FileLocation(vpath, FileOrigin.Loose, loose, File.GetLastWriteTimeUtc(loose));
        return null;
    }

    /// <summary>A loose file the game never reads, because a pak still has a valid entry for its path.</summary>
    public bool IsShadowedLoose(string vpath)
    {
        vpath = PathUtil.Normalize(vpath);
        return !LooseFirst && File.Exists(LoosePath(vpath)) && PakWith(Murmur3.PathHash(vpath)) is not null;
    }

    public bool Exists(string vpath) => Locate(vpath) is not null;

    public byte[]? ReadFile(string vpath)
    {
        vpath = PathUtil.Normalize(vpath);
        var loose = LoosePath(vpath);
        bool hasLoose = File.Exists(loose);
        if (!(hasLoose && LooseFirst))
        {
            ulong hash = Murmur3.PathHash(vpath);
            foreach (var pak in _paks)
                if (pak.Entries.TryGetValue(hash, out var entry))
                    return pak.Read(entry);
        }
        if (hasLoose)
        {
            using var fs = new FileStream(loose, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buf = new byte[fs.Length];
            fs.ReadExactly(buf);
            return buf;
        }
        return null;
    }

    public void Dispose()
    {
        foreach (var p in _paks) p.Dispose();
        _paks.Clear();
    }
}
