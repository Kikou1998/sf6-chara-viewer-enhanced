using System.IO.Compression;
using System.Numerics;
using System.Text;
using SF6Viewer.App.Rendering;
using SF6Viewer.Formats.Mdf;
using SF6Viewer.Formats.Mesh;
using SF6Viewer.Formats.Tex;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App.Editing;

public sealed record ExportRequest(
    GameFileSystem Vfs, int Character, int Costume, string? PresetPath, IReadOnlyDictionary<string, MaterialEdit> Edits,
    string OutputFolder, string ModName, string Author, string Description, byte[]? ScreenshotPng, bool IncludeModFiles, ExportFormat Format = ExportFormat.Auto);

/// <summary>Folder = loose files for Fluffy; Pak = one .pak (Fluffy installs it as the newest patch pak, so it wins over
/// pak-installed mods); Auto = a pak when the costume comes from a pak mod, otherwise a folder</summary>
public enum ExportFormat { Auto, Folder, Pak }

public sealed record ExportResult(bool Ok, string? ModFolder, string? ZipPath, List<string> Log);

/// <summary>
/// Turns the Recolor tab's preview edits into a Fluffy Mod Manager mod:
///   1. Each edited material's albedo texture is re-painted where that material sits on it (its UV triangles), with
///      exactly the preview's math: the costume color preset's tint, the material's BaseColor, then the edit.
///   2. The material's color masks (CMASK) are cleared there, so the game doesn't tint the new color a second time.
///   3. The new textures get new paths (a "mvrecolor/&lt;mod&gt;" folder of the costume) so other costumes that share
///      the original texture keep it, and the costume's .mdf2 is patched to use them.
///   4. modinfo.ini, a screenshot and a zip, ready to drop into Fluffy.
/// The game files are only read, never written.
/// </summary>
public static class RecolorExporter
{
    private const string TexVersion = "241101895";
    /// <summary>Marks a folder as one of our exports, the only kind an export may replace</summary>
    private const string ExportMarker = ".sf6modviewer_export";

    private sealed record Edited(CpuPart Part, int MatIndex, CpuMaterial Mat, MdfMaterial Mdf, MaterialEdit Edit, string Albedo, string? Cmask1, string? Cmask2);

    public static ExportResult Run(ExportRequest r, Action<string> progress)
    {
        var log = new List<string>();
        void Log(string s) { lock (log) log.Add(s); progress(s); }
        try
        {
            var vfs = r.Vfs;
            string slug = Slug(r.ModName);
            string modDir = Path.Combine(r.OutputFolder, SafeFolderName(r.ModName));
            // Replace only our own previous export of the same name (it has the marker file); never a folder the user
            // happens to have there under that name
            if (!Directory.Exists(modDir) && File.Exists(modDir + ".zip"))
                throw new IOException(string.Format(Loc("A file named \"{0}\" already exists there and wasn't made by this program. Choose another mod name or folder."), Path.GetFileName(modDir) + ".zip"));
            if (Directory.Exists(modDir))
            {
                if (!File.Exists(Path.Combine(modDir, ExportMarker)))
                    throw new IOException(string.Format(Loc("A folder named \"{0}\" already exists there and wasn't made by this program. Choose another mod name or folder."), Path.GetFileName(modDir)));
                Directory.Delete(modDir, true);
            }
            Directory.CreateDirectory(modDir);
            File.WriteAllText(Path.Combine(modDir, ExportMarker), "Made by SF6 Mod Viewer's recolor export. This folder is replaced when a mod of the same name is exported again.");

            // An imported (not installed) mod's own files first, so the recolor below overrides them
            if (r.IncludeModFiles && vfs.OverlayDirs.Count > 0)
            {
                Log(Loc("Copying the imported mod's files..."));
                foreach (var ov in vfs.OverlayDirs.Reverse()) CopyTree(ov, modDir);   // the first option wins, as in the viewer
                // (an imported mod's .pak files aren't copied: the files the costume uses from them are, below)
            }

            Log(Loc("Reading the costume..."));
            var parts = CostumeScanner.Resolve(vfs, r.Character, r.Costume);
            var model = ModelLoader.Load(vfs, parts, new HashSet<string>(), r.PresetPath, readTextures: false);

            var mdfs = new Dictionary<CpuPart, List<MdfMaterial>>();
            foreach (var part in model.Parts)
                if (part.MdfPath is not null && vfs.ReadFile(part.MdfPath) is { } b)
                    try { mdfs[part] = Mdf2File.Read(b); } catch (Exception ex) { Log($"{part.Label}: {ex.Message}"); }

            // The installed outfit mod's files this costume uses (mesh, materials, textures, physics, color presets), so
            // the export works on its own: a recolored material file needs the mod's mesh, or the game won't load the
            // costume. Loose files only: that's how Fluffy installs most mods.
            // A costume from a pak mod: loose files can't override that pak, so the export becomes a pak too (Auto)
            bool fromPakMod = parts.SelectMany(p => new[] { p.MeshPath, p.MdfPath }).OfType<string>()
                                   .Any(path => vfs.Locate(path) is { Origin: FileOrigin.Pak } l && vfs.IsModFile(l));
            bool asPak = r.Format == ExportFormat.Pak || (r.Format == ExportFormat.Auto && fromPakMod);
            if (fromPakMod) Log(Loc("This costume comes from a pak mod."));
            var relocated = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (r.IncludeModFiles)
            {
                int copied = CopyUsedModFiles(vfs, r.Character, r.Costume, slug, parts, mdfs.Values, modDir, relocated);
                if (relocated.Count > 0)
                    Log(string.Format(Loc("{0} textures from outside this costume's folder (shared files) were copied into the mod's own folder, so it doesn't clash with other mods"), relocated.Count));
                if (copied > 0) Log(string.Format(Loc("Included {0} files of the installed mods this costume uses, so the export works on its own"), copied));
            }

            var edited = new List<Edited>();
            var hairNoted = new HashSet<string>();
            foreach (var part in model.Parts)
                for (int i = 0; i < part.Materials.Count; i++)
                {
                    var mat = part.Materials[i];
                    if (!r.Edits.TryGetValue(MaterialEditStore.MaterialKey(part.Label, mat.Name), out var e) || !e.Enabled) continue;
                    if (!mdfs.TryGetValue(part, out var mm)) { Log(string.Format(Loc("{0}: skipped, the part has no material file of its own"), mat.Name)); continue; }
                    var m = mm.FirstOrDefault(x => x.Name == mat.Name);
                    var albedo = m?.FindTexture(ModelLoader.AlbedoTypes);
                    if (m is null || albedo is null || albedo.StartsWith("systems/", StringComparison.OrdinalIgnoreCase))
                    { Log(string.Format(Loc("{0}: skipped, no color texture"), mat.Name)); continue; }
                    edited.Add(new Edited(part, i, mat, m, e, albedo, Tex(m, "CustomizeColor_Mask"), Tex(m, "CustomizeColor_Mask2")));
                    if (albedo.Contains("/mvrecolor/", StringComparison.OrdinalIgnoreCase) && hairNoted.Add("*mvrecolor"))
                        Log(Loc("Note: an exported recolor is installed for this costume, so this one is painted over it. For a clean result, turn the old recolor off in Fluffy, press F5, and export again."));
                    if (mat.WholeTint && mat.Tint is { } t && t[0].W > 0 && hairNoted.Add(part.Label))
                        Log(string.Format(Loc("{0}: the color preset tints this hair as a whole; in game it still mixes with the preset color"), part.Label));
                }
            // Skin shine / sweat: the Roughness and Sweat_Rate of every skin material (body and face shaders; not hair)
            var skin = r.Edits.TryGetValue(MaterialEditStore.SkinKey, out var se) && se.Enabled ? se : null;
            List<CpuPart> skinParts = skin is null ? [] : model.Parts.Where(p => mdfs.ContainsKey(p) && p.Materials.Any(m => m.Skin)).ToList();
            if (edited.Count == 0 && skinParts.Count == 0) { Log(Loc("Nothing to export: no recolored material (Recolor tab).")); return new(false, null, null, log); }

            var replace = new Dictionary<string, string>(relocated, StringComparer.OrdinalIgnoreCase);
            string NewPath(string old)
            {
                string name = Path.GetFileNameWithoutExtension(old.Replace('\\', '/'));
                uint hash = 2166136261;   // FNV-1a of the original path: keeps two same-named files apart, same name every export
                foreach (char ch in old.ToLowerInvariant()) hash = (hash ^ ch) * 16777619;
                string tag = hash.ToString("x8")[..4];
                return $"product/model/esf/esf{r.Character:000}/{r.Costume:000}/mvrecolor/{slug}/{name}_{tag}.tex".ToLowerInvariant();
            }
            void WriteTex(string resPath, byte[] data)
            {
                var file = Path.Combine(modDir, "natives", "stm", (resPath + "." + TexVersion).Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, data);
            }

            // Every material of the costume on each texture (also unedited ones: the paint must not spill into them)
            var users = new List<(CpuPart part, int index, MdfMaterial mdf)>();
            foreach (var (part, mm) in mdfs)
                for (int i = 0; i < part.Materials.Count; i++)
                    if (mm.FirstOrDefault(x => x.Name == part.Materials[i].Name) is { } m) users.Add((part, i, m));

            // 1. Albedo textures
            foreach (var group in edited.GroupBy(e => e.Albedo, StringComparer.OrdinalIgnoreCase))
            {
                Log(string.Format(Loc("Painting {0}..."), Path.GetFileName(group.Key)));
                var (tex, raw) = ReadTex(vfs, group.Key);
                if (tex is null) { Log(string.Format(Loc("Texture not found: {0}"), group.Key)); continue; }
                int w = tex.Width, h = tex.Height;
                var rgba = TexDecoder.DecodeRgba32(tex);

                var owner = new int[w * h];
                Array.Fill(owner, -1);
                var onTex = users.Where(u => string.Equals(u.mdf.FindTexture(ModelLoader.AlbedoTypes), group.Key, StringComparison.OrdinalIgnoreCase)).ToList();
                var editedHere = group.ToList();
                // Owner ids: 0..n-1 edited materials, n.. the others
                float[]? uv1 = editedHere.Any(e => e.Mat.CmaskUv1) ? new float[w * h * 2] : null;
                for (int k = 0; k < editedHere.Count; k++)
                    Rasterize(editedHere[k].Part.Mesh, editedHere[k].MatIndex, w, h, useUv1: false, owner, k, editedHere[k].Mat.CmaskUv1 ? uv1 : null);
                int other = editedHere.Count;
                foreach (var u in onTex.Where(u => !editedHere.Any(e => e.Part == u.part && e.MatIndex == u.index)))
                    Rasterize(u.part.Mesh, u.index, w, h, useUv1: false, owner, other, null, overwrite: false);
                Dilate(owner, uv1, w, h, 4);

                var cmasks = new Dictionary<string, (byte[] px, int w, int h)?>(StringComparer.OrdinalIgnoreCase);
                (byte[] px, int w, int h)? Mask(string? path)
                {
                    if (path is null || path.StartsWith("systems/", StringComparison.OrdinalIgnoreCase)) return null;
                    if (!cmasks.TryGetValue(path, out var c))
                    {
                        var (t, _) = ReadTex(vfs, path);
                        cmasks[path] = c = t is null ? null : (TexDecoder.DecodeRgba32(t), t.Width, t.Height);
                    }
                    return c;
                }

                // Read every mask now: the loop below runs on many threads and must not fill the cache itself
                foreach (var e in editedHere) { Mask(e.Cmask1); Mask(e.Cmask2); }
                var lut = SrgbToLinearTable();
                Parallel.For(0, h, y =>
                {
                    for (int x = 0; x < w; x++)
                    {
                        int i = y * w + x, o = owner[i];
                        if (o < 0 || o >= editedHere.Count) continue;
                        var e = editedHere[o];
                        var a = new Vector3(lut[rgba[i * 4]], lut[rgba[i * 4 + 1]], lut[rgba[i * 4 + 2]]);
                        float u = (x + 0.5f) / w, v = (y + 0.5f) / h;
                        if (e.Mat.CmaskUv1 && uv1 is not null) { u = uv1[i * 2]; v = uv1[i * 2 + 1]; }
                        a = Shade(a, e.Mat, e.Edit, Sample(Mask(e.Cmask1), u, v), Sample(Mask(e.Cmask2), u, v));
                        rgba[i * 4] = ToSrgb(a.X); rgba[i * 4 + 1] = ToSrgb(a.Y); rgba[i * 4 + 2] = ToSrgb(a.Z);
                        // The color map's alpha is "dielectric": white = not metal, dark = metal (zips, buckles)
                        if (e.Edit.Metallic is float mt) rgba[i * 4 + 3] = (byte)Math.Clamp(MathF.Round(255 * (1 - Math.Clamp(mt, 0, 1))), 0, 255);
                    }
                });

                Log(string.Format(Loc("Encoding {0} ({1}x{2})..."), Path.GetFileName(group.Key), w, h));
                var np = NewPath(group.Key);
                int nEdited = editedHere.Count;
                var changed = Array.ConvertAll(owner, o => o >= 0 && o < nEdited);
                WriteTex(np, TexWriter.WriteBc7Changed(raw!, tex, rgba, w, h, changed) ?? TexWriter.WriteBc7(raw!, rgba, w, h, srgb: true));
                replace[group.Key] = np;
            }

            // 2. Color masks: cleared under the edited materials, so the preset's colors no longer tint them in game
            var maskUses = edited.SelectMany(e => new[] { (e, path: e.Cmask1), (e, path: e.Cmask2) })
                                 .Where(x => x.path is not null && !x.path.StartsWith("systems/", StringComparison.OrdinalIgnoreCase));
            foreach (var group in maskUses.GroupBy(x => x.path!, StringComparer.OrdinalIgnoreCase))
            {
                var (tex, raw) = ReadTex(vfs, group.Key);
                if (tex is null) continue;
                Log(string.Format(Loc("Clearing color mask {0}..."), Path.GetFileName(group.Key)));
                int w = tex.Width, h = tex.Height;
                var px = TexDecoder.DecodeRgba32(tex);
                var owner = new int[w * h];
                Array.Fill(owner, -1);
                foreach (var (e, _) in group) Rasterize(e.Part.Mesh, e.MatIndex, w, h, e.Mat.CmaskUv1, owner, 0, null);
                Dilate(owner, null, w, h, 2);
                for (int i = 0; i < owner.Length; i++)
                    if (owner[i] == 0) px[i * 4] = px[i * 4 + 1] = px[i * 4 + 2] = px[i * 4 + 3] = 0;
                var np = NewPath(group.Key);
                var cleared = Array.ConvertAll(owner, o => o == 0);
                WriteTex(np, TexWriter.WriteBc7Changed(raw!, tex, px, w, h, cleared) ?? TexWriter.WriteBc7(raw!, px, w, h, srgb: tex.Format.IsSrgb()));
                replace[group.Key] = np;
            }

            // 3. Material files of the parts with edits, pointing at the new textures (and with the skin values)
            // (plus the parts that use a relocated shared texture)
            var usesRelocated = mdfs.Where(kv => kv.Value.Any(m => m.Textures.Any(t => relocated.ContainsKey(t.Path)))).Select(kv => kv.Key);
            foreach (var part in edited.Select(e => e.Part).Concat(skinParts).Concat(usesRelocated).Distinct())
            {
                var (data, n) = Mdf2Patcher.ReplaceTextures(vfs.ReadFile(part.MdfPath!)!, replace);
                if (skin is not null)
                {
                    var skinNames = part.Materials.Where(m => m.Skin).Select(m => m.Name).ToHashSet();
                    // Roughness and Sweat_Rate as oil-skin mods set them; glossier than vanilla also smooths the detail maps
                    float rough = skin.SkinRoughness, sweat = skin.Sweat;
                    var (patched, k) = Mdf2Patcher.SetFloats(data, skinNames.Contains, (prop, old) =>
                        prop.Equals("Roughness", StringComparison.OrdinalIgnoreCase) ? rough
                        : prop.Equals("Sweat_Rate", StringComparison.OrdinalIgnoreCase) ? sweat
                        : prop.Contains("DetailMap", StringComparison.OrdinalIgnoreCase) && prop.EndsWith("_Roughness", StringComparison.OrdinalIgnoreCase) ? old * Math.Min(1, rough)
                        : null);
                    data = patched;
                    if (k > 0) Log(string.Format(Loc("{0}: skin shine set ({1} materials)"), part.Label, skinNames.Count));
                }
                // Metal and gloss: the material's Metallic (scales the metal mask painted above) and Roughness (scales
                // the roughness map, as oil-skin mods use it). Same gloss formula as the preview.
                foreach (var e in edited.Where(e => e.Part == part && (e.Edit.Metallic is not null || e.Edit.Gloss is not null)))
                {
                    var props = new Dictionary<string, float>();
                    if (e.Edit.Metallic is not null) props["Metallic"] = 1;
                    if (e.Edit.Gloss is float g)
                    {
                        float orig = e.Mdf.Properties.TryGetValue("Roughness", out var ro) && ro.Length > 0 ? ro[0] : 1;
                        props["Roughness"] = orig * (1 - 0.92f * Math.Clamp(g, 0, 1));
                    }
                    (data, _) = Mdf2Patcher.SetFloats(data, name => name == e.Mat.Name, props);
                }
                var file = Path.Combine(modDir, part.MdfPath!.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, data);
                if (n > 0) Log(string.Format(Loc("{0}: material file updated ({1} textures)"), part.Label, n));
                if (!part.MdfPath!.Contains($"/esf{r.Character:000}/{r.Costume:000}/", StringComparison.OrdinalIgnoreCase))
                    Log(string.Format(Loc(n > 0 ? "Note: {0} is shared with other costumes; they get the new colors too"
                                                : "Note: {0} is shared with other costumes; they get the skin shine too"), Path.GetFileName(part.MdfPath)));
            }
            if (r.PresetPath is not null)
                Log(Loc("The colors are baked from the color preset shown now; in game, every color number shows them on the recolored parts."));

            // 4. Fluffy files
            if (asPak)
            {
                // Everything under natives/ into one pak; Fluffy installs a mod folder's .pak as the next patch pak
                var nat = Path.Combine(modDir, "natives");
                var files = Directory.Exists(nat)
                    ? Directory.EnumerateFiles(nat, "*", SearchOption.AllDirectories)
                               .Select(f => (path: Path.GetRelativePath(modDir, f).Replace('\\', '/').ToLowerInvariant(), sourceFile: f)).ToList()
                    : [];
                SF6Viewer.Formats.Pak.PakWriter.Write(Path.Combine(modDir, slug + ".pak"), files);
                Directory.Delete(nat, true);
                Log(string.Format(Loc("Packed {0} files into {1}.pak"), files.Count, slug));
            }
            string shot = "";
            if (r.ScreenshotPng is { Length: > 0 }) { shot = "screenshot.png"; File.WriteAllBytes(Path.Combine(modDir, shot), r.ScreenshotPng); }
            var ini = new StringBuilder();
            ini.AppendLine($"name={r.ModName}");
            ini.AppendLine("version=1.0");
            ini.AppendLine($"category=!Characters");
            ini.AppendLine($"description={(r.Description.Length > 0 ? r.Description : "Recolor made with SF6 Mod Viewer")}".ReplaceLineEndings(" "));
            ini.AppendLine($"Author = {r.Author}");
            if (shot.Length > 0) ini.AppendLine($"screenshot={shot}");
            File.WriteAllText(Path.Combine(modDir, "modinfo.ini"), ini.ToString());

            var zip = modDir + ".zip";
            if (File.Exists(zip)) File.Delete(zip);
            var marker = File.ReadAllText(Path.Combine(modDir, ExportMarker));
            File.Delete(Path.Combine(modDir, ExportMarker));   // not part of the mod
            ZipFile.CreateFromDirectory(modDir, zip, CompressionLevel.Optimal, includeBaseDirectory: true);
            File.WriteAllText(Path.Combine(modDir, ExportMarker), marker);
            Log(Loc("Done."));
            return new(true, modDir, zip, log);
        }
        catch (Exception ex)
        {
            Log(string.Format(Loc("Export failed: {0}"), ex.Message));
            return new(false, null, null, log);
        }
    }

    private static string Loc(string s) => Ui.Loc.T(s);

    /// <summary>
    /// Copies the mod files (loose, imported or from a mod pak) the costume uses into the mod folder; returns how many.
    /// Textures from outside the costume's own folder (shared ones such as cmn015's sweat mask, or another fighter's
    /// texture a mod borrows) go to the export's own folder instead, listed in <paramref name="relocated"/> (old resource
    /// path → new) for the material files: two exports never write the same file, which Fluffy refuses as a conflict.
    /// </summary>
    private static int CopyUsedModFiles(GameFileSystem vfs, int ch, int co, string slug, List<CostumePart> parts, IEnumerable<List<MdfMaterial>> mdfs,
                                        string modDir, Dictionary<string, string> relocated)
    {
        string own = $"natives/stm/product/model/esf/esf{ch:000}/{co:000}/";
        int moved = 0;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in parts)
        {
            used.Add(p.MeshPath);
            if (p.MdfPath is not null) used.Add(p.MdfPath);
        }
        foreach (var mats in mdfs)
            foreach (var m in mats)
                foreach (var t in m.Textures)
                {
                    if (string.IsNullOrEmpty(t.Path) || t.Path.StartsWith("systems/", StringComparison.OrdinalIgnoreCase)) continue;
                    var plain = Sf6Paths.ToNatives(t.Path);
                    if (!plain.StartsWith(own, StringComparison.OrdinalIgnoreCase))
                    {
                        if (relocated.ContainsKey(t.Path)) continue;
                        // A shared texture a mod replaced: a copy under the export's own folder
                        var loc = Sf6Paths.ResolveTexture(vfs, t.Path);
                        if (loc is null || !vfs.IsModFile(loc) || !loc.Path.EndsWith("." + TexVersion, StringComparison.OrdinalIgnoreCase)) continue;
                        if (vfs.ReadFile(loc.Path) is not { Length: > 0x20 } bytes) continue;
                        bytes[0x1C] = (byte)(bytes[0x1C] & ~1);   // a complete texture, no streaming copy
                        string name = Path.GetFileNameWithoutExtension(t.Path.Replace('\\', '/'));
                        uint hash = 2166136261;
                        foreach (char c in t.Path.ToLowerInvariant()) hash = (hash ^ c) * 16777619;
                        string res = $"product/model/esf/esf{ch:000}/{co:000}/mvrecolor/{slug}/shared/{name}_{hash.ToString("x8")[..4]}.tex".ToLowerInvariant();
                        var dst = Path.Combine(modDir, "natives", "stm", (res + "." + TexVersion).Replace('/', Path.DirectorySeparatorChar));
                        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                        File.WriteAllBytes(dst, bytes);
                        relocated[t.Path] = res;
                        moved++;
                        continue;
                    }
                    var streaming = Sf6Paths.Prefix + "streaming/" + plain[Sf6Paths.Prefix.Length..];
                    foreach (var ver in Sf6Paths.TexVersions) { used.Add($"{plain}.{ver}"); used.Add($"{streaming}.{ver}"); }
                }
        // Physics chains next to each mesh or one folder up, and the costume's color presets (also from a pak mod)
        foreach (var p in parts)
        {
            var mesh = p.MeshPath.Replace('\\', '/');
            int slash = mesh.LastIndexOf('/'), dot = mesh.IndexOf(".mesh", StringComparison.OrdinalIgnoreCase);
            if (slash < 0 || dot < slash) continue;
            string dir = mesh[..slash], stem = mesh[(slash + 1)..dot];
            used.Add($"{dir}/{stem}_chain.chain.52");
            if (dir.LastIndexOf('/') is int up and > 0) used.Add($"{dir[..up]}/{stem}_chain.chain.52");
        }
        for (int c = 1; c <= 10; c++) used.Add(SF6Viewer.Formats.Rsz.CostumeColorPreset.PresetPath(ch, co, c));
        // Everything else in the costume's own folders (physics chains, color presets, extra meshes)
        // (shared textures were handled above; only own-folder files are copied at their own paths)
        foreach (var folder in new[] { $"natives/stm/product/model/esf/esf{ch:000}/{co:000}", $"natives/stm/streaming/product/model/esf/esf{ch:000}/{co:000}" })
        {
            var dir = Path.Combine(vfs.GameRoot, folder.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                used.Add(Path.GetRelativePath(vfs.GameRoot, f).Replace('\\', '/'));
        }

        int n = moved;
        foreach (var path in used)
        {
            if (path.Contains("/mvrecolor/", StringComparison.OrdinalIgnoreCase)) continue;   // other recolor exports
            if (vfs.Locate(path) is not { } loc || !vfs.IsModFile(loc)) continue;
            var dest = Path.Combine(modDir, path.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(dest)) continue;                                                // an imported mod's copy is there already
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (loc.Origin == FileOrigin.Loose) File.Copy(loc.Container, dest);
            else if (vfs.ReadFile(path) is { } bytes) File.WriteAllBytes(dest, bytes);
            else continue;
            n++;
        }
        return n;
    }

    private static string? Tex(MdfMaterial m, string type) => m.Textures.FirstOrDefault(t => t.Type.Equals(type, StringComparison.OrdinalIgnoreCase))?.Path is { Length: > 0 } p ? p : null;

    private static (TexFile? tex, byte[]? raw) ReadTex(GameFileSystem vfs, string path)
    {
        var loc = Sf6Paths.ResolveTexture(vfs, path);
        if (loc is null || vfs.ReadFile(loc.Path) is not { } raw) return (null, null);
        try { return (TexFile.Parse(raw), raw); } catch { return (null, null); }
    }

    /// <summary>The preview shader (ModelRenderer applyTint / applyEdit) on the CPU, in linear color</summary>
    private static Vector3 Shade(Vector3 albedo, CpuMaterial mat, MaterialEdit e, Vector4 m1, Vector4 m2)
    {
        var a = albedo;
        if (mat.Tint is { } t)
        {
            static Vector3 Mix(Vector3 x, Vector3 y, float k) => x + (y - x) * k;
            if (mat.WholeTint) a = Mix(a, a * new Vector3(t[0].X, t[0].Y, t[0].Z) * 2, t[0].W);
            else
            {
                var b = a;
                float[] k1 = [m1.X, m1.Y, m1.Z, m1.W], k2 = [m2.X, m2.Y, m2.Z, m2.W];
                for (int i = 0; i < 4; i++) a = Mix(a, (mat.TintLayers ? b : a) * new Vector3(t[i].X, t[i].Y, t[i].Z) * 2, k1[i] * t[i].W);
                for (int i = 0; i < 4; i++) a = Mix(a, (mat.TintLayers ? b : a) * new Vector3(t[i + 4].X, t[i + 4].Y, t[i + 4].Z) * 2, k2[i] * t[i + 4].W);
            }
            a = Vector3.Clamp(a, Vector3.Zero, Vector3.One);
        }
        var bc = mat.BaseColor ?? Vector3.One;
        a *= bc;
        Vector3 c = e.Linear, ed;
        if (e.Mode == EditMode.Tint) ed = a * c * 2;
        else if (e.Mode == EditMode.Hue)
        {
            var g = new Vector3(MathF.Pow(Math.Clamp(a.X, 0, 1), 1 / 2.2f), MathF.Pow(Math.Clamp(a.Y, 0, 1), 1 / 2.2f), MathF.Pow(Math.Clamp(a.Z, 0, 1), 1 / 2.2f));
            var (hh, ss, vv) = ToHsv(g);
            hh = (hh + e.Hue / 360f) % 1f; if (hh < 0) hh += 1;
            var o = FromHsv(hh, Math.Clamp(ss * e.Saturation, 0, 1), vv * e.Brightness);
            o = Vector3.Clamp(o, Vector3.Zero, Vector3.One);
            ed = new Vector3(MathF.Pow(o.X, 2.2f), MathF.Pow(o.Y, 2.2f), MathF.Pow(o.Z, 2.2f));
        }
        else
        {
            float lum = Vector3.Dot(a, new Vector3(0.2126f, 0.7152f, 0.0722f));
            ed = c * Math.Clamp(MathF.Pow(lum / 0.2f, 0.75f), 0, 2.5f) * e.Brightness;
        }
        a = Vector3.Clamp(a + (ed - a) * Math.Clamp(e.Amount, 0, 1), Vector3.Zero, Vector3.One);
        // The game multiplies BaseColor in again
        return Vector3.Clamp(a / Vector3.Max(bc, new Vector3(0.05f)), Vector3.Zero, Vector3.One);
    }

    private static (float h, float s, float v) ToHsv(Vector3 c)
    {
        float max = MathF.Max(c.X, MathF.Max(c.Y, c.Z)), min = MathF.Min(c.X, MathF.Min(c.Y, c.Z)), d = max - min;
        float h = 0;
        if (d > 1e-6f)
        {
            if (max == c.X) h = ((c.Y - c.Z) / d) % 6f;
            else if (max == c.Y) h = (c.Z - c.X) / d + 2;
            else h = (c.X - c.Y) / d + 4;
            h /= 6f; if (h < 0) h += 1;
        }
        return (h, max > 1e-6f ? d / max : 0, max);
    }

    private static Vector3 FromHsv(float h, float s, float v)
    {
        static float F(float n, float h, float s, float v) { float k = (n + h * 6f) % 6f; return v - v * s * Math.Clamp(MathF.Min(k, 4 - k), 0, 1); }
        return new Vector3(F(5, h, s, v), F(3, h, s, v), F(1, h, s, v));
    }

    private static Vector4 Sample((byte[] px, int w, int h)? tex, float u, float v)
    {
        if (tex is not { } t) return Vector4.Zero;
        u -= MathF.Floor(u); v -= MathF.Floor(v);
        int x = Math.Clamp((int)(u * t.w), 0, t.w - 1), y = Math.Clamp((int)(v * t.h), 0, t.h - 1);
        int i = (y * t.w + x) * 4;
        return new Vector4(t.px[i], t.px[i + 1], t.px[i + 2], t.px[i + 3]) / 255f;
    }

    /// <summary>
    /// Marks the texels a material's triangles cover (its UVs, wrapped) with <paramref name="id"/>; with
    /// <paramref name="uv1Out"/>, also stores the second UV set at each texel (for color masks on the second UVs).
    /// </summary>
    private static void Rasterize(MeshData mesh, int matIndex, int w, int h, bool useUv1, int[] owner, int id, float[]? uv1Out, bool overwrite = true)
    {
        var uv = useUv1 && mesh.Uv1 is not null ? mesh.Uv1 : mesh.Uv0;
        var uvB = mesh.Uv1;
        var pos = mesh.Positions;
        var seen = new HashSet<(Vector2, Vector2, Vector2)>();
        foreach (var sm in mesh.SubMeshes.Where(s => s.MaterialIndex == matIndex))
            for (int t = sm.IndexStart; t + 2 < sm.IndexStart + sm.IndexCount; t += 3)
            {
                int i0 = (int)mesh.Indices[t], i1 = (int)mesh.Indices[t + 1], i2 = (int)mesh.Indices[t + 2];
                var p0 = new Vector2(uv[i0 * 2] * w, uv[i0 * 2 + 1] * h);
                var p1 = new Vector2(uv[i1 * 2] * w, uv[i1 * 2 + 1] * h);
                var p2 = new Vector2(uv[i2 * 2] * w, uv[i2 * 2 + 1] * h);
                float minX = MathF.Min(p0.X, MathF.Min(p1.X, p2.X)), maxX = MathF.Max(p0.X, MathF.Max(p1.X, p2.X));
                float minY = MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y)), maxY = MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y));
                if (maxX - minX > w * 2 || maxY - minY > h * 2 || float.IsNaN(minX + minY)) continue;
                float area = (p1.X - p0.X) * (p2.Y - p0.Y) - (p2.X - p0.X) * (p1.Y - p0.Y);
                if (MathF.Abs(area) < 1e-8f) continue;
                // Collapsed triangles (mods hide unwanted geometry by squashing it to a point, often thousands of copies
                // of one big UV triangle) aren't visible: they must not claim texels, and would take minutes to fill
                var q0 = new Vector3(pos[i0 * 3], pos[i0 * 3 + 1], pos[i0 * 3 + 2]);
                var e1 = new Vector3(pos[i1 * 3], pos[i1 * 3 + 1], pos[i1 * 3 + 2]) - q0;
                var e2 = new Vector3(pos[i2 * 3], pos[i2 * 3 + 1], pos[i2 * 3 + 2]) - q0;
                if (Vector3.Cross(e1, e2).LengthSquared() < 1e-20f) continue;
                if (!seen.Add((p0, p1, p2))) continue;
                for (int y = (int)MathF.Floor(minY); y <= (int)MathF.Ceiling(maxY); y++)
                {
                    // Only the span of this row the triangle crosses (a thin diagonal sliver has a huge bounding box)
                    float py = y + 0.5f, xl = float.MaxValue, xr = float.MinValue;
                    Span(p0, p1, py, ref xl, ref xr); Span(p1, p2, py, ref xl, ref xr); Span(p2, p0, py, ref xl, ref xr);
                    if (xl > xr) continue;
                    int x0 = Math.Max((int)MathF.Floor(minX), (int)MathF.Floor(xl - 0.5f) - 1);
                    int x1 = Math.Min((int)MathF.Ceiling(maxX), (int)MathF.Ceiling(xr - 0.5f) + 1);
                    for (int x = x0; x <= x1; x++)
                    {
                        var p = new Vector2(x + 0.5f, y + 0.5f);
                        float b0 = ((p1.X - p.X) * (p2.Y - p.Y) - (p2.X - p.X) * (p1.Y - p.Y)) / area;
                        float b1 = ((p2.X - p.X) * (p0.Y - p.Y) - (p0.X - p.X) * (p2.Y - p.Y)) / area;
                        float b2 = 1 - b0 - b1;
                        if (b0 < -1e-4f || b1 < -1e-4f || b2 < -1e-4f) continue;
                        int wx = ((x % w) + w) % w, wy = ((y % h) + h) % h, i = wy * w + wx;
                        if (!overwrite && owner[i] >= 0) continue;
                        owner[i] = id;
                        if (uv1Out is not null && uvB is not null)
                        {
                            uv1Out[i * 2] = b0 * uvB[i0 * 2] + b1 * uvB[i1 * 2] + b2 * uvB[i2 * 2];
                            uv1Out[i * 2 + 1] = b0 * uvB[i0 * 2 + 1] + b1 * uvB[i1 * 2 + 1] + b2 * uvB[i2 * 2 + 1];
                        }
                    }
                }
            }
    }

    /// <summary>Widens [xl, xr] by where the edge a-b crosses the row at height py</summary>
    private static void Span(Vector2 a, Vector2 b, float py, ref float xl, ref float xr)
    {
        if ((a.Y > py && b.Y > py) || (a.Y < py && b.Y < py)) return;
        if (MathF.Abs(b.Y - a.Y) < 1e-6f) { xl = MathF.Min(xl, MathF.Min(a.X, b.X)); xr = MathF.Max(xr, MathF.Max(a.X, b.X)); return; }
        float x = a.X + (py - a.Y) / (b.Y - a.Y) * (b.X - a.X);
        xl = MathF.Min(xl, x); xr = MathF.Max(xr, x);
    }

    /// <summary>Grows each owner region into empty texels, so filtering and mips at the UV seams keep the new color</summary>
    private static void Dilate(int[] owner, float[]? uv1, int w, int h, int steps)
    {
        for (int s = 0; s < steps; s++)
        {
            var src = (int[])owner.Clone();
            Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    if (src[i] >= 0) continue;
                    int n = x > 0 && src[i - 1] >= 0 ? i - 1 : x < w - 1 && src[i + 1] >= 0 ? i + 1
                          : y > 0 && src[i - w] >= 0 ? i - w : y < h - 1 && src[i + w] >= 0 ? i + w : -1;
                    if (n < 0) continue;
                    owner[i] = src[n];
                    if (uv1 is not null) { uv1[i * 2] = uv1[n * 2]; uv1[i * 2 + 1] = uv1[n * 2 + 1]; }
                }
            });
        }
    }

    private static float[] SrgbToLinearTable()
    {
        var t = new float[256];
        for (int i = 0; i < 256; i++) { float v = i / 255f; t[i] = v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f); }
        return t;
    }

    private static byte ToSrgb(float v)
    {
        v = Math.Clamp(v, 0, 1);
        float s = v <= 0.0031308f ? v * 12.92f : 1.055f * MathF.Pow(v, 1 / 2.4f) - 0.055f;
        return (byte)Math.Clamp((int)MathF.Round(s * 255), 0, 255);
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (char c in name.ToLowerInvariant()) sb.Append(c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : '_');
        var s = sb.ToString().Trim('_');
        return s.Length == 0 ? "recolor" : s.Length > 32 ? s[..32] : s;
    }

    private static string SafeFolderName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        // No "." / ".." (they'd name the output folder itself or its parent) and no trailing dots Windows drops
        var s = new string(name.Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim().Trim('.').Trim();
        return s.Length == 0 ? "SF6 Recolor" : s;
    }

    private static void CopyTree(string from, string to)
    {
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(from, f);
            if (rel.Equals("modinfo.ini", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".pak", StringComparison.OrdinalIgnoreCase)) continue;
            var dst = Path.Combine(to, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(f, dst, true);
        }
    }
}
