using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.Formats.Motion;

/// <param name="Label">Short name shown in the UI, e.g. "basic/idle"</param>
public sealed record MotlistEntry(string Label, string Path, FileLocation Location);

/// <summary>
/// Finds a character's motion lists. Paks store only hashes, so names come from a pattern list
/// (taken from the SF6 release file list) and each candidate is checked for existence.
/// Facial motion lists are left out (they drive the face rig, not the body).
/// </summary>
public static class MotionCatalog
{
    public const string MotlistVersion = "653";

    private static readonly Lazy<string[]> Patterns = new(() =>
    {
        using var s = typeof(MotionCatalog).Assembly.GetManifestResourceStream("motlist_patterns.txt")
            ?? throw new InvalidOperationException("Embedded motlist pattern list not found");
        using var reader = new StreamReader(s);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                     .Where(l => !l.StartsWith('#')).ToArray();
    });

    public static List<MotlistEntry> Find(GameFileSystem vfs, int character)
    {
        var c = character.ToString("000");
        var list = new List<MotlistEntry>();
        foreach (var pattern in Patterns.Value)
        {
            var rel = pattern.Replace("{C}", c);
            var path = $"natives/stm/product/animation/esf/esf{c}/v00/motionlist/{rel}.motlist.{MotlistVersion}";
            if (vfs.Locate(path) is { } loc)
                list.Add(new MotlistEntry(rel.Replace($"esf{c}v00_", "").Replace($"esf{c}_", ""), path, loc));
        }
        // Idle first: it's the natural default
        return list.OrderBy(e => e.Label.StartsWith("basic/idle") ? 0 : e.Label.StartsWith("etc/") ? 1 : e.Label.StartsWith("basic/") ? 2 : 3)
                   .ThenBy(e => e.Label, StringComparer.Ordinal).ToList();
    }
}
