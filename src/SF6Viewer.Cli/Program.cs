using SF6Viewer.Formats.Hashing;
using SF6Viewer.Formats.Mesh;
using SF6Viewer.Formats.Pak;
using SF6Viewer.Formats.Tex;
using SF6Viewer.Formats.Vfs;

// Phase 1 test tool: checks pak, VFS, and tex parsing with no GPU involved.
//   sf6v paks    <gameRoot>
//   sf6v hash    <virtualPath>
//   sf6v where   <gameRoot> <virtualPath>
//   sf6v extract <gameRoot> <virtualPath> <outFile>
//   sf6v tex     <gameRoot|-> <virtualPath|localFile> <out.tga>
//   sf6v mesh    <gameRoot|-> <virtualPath|localFile>
//   sf6v probe   <gameRoot> <pathList.txt>        (prints which paths exist; basis for the Phase 2 costume scan)

if (args.Length == 0) { PrintUsage(); return 1; }
var keys = PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")) ?? PakKeys.TryLoad("pak_keys.json");

try
{
    switch (args[0])
    {
        case "paks":
        {
            using var vfs = GameFileSystem.Open(args[1], keys);
            foreach (var p in vfs.Paks)
                Console.WriteLine($"{Path.GetFileName(p.FilePath),-50} v{p.MajorVersion}.{p.MinorVersion} feat=0x{p.Features:X} files={p.Entries.Count}");
            foreach (var w in vfs.Warnings) Console.WriteLine($"[warn] {w}");
            break;
        }
        case "hash":
            Console.WriteLine($"0x{Murmur3.PathHash(args[1]):X16}");
            break;
        case "where":
        {
            using var vfs = GameFileSystem.Open(args[1], keys);
            var loc = vfs.Locate(args[2]);
            Console.WriteLine(loc is null ? "NOT FOUND" : $"{loc.Origin}: {loc.Container}");
            break;
        }
        case "extract":
        {
            using var vfs = GameFileSystem.Open(args[1], keys);
            var data = vfs.ReadFile(args[2]) ?? throw new FileNotFoundException(args[2]);
            File.WriteAllBytes(args[3], data);
            Console.WriteLine($"wrote {data.Length:N0} bytes");
            break;
        }
        case "tex":
        {
            var tex = TexFile.Parse(Load(args[1], args[2]));
            Console.WriteLine(tex);
            var rgba = TexDecoder.DecodeRgba32(tex);
            Tga.WriteRgba32(args[3], tex.Width, tex.Height, rgba);
            Console.WriteLine($"wrote {args[3]}");
            break;
        }
        case "mesh":
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var mesh = MeshFile.Read(Load(args[1], args[2]));
            Console.WriteLine($"MESH parsed in {sw.ElapsedMilliseconds} ms: {mesh.VertexCount:N0} verts, {mesh.Indices.Length / 3:N0} tris, {mesh.SubMeshes.Count} submeshes, {mesh.Bones.Count} bones");
            Console.WriteLine($"bounds {mesh.BoundsMin} .. {mesh.BoundsMax}");
            foreach (var sm in mesh.SubMeshes)
            {
                Console.WriteLine($"  group {sm.Group,3}  mat {sm.MaterialIndex,2} {mesh.MaterialNames.ElementAtOrDefault(sm.MaterialIndex),-30} tris {sm.IndexCount / 3:N0}");
                if (args.Length < 4) continue;
                // "mesh <root> <path> v": vertex bounds and the bones carrying most of the skin weight
                var lo = new System.Numerics.Vector3(float.MaxValue); var hi = -lo;
                var w = new Dictionary<int, float>();
                for (int k = sm.IndexStart; k < sm.IndexStart + sm.IndexCount && k < mesh.Indices.Length; k++)
                {
                    int v = (int)mesh.Indices[k];
                    var p = new System.Numerics.Vector3(mesh.Positions[v * 3], mesh.Positions[v * 3 + 1], mesh.Positions[v * 3 + 2]);
                    lo = System.Numerics.Vector3.Min(lo, p); hi = System.Numerics.Vector3.Max(hi, p);
                    if (mesh.BoneIndices is null || mesh.BoneWeights is null) continue;
                    for (int j = 0; j < 6; j++)
                    {
                        int b = mesh.WeightedBoneMap.ElementAtOrDefault(mesh.BoneIndices[v * 6 + j]);
                        w[b] = w.GetValueOrDefault(b) + mesh.BoneWeights[v * 6 + j];
                    }
                }
                Console.WriteLine($"      bounds {lo:F2} .. {hi:F2}  bones: " + string.Join(", ", w.OrderByDescending(x => x.Value).Take(4)
                    .Select(x => mesh.Bones.ElementAtOrDefault(x.Key)?.Name)));
            }
            uint maxIdx = mesh.Indices.Length > 0 ? mesh.Indices.Max() : 0;
            Console.WriteLine($"max index {maxIdx} (vertex count {mesh.VertexCount}) {(maxIdx < mesh.VertexCount ? "OK" : "OUT OF RANGE")}");
            break;
        }
        case "mdf":
        {
            foreach (var m in SF6Viewer.Formats.Mdf.Mdf2File.Read(Load(args[1], args[2])))
            {
                Console.WriteLine($"[{m.Name}] shader={m.ShaderPath} flags=0x{m.Flags:X} twoSided={m.TwoSided} alphaTest={m.AlphaTest}");
                foreach (var t in m.Textures) Console.WriteLine($"    tex  {t.Type,-28} {t.Path}");
                if (args.Length > 3) foreach (var (k, v) in m.Properties) Console.WriteLine($"    prop {k,-28} {string.Join(", ", v)}");
            }
            break;
        }
        case "bc7test":
        {
            // Re-encodes a texture with the exporter's BC7 encoder and prints the error against the original (dev check)
            var raw = Load(args[1], args[2]);
            var tex = SF6Viewer.Formats.Tex.TexFile.Parse(raw);
            var src = SF6Viewer.Formats.Tex.TexDecoder.DecodeRgba32(tex);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var outRaw = SF6Viewer.Formats.Tex.TexWriter.WriteBc7(raw, src, tex.Width, tex.Height, tex.Format.IsSrgb());
            long ms = sw.ElapsedMilliseconds;
            var back = SF6Viewer.Formats.Tex.TexDecoder.DecodeRgba32(SF6Viewer.Formats.Tex.TexFile.Parse(outRaw));
            double se = 0; for (int i = 0; i < src.Length; i++) { double d = src[i] - back[i]; se += d * d; }
            double mse = se / src.Length;
            Console.WriteLine($"{tex} encoded in {ms} ms, PSNR {10 * Math.Log10(255.0 * 255 / Math.Max(mse, 1e-9)):F2} dB");
            break;
        }
        case "chain":
        {
            var chain = SF6Viewer.Formats.Physics.ChainFile.Read(Load(args[1], args[2]));
            foreach (var s in chain.Settings)
                Console.WriteLine($"setting {s.Id}: grav {s.Gravity} damp {s.Damping:F2}/{s.SecondDamping:F2} spring {s.SpringForce:F2} limitRate {s.SpringLimitRate:F2} motion {s.MotionForce:F2} hard {s.Hardness:F2}");
            foreach (var g in chain.Groups)
                Console.WriteLine($"group {g.TerminateNodeName,-28} setting {g.SettingId} attr 0x{g.AttrFlags:X} nodes {g.Nodes.Count}: " + string.Join(" ", g.Nodes.Select(n =>
                    $"[lim {n.AngleLimitRad * 180 / MathF.PI:F0} g {n.GravityCoef:F2} mode {n.AngleMode} rot {n.RotationType}"
                    + (n.Jiggle is { } j ? $" JIGGLE range {j.Range} off {j.RangeOffset} shape {j.RangeShape} spring {j.SpringForce:F3} grav {j.GravityCoef:F3} damp {j.Damping:F3}" : "") + "]")));
            Console.WriteLine($"{chain.Collisions.Count} collisions");
            break;
        }
        case "preset":
        {
            var preset = SF6Viewer.Formats.Rsz.CostumeColorPreset.Read(Load(args[1], args[2]));
            foreach (int part in new[] { 0, 1, 2 })
                foreach (var name in preset.MaterialsFor(part))
                    if (args.Length < 4 || name.Contains(args[3], StringComparison.OrdinalIgnoreCase))
                        Console.WriteLine($"part {part} {name,-28} " + string.Join(" ", preset.Find(part, name)!.Select(s =>
                            $"{(s.Enabled ? "+" : "-")}({s.Color.X:F2},{s.Color.Y:F2},{s.Color.Z:F2})x{s.Weight:F1}")));
            break;
        }
        case "tintscan":
        {
            // Preset slots that are disabled but carry a real color, where the material's own CustomizeColor_N is also set
            using var vfs = GameFileSystem.Open(args[1], keys);
            for (int ch = 0; ch < 40; ch++)
                for (int co = 0; co < 30; co++)
                {
                    var pp = SF6Viewer.Formats.Rsz.CostumeColorPreset.PresetPath(ch, co, args.Length > 2 ? int.Parse(args[2]) : 1);
                    if (vfs.ReadFile(pp) is not { } pd) continue;
                    SF6Viewer.Formats.Rsz.CostumeColorPreset preset;
                    try { preset = SF6Viewer.Formats.Rsz.CostumeColorPreset.Read(pd); } catch { continue; }
                    foreach (int part in new[] { 0, 1, 2 })
                    {
                        var dir = $"natives/stm/product/model/esf/esf{ch:000}/{co:000}/{part:00}/esf{ch:000}_{co:000}_{part:00}";
                        var md = vfs.ReadFile(dir + "_v00.mdf2.31") ?? vfs.ReadFile(dir + ".mdf2.31");
                        if (md is null) continue;
                        foreach (var m in SF6Viewer.Formats.Mdf.Mdf2File.Read(md))
                        {
                            var slots = preset.Find(part, m.Name);
                            if (slots is null) continue;
                            for (int i = 0; i < 8; i++)
                            {
                                var s = slots[i];
                                if (s.Enabled || System.Numerics.Vector3.Distance(s.Color, new(0.5f)) <= 0.02f || s.Color == System.Numerics.Vector3.Zero) continue;
                                if (!m.Properties.TryGetValue($"CustomizeColor_{i}", out var v) || v.Length < 3) continue;
                                bool neutral = MathF.Abs(v[0] - 0.5f) < 0.02f && MathF.Abs(v[1] - 0.5f) < 0.02f && MathF.Abs(v[2] - 0.5f) < 0.02f;
                                bool white = v[0] > 0.99f && v[1] > 0.99f && v[2] > 0.99f;
                                Console.WriteLine($"esf{ch:000} {co:000} p{part} {m.Name,-30} slot{i} preset ({s.Color.X:F2},{s.Color.Y:F2},{s.Color.Z:F2})x{s.Weight:F1} mdf ({v[0]:F2},{v[1]:F2},{v[2]:F2}){(neutral ? " neutral" : white ? " white" : "")}");
                            }
                        }
                    }
                }
            break;
        }
        case "resolve":
        {
            // Which costume each borrowed part comes from, for every character and costume
            using var vfs = GameFileSystem.Open(args[1], keys);
            foreach (var (ch, costumes) in CostumeScanner.Scan(vfs))
                foreach (int co in costumes)
                {
                    var borrowed = CostumeScanner.Resolve(vfs, ch, co).Where(p => p.Label.Contains("(from")).Select(p => p.Label);
                    Console.WriteLine($"esf{ch:000} {co:000}: {string.Join(", ", borrowed)}");
                }
            break;
        }
        case "clips":
        {
            // Clip names and frame counts of the motion lists whose label starts with a prefix:
            //   clips <gameRoot> <character|all> [labelPrefix] [nameFilter]
            using var vfs = GameFileSystem.Open(args[1], keys);
            var chars = args[2] == "all" ? CostumeScanner.Scan(vfs).Keys.ToList() : [int.Parse(args[2])];
            string prefix = args.Length > 3 ? args[3] : "", filter = args.Length > 4 ? args[4] : "";
            foreach (int ch in chars)
                foreach (var e in SF6Viewer.Formats.Motion.MotionCatalog.Find(vfs, ch).Where(e => e.Label.StartsWith(prefix)))
                    foreach (var c in SF6Viewer.Formats.Motion.MotlistFile.Read(vfs.ReadFile(e.Path) ?? []))
                        if (c.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                            Console.WriteLine($"esf{ch:000} {e.Label,-24} {c.Name,-40} {c.FrameCount,6:0}");
            break;
        }
        case "probe":
        {
            using var vfs = GameFileSystem.Open(args[1], keys);
            foreach (var line in File.ReadLines(args[2]))
            {
                var p = line.Trim();
                if (p.Length == 0 || p.StartsWith('#')) continue;
                var loc = vfs.Locate(p);
                if (loc is not null) Console.WriteLine($"{loc.Origin,-5} {p}");
            }
            break;
        }
        default:
            PrintUsage(); return 1;
    }
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"error: {ex.Message}");
    return 2;
}

static byte[] Load(string root, string path)
{
    if (root == "-" || File.Exists(path)) return File.ReadAllBytes(path);
    using var vfs = GameFileSystem.Open(root, PakKeys.TryLoad("pak_keys.json"));
    return vfs.ReadFile(path) ?? throw new FileNotFoundException(path);
}

static void PrintUsage() => Console.WriteLine("""
    sf6v paks    <gameRoot>
    sf6v hash    <virtualPath>
    sf6v where   <gameRoot> <virtualPath>
    sf6v extract <gameRoot> <virtualPath> <outFile>
    sf6v tex     <gameRoot|-> <virtualPath|localFile> <out.tga>
    sf6v mesh    <gameRoot|-> <virtualPath|localFile>
    sf6v probe   <gameRoot> <pathList.txt>
    """);

static class Tga
{
    public static void WriteRgba32(string path, int w, int h, byte[] rgba)
    {
        using var fs = File.Create(path);
        Span<byte> hdr = stackalloc byte[18];
        hdr.Clear();
        hdr[2] = 2;                                  // uncompressed true-color
        BitConverter.TryWriteBytes(hdr[12..], (ushort)w);
        BitConverter.TryWriteBytes(hdr[14..], (ushort)h);
        hdr[16] = 32;
        hdr[17] = 0x28;                              // 8 alpha bits, top-left origin
        fs.Write(hdr);
        var bgra = new byte[rgba.Length];
        for (int i = 0; i < rgba.Length; i += 4)
        { bgra[i] = rgba[i + 2]; bgra[i + 1] = rgba[i + 1]; bgra[i + 2] = rgba[i]; bgra[i + 3] = rgba[i + 3]; }
        fs.Write(bgra);
    }
}
