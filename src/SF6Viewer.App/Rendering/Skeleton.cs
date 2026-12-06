using System.Numerics;
using System.Text.RegularExpressions;
using SF6Viewer.Formats.Physics;
using SF6Viewer.Formats.Mesh;
using SF6Viewer.Formats.Motion;

namespace SF6Viewer.App.Rendering;

/// <summary>
/// One skeleton for the whole character. Body, head and hair each ship their own skeleton, but the shared bones
/// (Root → Hip → Spine → Neck → Head) have the same names, so they are merged by name. Head and hair bones then follow
/// the body's head bone when an animation moves it.
/// Matrices use System.Numerics row-vector order: world = local * parentWorld, skin = inverseBind * world.
/// </summary>
public sealed partial class Skeleton
{
    private readonly List<string> _names = [];
    private readonly List<int> _parents = [];
    private readonly List<Matrix4x4> _bindLocal = [];
    private readonly Dictionary<string, int> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, int> _byHash = [];
    private (Vector3 s, Quaternion r, Vector3 t)[] _bindParts = [];
    private int[] _order = [];
    private Matrix4x4[] _cur = [];          // current local transforms (bind or animated)
    private readonly List<(string label, int anchor, List<int> members, bool swings)> _havokGroups = [];

    public Matrix4x4[] World { get; private set; } = [];
    public int Count => _names.Count;
    public bool IsEmpty => _names.Count == 0;
    public IReadOnlyList<string> Names => _names;

    /// <summary>Index of a bone by name, or -1 when the skeleton has no such bone.</summary>
    public int IndexOf(string name) => _byName.TryGetValue(name, out int i) ? i : -1;

    /// <summary>Adds a mesh's bones (merging by name) and returns mesh bone index → skeleton bone index.</summary>
    public int[] Add(MeshData mesh)
    {
        var map = new int[mesh.Bones.Count];
        var reparent = new List<(int bone, int newParent)>();
        for (int i = 0; i < mesh.Bones.Count; i++)
        {
            var b = mesh.Bones[i];
            if (_byName.TryGetValue(b.Name, out int existing))
            {
                map[i] = existing;
                // Same bone, different parent (a body mod hangs C_FaceRoot off the neck, the head mesh hangs it off C_Head):
                // the deeper parent wins, so face parts follow the head.
                if (b.Parent >= 0 && _byName.TryGetValue(mesh.Bones[b.Parent].Name, out int p) && p != _parents[existing]
                    && _parents[existing] >= 0 && IsAncestor(_parents[existing], p))
                    reparent.Add((existing, p));
                continue;
            }
            map[i] = _names.Count;
            _byName[b.Name] = _names.Count;
            _byHash.TryAdd(MotlistFile.BoneHash(b.Name), _names.Count);
            _names.Add(b.Name);
            _parents.Add(-2);              // fixed up below once every bone of this mesh has an index
            _bindLocal.Add(b.LocalTransform);
        }
        for (int i = 0; i < mesh.Bones.Count; i++)
            if (_parents[map[i]] == -2)
                _parents[map[i]] = mesh.Bones[i].Parent >= 0 && mesh.Bones[i].Parent < map.Length ? map[mesh.Bones[i].Parent] : -1;
        if (reparent.Count > 0)
        {
            var bindWorld = BindWorlds();
            foreach (var (bone, np) in reparent)
                if (!IsAncestor(bone, np))
                    SetParentKeepWorld(bone, np, bindWorld);
        }
        RecordSharedSkin(mesh, map);
        Finish();
        return map;
    }

    // Skin weight two bones share on the same vertices: tells which regular bone a simulated group really hangs from
    private readonly Dictionary<(int, int), float> _sharedSkin = [];
    private readonly Dictionary<int, Dictionary<string, float>> _boneMaterials = [];   // bone → skinned material weights
    private readonly Dictionary<int, List<Vector3>> _boneSamples = [];                  // bone → bind-pose vertices it mostly moves
    private static readonly Regex HairMaterial = new(@"hair|braid|tail|pony", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FlatSimBone = new(@"^(.*?)_*BoneSim\d*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // Havok cloth particles listed loose under a body bone, named per garment ("skirt0_012", "Trauser_R_Sim3", "n2_suitL_7", "hk_coat_Sim_R12")
    private static readonly Regex ClothParticleName = new(@"sim|skirt|coat|cloth|suit|trau?ser|trouser|pant|inner|dress|cape|mantle|frill|robe|sode|hakama|apron",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Headwear = new(@"hat|cap\b|_cap|helmet|hood|glass|mask|goggle", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LooseCloth = new(@"skirt|coat|cape|mantle|dress|frill|robe|apron|sode|flare|ribbon|tail|scarf|hakama|kimono|jacket",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // Body bones cloth particles can follow: (bone, the bone its segment runs to)
    private static readonly (string from, string[] to)[] BodySegments =
    [
        ("C_Hip", ["C_Spine1", "C_Spine"]), ("C_Spine1", ["C_Spine2"]), ("C_Spine2", ["C_Chest"]), ("C_Chest", ["C_Neck", "C_Neck1"]),
        ("C_Neck", ["C_Head"]), ("C_Head", []),
        ("L_Thigh", ["L_Knee"]), ("L_Knee", ["L_Foot"]), ("L_Foot", ["L_Toe"]),
        ("R_Thigh", ["R_Knee"]), ("R_Knee", ["R_Foot"]), ("R_Foot", ["R_Toe"]),
        ("L_Shoulder", ["L_UpperArm"]), ("L_UpperArm", ["L_ForeArm", "L_Forearm"]), ("L_ForeArm", ["L_Hand"]), ("L_Forearm", ["L_Hand"]), ("L_Hand", []),
        ("R_Shoulder", ["R_UpperArm"]), ("R_UpperArm", ["R_ForeArm", "R_Forearm"]), ("R_ForeArm", ["R_Hand"]), ("R_Forearm", ["R_Hand"]), ("R_Hand", []),
    ];

    // Cloth particles: follow a blend of nearby body bones (like skinning), then swing around that with physics
    private (int bone, float w, Vector3 local)[]?[] _drv = [];
    private Matrix4x4[] _drvOffset = [];
    private int[] _drvMain = [];
    private bool[] _cloth = [];
    private float[] _clothPull = [], _clothDev = [], _clothGrav = [];
    private int _clothColSet = -1;
    // Per cloth particle: leg segments it must stay at least its rest distance from (a mod's robe over wide hips keeps
    // clear of the thighs and buttocks when a leg swings, which body-sized capsules alone don't catch)
    private (int a, int b, float d)[]?[] _clear = [];

    private void RecordSharedSkin(MeshData mesh, int[] map)
    {
        if (mesh.BoneIndices is not { } bi || mesh.BoneWeights is not { } bw) return;
        var vertexMaterial = new int[mesh.VertexCount];
        Array.Fill(vertexMaterial, -1);                 // not drawn (shadow / LOD vertices): ignored
        foreach (var sm in mesh.SubMeshes)
            for (int k = sm.IndexStart; k < sm.IndexStart + sm.IndexCount && k < mesh.Indices.Length; k++)
                if (mesh.Indices[k] < vertexMaterial.Length) vertexMaterial[mesh.Indices[k]] = sm.MaterialIndex;
        Span<int> bones = stackalloc int[6];
        Span<float> weights = stackalloc float[6];
        for (int v = 0; v < mesh.VertexCount; v++)
        {
            if (vertexMaterial[v] < 0) continue;
            int n = 0;
            for (int j = 0; j < 6; j++)
            {
                float w = bw[v * 6 + j];
                int idx = bi[v * 6 + j];
                if (w <= 0 || idx >= mesh.WeightedBoneMap.Length) continue;
                int mb = mesh.WeightedBoneMap[idx];
                if (mb < 0 || mb >= map.Length) continue;
                bones[n] = map[mb]; weights[n] = w; n++;
                if (mesh.MaterialNames.ElementAtOrDefault(vertexMaterial[v]) is { } mat)
                {
                    if (!_boneMaterials.TryGetValue(map[mb], out var mats)) _boneMaterials[map[mb]] = mats = [];
                    mats[mat] = mats.GetValueOrDefault(mat) + w;
                }
            }
            // Body surface samples per dominant bone (not hair), to size collision capsules for any body shape
            int dom = -1; float domW = 0.5f;
            for (int a = 0; a < n; a++) if (weights[a] >= domW) { domW = weights[a]; dom = bones[a]; }
            if (dom >= 0 && !HairMaterial.IsMatch(mesh.MaterialNames[vertexMaterial[v]]))
            {
                if (!_boneSamples.TryGetValue(dom, out var list)) _boneSamples[dom] = list = [];
                if (list.Count < 4000) list.Add(new Vector3(mesh.Positions[v * 3], mesh.Positions[v * 3 + 1], mesh.Positions[v * 3 + 2]));
            }
            for (int a = 0; a < n; a++)
                for (int b = 0; b < n; b++)
                    if (bones[a] != bones[b])
                        _sharedSkin[(bones[a], bones[b])] = _sharedSkin.GetValueOrDefault((bones[a], bones[b])) + MathF.Min(weights[a], weights[b]);
        }
    }

    /// <summary>Root of a group of physics-driven bones listed flat under it: "HavokXxx_root", or a "SimJointGroup" of "sim_" bones.</summary>
    private bool IsSimulatedRoot(int i)
    {
        string name = _names[i];
        if (name.StartsWith("Havok", StringComparison.OrdinalIgnoreCase) && name.EndsWith("_root", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.Contains("SimJoint", StringComparison.OrdinalIgnoreCase)) return true;
        int kids = 0;
        for (int c = 0; c < _names.Count; c++)
        {
            if (_parents[c] != i) continue;
            if (!_names[c].StartsWith("sim_", StringComparison.OrdinalIgnoreCase)) return false;
            kids++;
        }
        return kids >= 4;
    }

    private bool IsAncestor(int ancestor, int bone)
    {
        for (int p = bone, guard = 0; p >= 0 && guard < 1000; p = _parents[p], guard++)
            if (p == ancestor) return true;
        return false;
    }

    private Matrix4x4[] BindWorlds()
    {
        var w = new Matrix4x4[_names.Count];
        var done = new bool[_names.Count];
        Matrix4x4 Get(int i)
        {
            if (done[i]) return w[i];
            done[i] = true;   // set first: guards against a parent cycle
            w[i] = _parents[i] >= 0 ? _bindLocal[i] * Get(_parents[i]) : _bindLocal[i];
            return w[i];
        }
        for (int i = 0; i < _names.Count; i++) Get(i);
        return w;
    }

    private void SetParentKeepWorld(int bone, int newParent, Matrix4x4[] bindWorld)
    {
        if (!Matrix4x4.Invert(bindWorld[newParent], out var inv)) return;
        _bindLocal[bone] = bindWorld[bone] * inv;
        _parents[bone] = newParent;
    }

    /// <summary>
    /// Havok-simulated bones (hats, braids: "HavokXxx_root" under the hip) are put in place by physics in game.
    /// Without physics they would ride on the hip, so each such group is attached rigidly to the regular bone
    /// nearest to it (usually the head).
    /// </summary>
    public void AttachSimulatedBones()
    {
        var bindWorld = BindWorlds();
        _havokGroups.Clear();
        // Groups: (label, top bones to re-attach, all simulated bones)
        var groups = new List<(string label, List<int> tops, List<int> members)>();
        foreach (int root in Enumerable.Range(0, _names.Count).Where(IsSimulatedRoot))
        {
            var tops = Enumerable.Range(0, _names.Count).Where(i => _parents[i] == root).ToList();
            var members = Enumerable.Range(0, _names.Count).Where(i => i != root && IsAncestor(root, i)).ToList();
            if (tops.Count > 0 && members.Count > 0) groups.Add((_names[root], tops, members));
        }
        // Havok cloth bones listed loose under a regular bone ("Simmesh02__Hidden_BoneSim4" under C_Hip): one group per name prefix
        var grouped = groups.SelectMany(g => g.members).ToHashSet();
        foreach (var flat in Enumerable.Range(0, _names.Count)
                     .Where(i => !grouped.Contains(i) && _parents[i] >= 0 && FlatSimBone.IsMatch(_names[i]) && !FlatSimBone.IsMatch(_names[_parents[i]]))
                     .GroupBy(i => (FlatSimBone.Match(_names[i]).Groups[1].Value, _parents[i])))
        {
            var tops = flat.ToList();
            if (tops.Count < 4) continue;
            var members = Enumerable.Range(0, _names.Count).Where(i => tops.Any(t => t == i || IsAncestor(t, i))).ToList();
            groups.Add((flat.Key.Value + "_BoneSim", tops, members));
        }
        // Other loose particle sets: same name pattern, same parent, mostly leaves
        grouped = groups.SelectMany(g => g.members).ToHashSet();
        var hasChild = new bool[_names.Count];
        for (int i = 0; i < _names.Count; i++) if (_parents[i] >= 0) hasChild[_parents[i]] = true;
        foreach (var flat in Enumerable.Range(0, _names.Count)
                     .Where(i => !grouped.Contains(i) && _parents[i] >= 0 && !grouped.Contains(_parents[i]) && !IsSimulatedRoot(_parents[i]))
                     .GroupBy(i => (Regex.Replace(_names[i], @"\d+", "#"), _parents[i])))
        {
            string pattern = flat.Key.Item1;
            var tops = flat.ToList();
            bool sim = pattern.Contains("sim", StringComparison.OrdinalIgnoreCase);
            // Named like cloth, or an unnamed particle set ("n2_down_07") hanging straight off the hip / spine / chest
            bool bodyHub = Regex.IsMatch(_names[flat.Key.Item2], @"^C_(Hip|Spine\d*|Chest)$");
            if (tops.Count < (sim ? 3 : 6) || pattern.Contains("_CH_") || !(ClothParticleName.IsMatch(pattern) || bodyHub)) continue;
            if (tops.Count(t => !hasChild[t]) < tops.Count * 0.8f) continue;
            var members = Enumerable.Range(0, _names.Count).Where(i => tops.Any(t => t == i || IsAncestor(t, i))).ToList();
            groups.Add((pattern, tops, members));
        }
        if (groups.Count == 0) { SetupClothDrivers([], bindWorld); Finish(); BuildPhysics(); return; }
        var inSim = groups.SelectMany(g => g.members).ToHashSet();
        var regular = Enumerable.Range(0, _names.Count).Where(i => !inSim.Contains(i) && !IsSimulatedRoot(i)).ToList();
        var clothGroups = new List<(List<int> members, bool loose)>();
        foreach (var (label, tops, members) in groups)
        {
            // Anchor: the regular bone that shares the most skin with the group (a ponytail's hair tie), else the
            // regular bone closest to any simulated bone of the group
            int anchor = -1;
            var memberSet = members.ToHashSet();
            var shared = new Dictionary<int, float>();
            foreach (var ((a, b), w) in _sharedSkin)
                if (memberSet.Contains(a) && !inSim.Contains(b) && _names[b] != "Root") shared[b] = shared.GetValueOrDefault(b) + w;
            if (shared.Count > 0) anchor = shared.MaxBy(kv => kv.Value).Key;
            var mats = new Dictionary<string, float>();
            foreach (int m in members)
                if (_boneMaterials.TryGetValue(m, out var bm))
                    foreach (var (k, v) in bm) mats[k] = mats.GetValueOrDefault(k) + v;
            string? mainMat = mats.Count > 0 ? mats.MaxBy(kv => kv.Value).Key : null;
            if (anchor < 0 && mainMat is not null)
            {
                // No vertex mixes both (Terry's ponytail): the regular bone skinning most of the same material (the hair tie)
                float most = 0;
                foreach (int r in regular)
                    if (_names[r] != "Root" && _boneMaterials.TryGetValue(r, out var rm) && rm.GetValueOrDefault(mainMat) > most) { most = rm[mainMat]; anchor = r; }
            }
            float best = float.MaxValue;
            if (anchor < 0)
                foreach (int m in members)
                    foreach (int r in regular)
                    {
                        float d = Vector3.DistanceSquared(bindWorld[m].Translation, bindWorld[r].Translation);
                        if (d < best && _names[r] != "Root" && !SpringName.IsMatch(_names[r])) { best = d; anchor = r; }   // not a swinging bone
                    }
            if (anchor < 0) continue;
            foreach (int c in tops) SetParentKeepWorld(c, anchor, bindWorld);
            // Swings when its names say so, or when it mostly skins hair (Terry's ponytail: "Simmesh02" bones on esf_Hair_PonyTail)
            bool hair = (mainMat is not null && HairMaterial.IsMatch(mainMat)) || HairMaterial.IsMatch(label);
            bool headwear = Headwear.IsMatch(label) || (mainMat is not null && Headwear.IsMatch(mainMat));
            if (!hair && !headwear)
            {
                // Clothes: follow the body bones they sit on, swing on top of that
                clothGroups.Add((members, LooseCloth.IsMatch(label) || (mainMat is not null && LooseCloth.IsMatch(mainMat))));
                if (Environment.GetEnvironmentVariable("SF6_DEBUG_SIM") is not null)
                    Console.WriteLine($"cloth group {label}: {members.Count} bones, material {mainMat}, loose {clothGroups[^1].loose}");
                continue;
            }
            bool swings = SpringHavokGroup.IsMatch(label) || members.Any(m => SpringHavokGroup.IsMatch(_names[m])) || hair;
            if (Environment.GetEnvironmentVariable("SF6_DEBUG_SIM") is not null)
                Console.WriteLine($"havok group {label}: {members.Count} bones, material {mainMat}, anchor {_names[anchor]}, swings {swings}");
            _havokGroups.Add((label, anchor, members, swings));
        }
        SetupClothDrivers(clothGroups, bindWorld);
        Finish();
        BuildPhysics();
    }

    private void SetupClothDrivers(List<(List<int> members, bool loose)> clothGroups, Matrix4x4[] bindWorld)
    {
        int n = _names.Count;
        _drv = new (int, float, Vector3)[]?[n];
        _drvOffset = new Matrix4x4[n];
        _drvMain = Enumerable.Repeat(-1, n).ToArray();
        _cloth = new bool[n];
        _clothPull = new float[n]; _clothDev = new float[n]; _clothGrav = new float[n];
        _clear = new (int, int, float)[]?[n];
        if (clothGroups.Count == 0) return;
        var legs = new List<(int a, int b)>();
        foreach (var (la, lb) in new[] { ("L_Thigh", "L_Knee"), ("L_Knee", "L_Foot"), ("R_Thigh", "R_Knee"), ("R_Knee", "R_Foot") })
            if (_byName.TryGetValue(la, out int ja) && _byName.TryGetValue(lb, out int jb)) legs.Add((ja, jb));

        var segs = new List<(int bone, Vector3 a, Vector3 b)>();
        foreach (var (from, to) in BodySegments)
        {
            if (!_byName.TryGetValue(from, out int fb)) continue;
            var a = bindWorld[fb].Translation;
            var b = a;
            foreach (var t in to) if (_byName.TryGetValue(t, out int tb)) { b = bindWorld[tb].Translation; break; }
            segs.Add((fb, a, b));
        }
        if (segs.Count == 0) return;

        foreach (var (members, loose) in clothGroups)
            foreach (int m in members)
            {
                var x = bindWorld[m].Translation;
                var near = segs.Select(sg => (sg.bone, d: DistToSegment(x, sg.a, sg.b), joint: sg.a))
                               .GroupBy(t => t.bone).Select(g => g.MinBy(t => t.d))
                               .OrderBy(t => t.d).Take(3).ToList();
                var w = near.Select(t => 1f / MathF.Pow(t.d * t.d + 1e-4f, 2f)).ToArray();
                float sum = w.Sum();
                var list = new List<(int, float, Vector3)>();
                for (int k = 0; k < near.Count; k++)
                {
                    float wk = w[k] / sum;
                    if (wk < 0.05f) continue;
                    Matrix4x4.Invert(bindWorld[near[k].bone], out var inv);
                    list.Add((near[k].bone, wk, Vector3.Transform(x, inv)));
                }
                float tot = list.Sum(l => l.Item2);
                _drv[m] = list.Select(l => (l.Item1, l.Item2 / tot, l.Item3)).ToArray();
                int main = list.MaxBy(l => l.Item2).Item1;
                _drvMain[m] = main;
                Matrix4x4.Invert(bindWorld[main], out var invMain);
                _drvOffset[m] = bindWorld[m] * invMain;
                // How far it may swing grows with the distance from the joint it hangs on (a skirt hem more than its waistband)
                float reach = MathF.Max(0.05f, near[0].d + Vector3.Distance(x, near[0].joint) * 0.5f);
                _cloth[m] = true;
                var clear = new List<(int, int, float)>();
                foreach (var (ja, jb) in legs)
                {
                    float d0 = DistToSegment(x, bindWorld[ja].Translation, bindWorld[jb].Translation);
                    if (d0 < 0.25f) clear.Add((ja, jb, d0 + 0.012f));
                }
                if (clear.Count > 0) _clear[m] = [.. clear];
                if (loose) { _clothPull[m] = Math.Clamp(0.006f / reach, 0.02f, 0.12f); _clothDev[m] = MathF.Min(0.3f * reach, 0.15f); _clothGrav[m] = 0.5f; }
                else { _clothPull[m] = 0.35f; _clothDev[m] = 0.012f; _clothGrav[m] = 0.2f; }
            }
    }

    /// <summary>
    /// Capsules along limb bones, as thick as this mesh is there: the 35th percentile of how far the skinned vertices around
    /// the middle of each segment sit from it (simulated bones' vertices left out).
    /// </summary>
    private List<Collider> LimbCapsules(Matrix4x4[] bindWorld, HashSet<int> exclude, (string a, string b)[] segments)
    {
        var list = new List<Collider>();
        foreach (var (a, b) in segments)
        {
            if (!_byName.TryGetValue(a, out int ja) || !_byName.TryGetValue(b, out int jb)) continue;
            var pa = bindWorld[ja].Translation; var pb = bindWorld[jb].Translation;
            var ab = pb - pa;
            var dists = new List<float>();
            foreach (var (bone, samples) in _boneSamples)
            {
                if (exclude.Contains(bone)) continue;
                foreach (var x in samples)
                {
                    float t = Vector3.Dot(x - pa, ab) / MathF.Max(ab.LengthSquared(), 1e-10f);
                    if (t < 0.1f || t > 0.9f) continue;
                    float d = Vector3.Distance(x, pa + ab * t);
                    if (d < 0.2f) dists.Add(d);
                }
            }
            if (dists.Count < 20) continue;
            dists.Sort();
            float r = dists[(int)(dists.Count * 0.35f)];
            list.Add(new Collider(ja, jb, Vector3.Zero, Vector3.Zero, r, r * 0.85f, false));
        }
        return list;
    }

    private static float DistToSegment(Vector3 p, Vector3 a, Vector3 b)
    {
        var ab = b - a;
        float t = ab.LengthSquared() > 1e-10f ? Math.Clamp(Vector3.Dot(p - a, ab) / ab.LengthSquared(), 0f, 1f) : 0f;
        return Vector3.Distance(p, a + ab * t);
    }

    private void Finish()
    {
        _bindParts = _bindLocal.Select(m => Matrix4x4.Decompose(m, out var s, out var r, out var t) ? (s, r, t) : (Vector3.One, Quaternion.Identity, m.Translation)).ToArray();
        // Parents before children, whatever order the meshes listed them in
        var order = new List<int>(_names.Count);
        var state = new byte[_names.Count];
        void Visit(int i)
        {
            if (state[i] != 0) return;
            state[i] = 1;
            if (_parents[i] >= 0) Visit(_parents[i]);
            state[i] = 2;
            order.Add(i);
        }
        for (int i = 0; i < _names.Count; i++) Visit(i);
        _order = [.. order];
        World = new Matrix4x4[_names.Count];
        SetBindPose();
    }

    public void SetBindPose() => Compose(i => _bindLocal[i]);

    /// <param name="inPlace">Keep the character on the spot: drop the root's horizontal movement</param>
    public void Pose(MotionClip clip, float frame, bool inPlace) => Pose(clip, frame, inPlace, null, 0, 1);

    /// <summary>Poses with <paramref name="clip"/>, cross-fading from <paramref name="from"/> (weight 0 = all from, 1 = all clip).</summary>
    public void Pose(MotionClip clip, float frame, bool inPlace, MotionClip? from, float fromFrame, float weight)
    {
        var locals = Sample(clip, frame, inPlace);
        if (from is not null && weight < 1)
        {
            var a = Sample(from, fromFrame, inPlace);
            float w = Math.Clamp(weight, 0, 1);
            for (int i = 0; i < locals.Length; i++)
            {
                var qa = a[i].r; var qb = locals[i].r;
                if (Quaternion.Dot(qa, qb) < 0) qb = -qb;
                locals[i] = (Vector3.Lerp(a[i].s, locals[i].s, w), Quaternion.Normalize(Quaternion.Slerp(qa, qb, w)), Vector3.Lerp(a[i].t, locals[i].t, w));
            }
        }
        if (Face is { } rig) ApplyFace(rig, locals, clip, frame, from is not null && weight < 1 ? from : null, fromFrame, weight);
        Compose(i => Matrix4x4.CreateScale(locals[i].s) * Matrix4x4.CreateFromQuaternion(locals[i].r) * Matrix4x4.CreateTranslation(locals[i].t));
    }

    /// <summary>Facial expressions: set to the fighter's facial rig to animate the face along with the body clips.</summary>
    public FacialRig? Face
    {
        get => _face;
        set { _face = value; _faceBones = value is null ? [] : [.. value.BoneHashes.Select(h => _byHash.TryGetValue(h, out int i) ? i : -1)]; }
    }
    private FacialRig? _face;
    private int[] _faceBones = [];
    private readonly float[] _faceWeights = FacialRig.NewWeights();
    /// <summary>The facial clip used for the last pose (UI)</summary>
    public string? FaceClipName { get; private set; }

    private void ApplyFace(FacialRig rig, (Vector3 s, Quaternion r, Vector3 t)[] locals, MotionClip clip, float frame, MotionClip? from, float fromFrame, float weight)
    {
        Array.Clear(_faceWeights);
        var (face, ff) = rig.Match(clip, frame);
        FaceClipName = face?.Name;
        float w = from is null ? 1 : Math.Clamp(weight, 0, 1);
        if (face is not null) rig.Weights(face, ff, _faceWeights, w);
        if (from is not null && rig.Match(from, fromFrame) is ({ } pf, var pff)) rig.Weights(pf, pff, _faceWeights, 1 - w);
        for (int k = 0; k < _faceBones.Length; k++)
        {
            int i = _faceBones[k];
            if (i < 0) continue;
            var (s, r, t) = locals[i];
            rig.Apply(k, _faceWeights, ref s, ref r, ref t);
            locals[i] = (s, r, t);
        }
    }

    private (Vector3 s, Quaternion r, Vector3 t)[] Sample(MotionClip clip, float frame, bool inPlace)
    {
        var locals = _bindParts.ToArray();
        foreach (var anim in clip.Bones)
        {
            if (!_byHash.TryGetValue(anim.BoneHash, out int i)) continue;
            var (s, r, t) = locals[i];
            if (anim.SamplePosition(frame) is { } p) t = p;
            if (anim.SampleRotation(frame) is { } q) r = q;
            if (anim.SampleScale(frame) is { } sc) s = sc;
            if (inPlace && _parents[i] < 0) t = new Vector3(0, t.Y, 0);
            locals[i] = (s, r, t);
        }
        return locals;
    }

    private void Compose(Func<int, Matrix4x4> local)
    {
        if (_cur.Length != _names.Count) _cur = new Matrix4x4[_names.Count];
        foreach (int i in _order)
        {
            _cur[i] = local(i);
            World[i] = _parents[i] >= 0 ? _cur[i] * World[_parents[i]] : _cur[i];
        }
        if (_drv.Length != _names.Count) return;
        // Cloth particles: placed by the body bones around them (after all of those are posed), then their children
        bool any = false;
        var moved = new bool[_names.Count];
        foreach (int i in _order)
        {
            if (_drv[i] is { } drivers)
            {
                var pos = Vector3.Zero;
                foreach (var (b, w, lp) in drivers) pos += Vector3.Transform(lp, World[b]) * w;
                World[i] = (_drvOffset[i] * World[_drvMain[i]]) with { Translation = pos };
                moved[i] = any = true;
            }
            else if (any && _parents[i] >= 0 && moved[_parents[i]])
            {
                World[i] = _cur[i] * World[_parents[i]];
                moved[i] = true;
            }
        }
    }

    // ------------------------------------------------------------------ physics
    // Each simulated bone carries a "tail" point (its child's position) with inertia. Per step the tail falls under
    // gravity, is optionally pulled back toward the animated pose, keeps its length, may not bend further than the
    // node's angle limit away from the animated direction, and is pushed out of the body's collision capsules.
    // The bone is then rotated to point at the tail.
    // Parameters come from the game's .chain files when the costume has them; otherwise bones are picked by name.
    // Havok cloth / hair particles (flat children of a HavokXxx_root) are simulated as free points.

    /// <summary>The costume's physics files (one per part). Set before <see cref="AttachSimulatedBones"/>.</summary>
    public List<ChainFile> Chains { get; } = [];

    private static readonly Regex SpringName = new(
        @"hair|_CH_|jiggle|bust|bonesim|cord|ribbon|skirt|sode|mantle|cape|tail|knot|band|cloth|necklace|tassel|braid|scarf|sash|apron|hood|chain",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NotSpring = new(@"_HJ|_Start$|offset|Dummy|root", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SpringHavokGroup = new(@"hair|braid|cloth|skirt|cape|mantle|tail|ribbon|cord|scarf", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const float Step = 1f / 60f;    // chain parameters are per 60 Hz step
    private int[] _effParent = [];          // parent used by the physics pass (Havok particles: nearest particle toward the anchor)
    private bool[] _havok = [];             // Havok particle, simulated as a free point
    private float[] _restLen = [];          // Havok particle: rest distance to its physics parent
    private int[] _physOrder = [];          // every bone at or below a simulated bone, parents first
    private int[] _tailChild = [];          // simulated bone → child whose position is the tail (-1: none)
    private float[] _colRadiusRaw = [], _damp2 = [];
    private float[] _spring = [], _damp = [], _maxAngle = [], _colRadius = [], _jiggleRange = [], _jigSpring = [], _follow = [];
    private Vector3[] _gravity = [];        // m/s², already multiplied by the node's gravity coefficient
    private int[] _colSet = [];             // index into _colliders sets (-1: no collision)
    private readonly List<List<Collider>> _colliders = [];
    private Vector3[] _tail = [], _prevTail = [], _jig = [], _prevJig = [], _prevTarget = [];
    private int _havokNearHeadSet = -1;     // the same without the arm and leg capsules, for particles on the head
    private bool[] _havokNearHead = [];      // Havok particle that sits on the head (scalp, bun, top of a ponytail)
    private int _havokColSet = -1;          // body colliders used by Havok particles (the largest chain collision set)
    private const float HavokMaxAngle = 60f * MathF.PI / 180f;
    private bool _simValid;
    private Vector3 _lastAnchor;
    private float _accum;

    private readonly record struct Collider(int Joint, int Pair, Vector3 Pos, Vector3 PairPos, float R0, float R1, bool Sphere, Quaternion Rot = default);

    public int SpringCount { get; private set; }
    public bool UsesGameData { get; private set; }

    private void BuildPhysics()
    {
        int n = _names.Count;
        var bindWorld = BindWorlds();
        _effParent = [.. _parents];
        _havok = new bool[n];
        _restLen = new float[n];
        _tailChild = Enumerable.Repeat(-1, n).ToArray();
        _spring = new float[n]; _damp = new float[n]; _maxAngle = new float[n]; _colRadius = new float[n]; _jiggleRange = new float[n]; _jigSpring = new float[n]; _follow = new float[n]; _colRadiusRaw = new float[n]; _damp2 = new float[n];
        _gravity = new Vector3[n];
        _colSet = Enumerable.Repeat(-1, n).ToArray();
        _colliders.Clear();
        var simulated = new bool[n];

        // Havok particles → chains grown from the anchor by distance
        foreach (var (_, anchor, members, swings) in _havokGroups)
        {
            if (!swings) continue;   // hats and other rigid props stay attached
            var placed = new List<int> { anchor };
            foreach (int m in members.OrderBy(m => Vector3.DistanceSquared(bindWorld[m].Translation, bindWorld[anchor].Translation)))
            {
                int best = anchor; float bd = float.MaxValue;
                foreach (int p in placed)
                {
                    float d = Vector3.DistanceSquared(bindWorld[m].Translation, bindWorld[p].Translation);
                    if (d < bd) { bd = d; best = p; }
                }
                _effParent[m] = best;
                _havok[m] = true;
                _restLen[m] = MathF.Sqrt(bd);
                placed.Add(m);
                simulated[m] = true;
            }
        }

        for (int i = 0; i < n && i < _cloth.Length; i++) if (_cloth[i]) simulated[i] = true;

        UsesGameData = Chains.Count > 0;
        if (UsesGameData)
        {
            foreach (var chain in Chains.Distinct())   // parts may share one mod chain file
            {
                var set = new List<Collider>();
                foreach (var c in chain.Collisions)
                {
                    if (!_byHash.TryGetValue(c.JointHash, out int j)) continue;
                    int pj = _byHash.TryGetValue(c.PairJointHash, out int x) ? x : j;
                    // Shape 1 sphere, 2 capsule (one radius; EndRadius holds the 0.1 editor default), 5 tapered capsule
                    float endR = c.Shape == 5 && c.EndRadius > 0 ? c.EndRadius : c.Radius;
                    set.Add(new Collider(j, pj, c.Position, c.PairPosition, c.Radius, endR, c.Shape == 1, c.RotationOffset));
                }
                _colliders.Add(set);
                int setIdx = _colliders.Count - 1;

                foreach (var g in chain.Groups)
                {
                    // A strand whose node is pinned to another joint (a cord running between two props) needs a two-ended
                    // rope solver; keep it in its animated shape instead of letting it fall
                    if (g.Nodes.Any(nd => nd.ConstraintJointHash != 0)) continue;
                    if (!_byName.TryGetValue(g.TerminateNodeName, out int tip) && !_byHash.TryGetValue(g.TerminateNodeHash, out tip)) continue;
                    var bones = new List<int> { tip };
                    while (bones.Count < g.Nodes.Count && _parents[bones[^1]] >= 0) bones.Add(_parents[bones[^1]]);
                    bones.Reverse();                                   // root first, like the node list
                    if (bones.Count != g.Nodes.Count) continue;
                    var st = chain.SettingFor(g);
                    var grav = st?.Gravity ?? new Vector3(0, -9.8f, 0);
                    for (int k = 0; k < bones.Count; k++)
                    {
                        var node = g.Nodes[k];
                        int b = bones[k];
                        if (node.Jiggle is { } jg)
                        {
                            // Jiggle: the bone itself wobbles inside a small range around its animated position, and it also
                            // swings toward its end node within the node's angle limit. Jiggle mods mostly raise that limit
                            // (bust 5° → 25°) and the setting's spring/damping, so those drive the swing.
                            simulated[b] = true;
                            _jiggleRange[b] = MathF.Max(jg.Range.X, MathF.Max(jg.Range.Y, jg.Range.Z));
                            _gravity[b] = grav * jg.GravityCoef;
                            _damp[b] = Math.Clamp(st?.Damping ?? 0.1f, 0.02f, 0.9f);
                            _jigSpring[b] = MathF.Max(st?.SpringForce ?? 0, 0.15f);
                            if (k == bones.Count - 1) continue;
                            _tailChild[b] = bones[k + 1];
                            // A little spring even at 0, so the swing settles back instead of resting at the limit
                            _spring[b] = Math.Clamp(st?.SpringForce ?? 0f, 0.03f, 1f);
                            float jl = node.AngleLimitRad;
                            _maxAngle[b] = jl > 1e-4f ? MathF.Min(jl, MathF.PI * 0.75f) : 10f * MathF.PI / 180f;
                            _colSet[b] = -1;
                            continue;
                        }
                        if (k == bones.Count - 1) continue;            // the tip node has no segment of its own
                        simulated[b] = true;
                        _tailChild[b] = bones[k + 1];
                        _damp[b] = Math.Clamp(st?.Damping ?? 0.1f, 0f, 1f);
                        _damp2[b] = st?.SecondDamping ?? 0f;
                        _spring[b] = Math.Clamp(st?.SpringForce ?? 0f, 0f, 1f);
                        // motionForce (v52): below 1 the strand partly rides along with the body instead of lagging behind
                        float mf = st?.MotionForce ?? 0f;
                        _follow[b] = mf > 0 ? Math.Clamp(1f - mf, 0f, 1f) : 0f;
                        _gravity[b] = grav * g.Nodes[k + 1].GravityCoef;
                        float lim = node.AngleLimitRad;
                        _maxAngle[b] = lim > 1e-4f ? MathF.Min(lim, MathF.PI) : MathF.PI;
                        _colRadius[b] = MathF.Min(g.Nodes[k + 1].CollisionRadius, 0.02f);   // 0.1 is the editor default; keep it small
                        _colRadiusRaw[b] = g.Nodes[k + 1].CollisionRadius;
                        _colSet[b] = set.Count > 0 ? setIdx : -1;
                    }
                }
            }
        }
        else
        {
            // No physics file: guess from bone names
            var kids = new List<int>[n];
            for (int i = 0; i < n; i++) kids[i] = [];
            for (int i = 0; i < n; i++) if (_parents[i] >= 0) kids[_parents[i]].Add(i);
            for (int i = 0; i < n; i++)
            {
                if (_havok[i] || _parents[i] < 0 || !SpringName.IsMatch(_names[i]) || NotSpring.IsMatch(_names[i])) continue;
                if (kids[i].Count(c => !NotSpring.IsMatch(_names[c])) > 1) continue;   // a hub (hair root): its strands swing
                int tail = -1; float best = 1e-6f;
                foreach (int c in kids[i])
                {
                    float d = Vector3.DistanceSquared(bindWorld[c].Translation, bindWorld[i].Translation);
                    if (d > best) { best = d; tail = c; }
                }
                if (tail < 0) continue;
                bool jiggle = _names[i].Contains("jiggle", StringComparison.OrdinalIgnoreCase) || _names[i].Contains("bust", StringComparison.OrdinalIgnoreCase);
                simulated[i] = true;
                _tailChild[i] = tail;
                _spring[i] = jiggle ? 0.2f : 0.03f;
                _damp[i] = jiggle ? 0.4f : 0.3f;
                _gravity[i] = jiggle ? Vector3.Zero : new Vector3(0, -6f, 0);
                _maxAngle[i] = (jiggle ? 10f : 35f) * MathF.PI / 180f;
            }
        }

        // Hair particles collide with the torso as this mesh actually is (mods change body shapes; the game's capsules fit the
        // stock body): capsules along hip → spine → chest → neck, radius from the skinned vertices around each segment
        _havokColSet = -1; _havokNearHeadSet = -1; _havokNearHead = [];
        if (_havok.Any(h => h))
        {
            var body = new List<Collider>();
            string[] spine = ["C_Hip", "C_Spine1", "C_Spine2", "C_Chest", "C_Neck"];
            var bones = spine.Select(nm => _byName.TryGetValue(nm, out int b) ? b : -1).Where(b => b >= 0).ToList();
            var clothBones = _havokGroups.Where(g => !g.swings).SelectMany(g => g.members).ToList();
            for (int k = 0; k + 1 < bones.Count; k++)
            {
                var a = bindWorld[bones[k]].Translation; var b = bindWorld[bones[k + 1]].Translation;
                var ab = b - a;
                // The segment's own vertices, plus clothes driven by rigid cloth groups (Terry's vest) around this segment
                var samples = new List<Vector3>(_boneSamples.GetValueOrDefault(bones[k]) ?? []);
                foreach (int cb in clothBones)
                    if (_boneSamples.TryGetValue(cb, out var cs))
                        foreach (var x in cs)
                        {
                            float t = ab.LengthSquared() > 1e-10f ? Vector3.Dot(x - a, ab) / ab.LengthSquared() : -1f;
                            if (t >= 0f && t < 1f && Vector3.Distance(x, a + ab * t) < 0.3f) samples.Add(x);
                        }
                if (samples.Count < 20) continue;
                // Radius = how far the back surface sits from the spine (hair lies on the back; torsos are wider than deep).
                // Characters face +Z in bind pose.
                var dists = new List<float>();
                foreach (var x in samples)
                {
                    float t = ab.LengthSquared() > 1e-10f ? Math.Clamp(Vector3.Dot(x - a, ab) / ab.LengthSquared(), 0f, 1f) : 0f;
                    var off = x - (a + ab * t);
                    float dl = off.Length();
                    if (dl > 1e-4f && -off.Z / dl > 0.8f) dists.Add(dl);
                }
                if (dists.Count < 10) continue;
                dists.Sort();
                float r = dists[(int)(dists.Count * 0.6f)];
                body.Add(new Collider(bones[k], bones[k + 1], Vector3.Zero, Vector3.Zero, r, r, false));
            }
            // Swinging hair also meets the arms and legs (Mai's ponytail swept through them), measured on this mesh like the
            // torso, and the body shapes the game's own physics files define for this costume
            var simBones = _havokGroups.SelectMany(g => g.members).Concat(Enumerable.Range(0, n).Where(i => i < _cloth.Length && _cloth[i])).ToHashSet();
            if (Tune.HavokGameColliders)
                foreach (var set in _colliders.ToList())
                    foreach (var c in set)
                        if (!body.Any(x => x.Joint == c.Joint && x.Pair == c.Pair && x.Pos == c.Pos && x.PairPos == c.PairPos)) body.Add(c);
            // Particles on the head don't meet the arms: raised arms beside the head pushed them into the skull (Chun-Li 003's
            // hair sank into her head in a jump with the arms up). The head isn't a collider, so nothing pushed them back out.
            var nearHeadSet = new List<Collider>(body);
            _havokNearHead = new bool[n];
            int head = new[] { "C_Head", "Head" }.Select(nm => _byName.TryGetValue(nm, out int b) ? b : -1).FirstOrDefault(b => b >= 0, -1);
            if (head < 0) head = Enumerable.Range(0, n).FirstOrDefault(i => _names[i].EndsWith("Head", StringComparison.OrdinalIgnoreCase) && !simBones.Contains(i), -1);
            if (head >= 0 && _boneSamples.TryGetValue(head, out var headVerts) && headVerts.Count >= 20)
            {
                var hc = bindWorld[head].Translation;
                var hd = headVerts.Select(v => Vector3.Distance(v, hc)).OrderBy(x => x).ToList();
                float headR = hd[(int)(hd.Count * 0.9f)] * 1.25f;   // the skull plus the hair lying on it
                for (int i = 0; i < n; i++)
                    if (_havok[i] && Vector3.Distance(bindWorld[i].Translation, hc) < headR) _havokNearHead[i] = true;
            }
            if (Tune.HavokLimbs) body.AddRange(LimbCapsules(bindWorld, simBones, [("L_UpperArm", "L_ForeArm"), ("L_ForeArm", "L_Hand"), ("R_UpperArm", "R_ForeArm"), ("R_ForeArm", "R_Hand"),
                ("L_Thigh", "L_Knee"), ("L_Knee", "L_Foot"), ("R_Thigh", "R_Knee"), ("R_Knee", "R_Foot")]));
            if (body.Count > 0)
            {
                _colliders.Add(body); _havokColSet = _colliders.Count - 1;
                _colliders.Add(nearHeadSet); _havokNearHeadSet = _colliders.Count - 1;
            }
        }
        // Clothes collide with the legs (and the torso capsules above): legs as they are in this mesh
        _clothColSet = -1;
        if (_cloth.Any(c => c))
        {
            var set = _havokColSet >= 0 ? new List<Collider>(_colliders[_havokColSet]) : [];
            var clothSet = Enumerable.Range(0, n).Where(i => _cloth[i]).ToHashSet();
            foreach (var c in LimbCapsules(bindWorld, clothSet, [("L_Thigh", "L_Knee"), ("L_Knee", "L_Foot"), ("R_Thigh", "R_Knee"), ("R_Knee", "R_Foot")]))
                if (!set.Contains(c)) set.Add(c);
            if (set.Count > 0) { _colliders.Add(set); _clothColSet = _colliders.Count - 1; }
        }

        if (_havokColSet < 0)
            for (int k = 0; k < _colliders.Count; k++)
                if (_colliders[k].Count > 0 && (_havokColSet < 0 || _colliders[k].Count > _colliders[_havokColSet].Count)) _havokColSet = k;

        var children = new List<int>[n];
        for (int i = 0; i < n; i++) children[i] = [];
        for (int i = 0; i < n; i++) if (_effParent[i] >= 0) children[_effParent[i]].Add(i);
        var order = new List<int>();
        var inSet = new bool[n];
        void Visit(int i, bool under)
        {
            bool mine = under || simulated[i];
            if (mine && !inSet[i]) { inSet[i] = true; order.Add(i); }
            foreach (int c in children[i]) Visit(c, mine);
        }
        for (int i = 0; i < n; i++) if (_effParent[i] < 0) Visit(i, false);
        _physOrder = [.. order];
        SpringCount = _physOrder.Count(i => _tailChild[i] >= 0 || _havok[i] || _jiggleRange[i] > 0 || (i < _cloth.Length && _cloth[i]));
        _tail = new Vector3[n]; _prevTail = new Vector3[n]; _jig = new Vector3[n]; _prevJig = new Vector3[n]; _prevTarget = new Vector3[n];
        _simValid = false;
    }

    /// <summary>Clears the simulation so bones restart from the current pose (character switch, scrubbing).</summary>
    public void ResetPhysics() => _simValid = false;

    /// <summary>Advances physics by <paramref name="dt"/> on top of the pose from Pose / SetBindPose.</summary>
    /// <param name="amount">Scales how far things may swing (angle limits, jiggle range); 1 = game values</param>
    /// <param name="gravityScale">Multiplies gravity</param>
    public void Simulate(float dt, float amount = 1f, float gravityScale = 1f)
    {
        if (SpringCount == 0 || dt <= 0) return;
        var anchorPos = World.Length > 0 ? World[0].Translation : Vector3.Zero;
        for (int b = 0; b < World.Length && b < 3; b++) if (_names[b] == "C_Hip") anchorPos = World[b].Translation;
        // Restart on the first frame, or when the whole character jumps (clip loop, scrubbing): more than 30 cm in a frame
        bool reset = !_simValid || Vector3.DistanceSquared(anchorPos, _lastAnchor) > 0.09f;
        _lastAnchor = anchorPos;
        var animated = World.ToArray();          // the pose before physics; each sub-step starts from it
        if (reset) { _accum = 0; StepOnce(animated, reset: true, amount, gravityScale); _simValid = true; return; }
        _accum = Math.Min(_accum + dt, Step * 4);
        int steps = 0;
        while (_accum >= Step) { _accum -= Step; steps++; }
        if (steps == 0) steps = 1;               // still re-apply the bones to the fresh pose
        for (int s = 0; s < steps; s++)
        {
            if (s > 0) Array.Copy(animated, World, World.Length);
            StepOnce(animated, reset: false, amount, gravityScale);
        }
    }

    private void StepOnce(Matrix4x4[] animated, bool reset, float amount, float gravityScale)
    {
        float dt2 = Step * Step;
        foreach (int i in _physOrder)
        {
            int p = _effParent[i];
            if (_cloth.Length > i && _cloth[i])
            {
                // Cloth particle: a damped spring around where the body bones put it, with gravity, kept out of the legs
                var goal = animated[i].Translation;
                if (reset) _tail[i] = _prevTail[i] = goal;
                else
                {
                    var cn = _tail[i] + (_tail[i] - _prevTail[i]) * Tune.ClothKeep + (goal - _tail[i]) * _clothPull[i]
                             + new Vector3(0, -9.8f, 0) * _clothGrav[i] * gravityScale * dt2;
                    var off = cn - goal;
                    float dev = _clothDev[i] * amount, ol = off.Length();
                    if (ol > dev) cn = goal + off * (dev / ol);
                    if (_clothColSet >= 0) cn = Collide(cn, 0.01f, _colliders[_clothColSet]);
                    if (_clear.Length > i && _clear[i] is { } clear)
                        foreach (var (ja, jb, d0) in clear)
                        {
                            var a = World[ja].Translation; var ab = World[jb].Translation - a;
                            float t = Math.Clamp(Vector3.Dot(cn - a, ab) / MathF.Max(ab.LengthSquared(), 1e-10f), 0f, 1f);
                            var cp = a + ab * t; var dv = cn - cp; float dd = dv.Length();
                            if (dd < d0 && dd > 1e-6f) cn = cp + dv * (d0 / dd);
                        }
                    _prevTail[i] = _tail[i];
                    _tail[i] = cn;
                }
                World[i] = animated[i] with { Translation = _tail[i] };
                continue;
            }
            if (_havok[i])
            {
                // Havok particle: a free point with inertia, gently pulled toward where it sits rigidly on the anchor,
                // kept at its rest distance from the particle above it. Its orientation stays rigid.
                var rigid = animated[i];
                var goal = rigid.Translation;
                var up = World[p].Translation;
                if (reset) _tail[i] = _prevTail[i] = goal;
                else
                {
                    var hn = _tail[i] + (_tail[i] - _prevTail[i]) * Tune.HavokKeep + (goal - _tail[i]) * Tune.HavokPull + new Vector3(0, -9.8f, 0) * gravityScale * dt2;
                    int hset = _havokNearHead.Length > i && _havokNearHead[i] && _havokNearHeadSet >= 0 ? _havokNearHeadSet : _havokColSet;
                    if (hset >= 0) hn = Collide(hn, 0.03f, _colliders[hset]);
                    var d = hn - up;
                    float hdl = d.Length();
                    if (hdl > 1e-6f) hn = up + d * (_restLen[i] / hdl);
                    if (hset >= 0) hn = Collide(hn, 0.03f, _colliders[hset]);
                    // Stay within a cone around the rigid direction, so a strand can't fall through the body
                    var rigidDir = goal - animated[p].Translation;
                    var hq = FromTo(rigidDir, hn - up);
                    float ha = 2f * MathF.Acos(Math.Clamp(hq.W, -1f, 1f)), hmax = MathF.Min(Tune.HavokMax * MathF.PI / 180f * amount, MathF.PI);
                    if (ha > hmax && ha > 1e-5f)
                    {
                        hq = Quaternion.Slerp(Quaternion.Identity, hq, hmax / ha);
                        var dirN = rigidDir.LengthSquared() > 1e-12f ? Vector3.Normalize(rigidDir) : Vector3.UnitY;
                        hn = up + Vector3.Transform(dirN, hq) * _restLen[i];
                    }
                    _prevTail[i] = _tail[i];
                    _tail[i] = hn;
                }
                World[i] = rigid with { Translation = _tail[i] };
                continue;
            }
            if (p >= 0) World[i] = _cur[i] * World[p];

            if (_jiggleRange[i] > 0)
            {
                var home = World[i].Translation;
                if (reset) _jig[i] = _prevJig[i] = home;
                else
                {
                    var next = _jig[i] + (_jig[i] - _prevJig[i]) * (1f - _damp[i]) + (home - _jig[i]) * _jigSpring[i] + _gravity[i] * gravityScale * dt2;
                    var off = next - home;
                    float range = _jiggleRange[i] * amount, ol = off.Length();
                    if (ol > range) next = home + off * (range / ol);
                    _prevJig[i] = _jig[i];
                    _jig[i] = next;
                }
                World[i] = World[i] with { Translation = _jig[i] };
            }

            int c = _tailChild[i];
            if (c < 0) continue;
            var head = World[i].Translation;
            var target = (_cur[c] * World[i]).Translation;
            float len = Vector3.Distance(target, head);
            if (reset || len < 1e-6f) { _tail[i] = _prevTail[i] = _prevTarget[i] = target; continue; }

            // Ride along with the body: shift the point and its history together, so this adds no speed
            float follow = MathF.Max(_follow[i] + (1f - _follow[i]) * Math.Clamp(1f - amount, 0f, 1f), Tune.Carry);
            var carried = (target - _prevTarget[i]) * follow;
            _prevTarget[i] = target;
            _tail[i] += carried; _prevTail[i] += carried;
            // The spring restores the segment toward its animated direction in world space, not toward the parent's
            // simulated frame: otherwise a sagging root drags every segment's goal down with it and a stiff short strand
            // (Cammy's side lock, spring 0.1) folds over the face. Angle limits stay relative to the parent, so long
            // braids can still hang.
            var animDir = animated[c].Translation - animated[i].Translation;
            var rest = animDir.LengthSquared() > 1e-12f ? head + Vector3.Normalize(animDir) * len : target;
            var tune = Tune;
            // RestBlend 1: the spring pulls toward the shape the strand has relative to its (simulated) parent instead
            if (tune.RestBlend > 0) rest = Vector3.Lerp(rest, target, tune.RestBlend);
            float damp = Math.Clamp(_damp[i] * tune.DampScale + tune.DampAdd + _damp2[i] * tune.SecondDampW, 0f, 1f);
            float spring = Math.Clamp(_spring[i] * tune.SpringScale + tune.SpringAdd, 0f, 1f);
            float colR = tune.ColRadiusCap < 0 ? _colRadiusRaw[i] : MathF.Min(_colRadiusRaw[i], tune.ColRadiusCap);
            var tail = _tail[i] + (_tail[i] - _prevTail[i]) * (1f - damp) + (rest - _tail[i]) * spring + _gravity[i] * gravityScale * tune.GravScale * dt2;
            if (_colSet[i] >= 0 && tune.ColScale > 0) tail = Collide(tail, colR, _colliders[_colSet[i]], tune.ColScale);
            var dir = tail - head;
            float dl = dir.Length();
            tail = dl > 1e-6f ? head + dir * (len / dl) : target;
            // Angle limit: around the parent's (simulated) direction, or around the animated direction
            var limRef = tune.LimitToAnimated && animDir.LengthSquared() > 1e-12f ? Vector3.Normalize(animDir) * len : target - head;
            var lq = FromTo(limRef, tail - head);
            float angle = 2f * MathF.Acos(Math.Clamp(lq.W, -1f, 1f));
            float max = MathF.Min(_maxAngle[i] * amount * tune.LimitScale, MathF.PI);
            if (angle > max && angle > 1e-5f)
                tail = head + Vector3.Transform(limRef, Quaternion.Slerp(Quaternion.Identity, lq, max / angle));
            if (tune.CollideAfter && _colSet[i] >= 0 && tune.ColScale > 0)
            {
                tail = Collide(tail, colR, _colliders[_colSet[i]], tune.ColScale);
                var d2 = tail - head; float l2 = d2.Length();
                if (l2 > 1e-6f) tail = head + d2 * (len / l2);
            }
            var q = FromTo(target - head, tail - head);
            _prevTail[i] = _tail[i];
            _tail[i] = tail;
            World[i] = World[i] * Matrix4x4.CreateTranslation(-head) * Matrix4x4.CreateFromQuaternion(q) * Matrix4x4.CreateTranslation(head);
        }
    }

    private Vector3 Collide(Vector3 p, float radius, List<Collider> set, float scale = 1f)
    {
        foreach (var c in set)
        {
            var a = Vector3.Transform(c.Pos, World[c.Joint]);
            Vector3 closest; float r;
            if (c.Sphere) { closest = a; r = c.R0; }
            else
            {
                var b = Vector3.Transform(c.PairPos, World[c.Pair]);
                var ab = b - a;
                float t = ab.LengthSquared() > 1e-10f ? Math.Clamp(Vector3.Dot(p - a, ab) / ab.LengthSquared(), 0f, 1f) : 0f;
                closest = a + ab * t;
                r = c.R0 + (c.R1 - c.R0) * t;
            }
            var d = p - closest;
            float dist = d.Length(), min = r * scale + radius;
            if (dist < min && dist > 1e-6f) p = closest + d * (min / dist);
        }
        return p;
    }

    private static Quaternion FromTo(Vector3 a, Vector3 b)
    {
        float la = a.Length(), lb = b.Length();
        if (la < 1e-6f || lb < 1e-6f) return Quaternion.Identity;
        a /= la; b /= lb;
        float d = Vector3.Dot(a, b);
        if (d > 0.999999f) return Quaternion.Identity;
        if (d < -0.9999f)
        {
            var axis = Vector3.Cross(a, Vector3.UnitX);
            if (axis.LengthSquared() < 1e-6f) axis = Vector3.Cross(a, Vector3.UnitY);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.PI);
        }
        var c = Vector3.Cross(a, b);
        return Quaternion.Normalize(new Quaternion(c, 1f + d));
    }

    /// <summary>How many of the clip's tracks land on a bone of this skeleton.</summary>
    public int Matches(MotionClip clip) => clip.Bones.Count(b => _byHash.ContainsKey(b.BoneHash));
}
