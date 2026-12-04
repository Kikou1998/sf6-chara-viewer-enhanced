namespace SF6Viewer.Formats.Vfs;

/// <summary>SF6 resource path rules: the natives/stm/ prefix plus a per-type version suffix.</summary>
public static class Sf6Paths
{
    public const string Prefix = "natives/stm/";

    /// <summary>The current game uses .tex.241101895; older mods often only have .143230113, kept as a fallback.</summary>
    public static readonly string[] TexVersions = ["241101895", "143230113"];
    public const string MeshVersion = "230110883";
    public const string Mdf2Version = "31";

    /// <summary>Turns a path referenced inside a file (e.g. "product/model/.../x.tex") into a full VFS path.</summary>
    public static string ToNatives(string resourcePath)
    {
        var p = resourcePath.Replace('\\', '/').TrimStart('/');
        return p.StartsWith("natives/", StringComparison.OrdinalIgnoreCase) ? p : Prefix + p;
    }

    /// <summary>Finds the actual file for a texture referenced by an mdf2, trying each version suffix in priority order.</summary>
    public static FileLocation? ResolveTexture(GameFileSystem vfs, string texPath)
    {
        var basePath = ToNatives(texPath);
        foreach (var ver in TexVersions)
            if (vfs.Locate($"{basePath}.{ver}") is { } loc) return loc;
        return null;
    }

    /// <summary>The material file for a mesh: same folder, "&lt;name&gt;_v00.mdf2.31".</summary>
    public static string MdfForMesh(string meshPath)
    {
        var p = meshPath.Replace('\\', '/');
        int dot = p.IndexOf(".mesh", StringComparison.OrdinalIgnoreCase);
        var stem = dot >= 0 ? p[..dot] : p;
        return $"{stem}_v00.mdf2.{Mdf2Version}";
    }
}
