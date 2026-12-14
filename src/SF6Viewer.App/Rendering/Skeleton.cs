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
    private static readonly Regex LooseCloth = new(@"skirt|coat|cape|mantle|dress|frill|robe|apron|sode|flare|ribbon|tail|scarf|hakama|kimono|jacket|tare|suso",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // Body bones cloth particles can follow: (bone, the bone its segment runs to)
    // C_Hip includes the lateral pelvic bridges to L/R_Thigh so waistbands and hip belts follow the pelvis instead of a swinging thigh.
    private static readonly (string from, string[] to)[] BodySegments =
    [
        ("C_Hip", ["C_Spine1", "C_Spine"]), ("C_Hip", ["L_Thigh"]), ("C_Hip", ["R_Thigh"]),
        ("C_Spine1", ["C_Spine2"]), ("C_Spine2", ["C_Chest"]), ("C_Chest", ["C_Neck", "C_Neck1"]),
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
    // Connected PBD cloth sheets for flowing garments: top-to-bottom particles, vertical parent links, lateral sheet links
    private sealed record ClothSheet(int[] Order, bool[] Pinned, (int child, int parent, float len)[] UpLinks, (int a, int b, float len)[] SideLinks);
    private readonly List<ClothSheet> _clothSheets = [];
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
        var clothGroups = new List<(List<int> members, int anchor, bool loose)>();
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
                clothGroups.Add((members, anchor, LooseCloth.IsMatch(label) || (mainMat is not null && LooseCloth.IsMatch(mainMat))));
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

    private enum BodyRegion { Torso, LeftArm, RightArm, LeftLeg, RightLeg }

    private static BodyRegion SegmentRegion(string name) => name switch
    {
        "L_Shoulder" or "L_UpperArm" or "L_ForeArm" or "L_Forearm" or "L_Hand" => BodyRegion.LeftArm,
        "R_Shoulder" or "R_UpperArm" or "R_ForeArm" or "R_Forearm" or "R_Hand" => BodyRegion.RightArm,
        "L_Thigh" or "L_Knee" or "L_Foot" => BodyRegion.LeftLeg,
        "R_Thigh" or "R_Knee" or "R_Foot" => BodyRegion.RightLeg,
        _ => BodyRegion.Torso,
    };

    private BodyRegion BoneRegion(int bone)
    {
        bool Under(params string[] roots) => roots.Any(r => _byName.TryGetValue(r, out int rb) && IsAncestor(rb, bone));
        if (Under("L_Shoulder", "L_UpperArm")) return BodyRegion.LeftArm;
        if (Under("R_Shoulder", "R_UpperArm")) return BodyRegion.RightArm;
        if (Under("L_Thigh")) return BodyRegion.LeftLeg;
        if (Under("R_Thigh")) return BodyRegion.RightLeg;
        return BodyRegion.Torso;
    }

    private void SetupClothDrivers(List<(List<int> members, int anchor, bool loose)> clothGroups, Matrix4x4[] bindWorld)
    {
        int n = _names.Count;
        _drv = new (int, float, Vector3)[]?[n];
        _drvOffset = new Matrix4x4[n];
        _drvMain = Enumerable.Repeat(-1, n).ToArray();
        _cloth = new bool[n];
        _clothPull = new float[n]; _clothDev = new float[n]; _clothGrav = new float[n];
        _clear = new (int, int, float)[]?[n];
        _clothSheets.Clear();
        if (clothGroups.Count == 0) return;

        // Measure actual leg capsules (excluding all cloth particles) so leg clearance protects close-fitting garments on
        // thick/wide-hipped mods without turning a thigh into a 25 cm force field inside a wide bell skirt.
        var allCloth = clothGroups.SelectMany(g => g.members).ToHashSet();
        var legCaps = LimbCapsules(bindWorld, allCloth, [("L_Thigh", "L_Knee"), ("L_Knee", "L_Foot"), ("R_Thigh", "R_Knee"), ("R_Knee", "R_Foot")]);
        var legs = new List<(int a, int b, float r0, float r1)>();
        foreach (var (la, lb) in new[] { ("L_Thigh", "L_Knee"), ("L_Knee", "L_Foot"), ("R_Thigh", "R_Knee"), ("R_Knee", "R_Foot") })
            if (_byName.TryGetValue(la, out int ja) && _byName.TryGetValue(lb, out int jb))
            {
                var cap = legCaps.FirstOrDefault(c => c.Joint == ja && c.Pair == jb);
                float r0 = cap.R0 > 0 ? cap.R0 : 0.08f, r1 = cap.R1 > 0 ? cap.R1 : r0 * 0.85f;
                legs.Add((ja, jb, r0, r1));
            }

        var segs = new List<(int bone, Vector3 a, Vector3 b, BodyRegion region, bool isThigh)>();
        foreach (var (from, to) in BodySegments)
        {
            if (!_byName.TryGetValue(from, out int fb)) continue;
            var a = bindWorld[fb].Translation;
            var b = a;
            foreach (var t in to) if (_byName.TryGetValue(t, out int tb)) { b = bindWorld[tb].Translation; break; }
            segs.Add((fb, a, b, SegmentRegion(from), from is "L_Thigh" or "R_Thigh"));
        }
        if (segs.Count == 0) return;

        var armSegs = segs.Where(s => s.region is BodyRegion.LeftArm or BodyRegion.RightArm).ToList();
        var armBones = armSegs.Select(s => s.bone).ToHashSet();
        foreach (var nm in new[] { "L_Shoulder", "R_Shoulder", "L_Hand", "R_Hand" })
            if (_byName.TryGetValue(nm, out int ab)) armBones.Add(ab);
        var legSegs = segs.Where(s => s.region is BodyRegion.LeftLeg or BodyRegion.RightLeg).ToList();
        var legBones = legSegs.Select(s => s.bone).ToHashSet();
        foreach (var nm in new[] { "L_Foot", "R_Foot" })
            if (_byName.TryGetValue(nm, out int lb)) legBones.Add(lb);
        var torsoXZ = _byName.TryGetValue("C_Hip", out int hipIdx)
            ? new Vector2(bindWorld[hipIdx].Translation.X, bindWorld[hipIdx].Translation.Z)
            : Vector2.Zero;

        foreach (var (members, anchor, loose) in clothGroups)
        {
            // Never trust the Havok cloth root's skeleton parent to classify body regions: in RE Engine a single cloth
            // root parented to L_ForeArm or R_Thigh routinely contains both sleeves + skirt or a full-waist jacket.
            // Classify each particle individually by its own bind-pose proximity / shared skinning to the arms.
            var isArm = new Dictionary<int, bool>(members.Count);
            foreach (int m in members)
            {
                var x = bindWorld[m].Translation;
                float minArmD = armSegs.Count > 0 ? armSegs.Min(s => DistToSegment(x, s.a, s.b)) : float.MaxValue;
                bool mSharesArm = _sharedSkin.Any(kv => kv.Value > 0.05f && kv.Key.Item1 == m && armBones.Contains(kv.Key.Item2));
                isArm[m] = minArmD <= 0.16f || mSharesArm;
            }

            // Build connected cloth-sheet constraints only on non-arm torso/hip particles (never sleeves or shoulder capes).
            var nonArm = members.Where(m => !isArm[m]).ToList();
            float topY = members.Max(m => bindWorld[m].Translation.Y);
            float nonArmTopY = nonArm.Count > 0 ? nonArm.Max(m => bindWorld[m].Translation.Y) : topY;
            float nonArmMinY = nonArm.Count > 0 ? nonArm.Min(m => bindWorld[m].Translation.Y) : topY;
            float nonArmSpanY = nonArmTopY - nonArmMinY;
            float nonArmSpanXZ = 0f;
            if (nonArm.Count >= 2)
            {
                float minX = nonArm.Min(m => bindWorld[m].Translation.X), maxX = nonArm.Max(m => bindWorld[m].Translation.X);
                float minZ = nonArm.Min(m => bindWorld[m].Translation.Z), maxZ = nonArm.Max(m => bindWorld[m].Translation.Z);
                nonArmSpanXZ = MathF.Sqrt((maxX - minX) * (maxX - minX) + (maxZ - minZ) * (maxZ - minZ));
            }

            // Vertical flowing sheet (long coats, dresses, loincloths, skirts >= 22 cm tall)
            bool isVertSheet = nonArm.Count >= 6 && nonArmSpanY >= 0.22f;
            // Small loose horizontal ribbon strand (e.g. back bow tails sticking horizontally out in bind pose)
            bool isRibbonStrand = !isVertSheet && loose && nonArm.Count is >= 2 and <= 6 && nonArmSpanY < 0.12f && nonArmSpanXZ >= 0.10f;
            bool hasSheet = isVertSheet || isRibbonStrand;

            var upMap = new Dictionary<int, (int parent, float len)>();
            var radialTail = new HashSet<int>();
            var sideLinks = new List<(int a, int b, float len)>();
            int[] sheetOrder = [];
            float RadXZ(int b) => (new Vector2(bindWorld[b].Translation.X, bindWorld[b].Translation.Z) - torsoXZ).Length();
            bool IsUpAncestor(int anc, int node)
            {
                int cur = node, guard = 0;
                while (upMap.TryGetValue(cur, out var up) && guard++ < 256)
                {
                    if (up.parent == anc) return true;
                    cur = up.parent;
                }
                return false;
            }
            if (isVertSheet)
            {
                sheetOrder = [.. nonArm.OrderByDescending(m => bindWorld[m].Translation.Y)];
                // Pass 1: each particle hangs from the nearest steeply-higher particle (dy/d >= 0.45 so sloped waistbands stay pinned)
                foreach (int m in sheetOrder)
                {
                    var pm = bindWorld[m].Translation;
                    int bestU = -1; float bestScore = float.MaxValue; float bestDist = 0f;
                    foreach (int u in sheetOrder)
                    {
                        if (u == m) continue;
                        var pu = bindWorld[u].Translation;
                        float dy = pu.Y - pm.Y;
                        if (dy < 0.02f) continue;
                        float d = Vector3.Distance(pm, pu);
                        if (d > 0.28f || dy / d < 0.45f) continue;
                        float horiz = MathF.Sqrt(MathF.Max(0f, d * d - dy * dy));
                        float score = d + horiz * 0.35f;
                        if (score < bestScore) { bestScore = score; bestU = u; bestDist = d; }
                    }
                    if (bestU >= 0) upMap[m] = (bestU, bestDist);
                }
                // Pass 2: horizontally-extending free cloth tails (e.g. Elena's scarf tails modeled straight back at neck height)
                // have no steeply-higher neighbor, so link outward-protruding particles radially back toward the torso core.
                // Tangential waistbands have dr/d ≈ 0 and stay pinned.
                foreach (int m in sheetOrder.Where(m => !upMap.ContainsKey(m)).OrderBy(RadXZ))
                {
                    float rm = RadXZ(m);
                    if (rm <= 0.12f) continue;
                    var pm = bindWorld[m].Translation;
                    int bestU = -1; float bestScore = float.MaxValue; float bestDist = 0f;
                    foreach (int u in sheetOrder)
                    {
                        if (u == m) continue;
                        float ru = RadXZ(u);
                        float dr = rm - ru;
                        if (dr < 0.02f) continue;
                        var pu = bindWorld[u].Translation;
                        if (MathF.Abs(pu.Y - pm.Y) >= 0.10f) continue;
                        float d = Vector3.Distance(pm, pu);
                        if (d > 0.18f || dr / d < 0.45f) continue;
                        if (IsUpAncestor(m, u)) continue;
                        float score = d - dr * 0.25f;
                        if (score < bestScore) { bestScore = score; bestU = u; bestDist = d; }
                    }
                    if (bestU >= 0) { upMap[m] = (bestU, bestDist); radialTail.Add(m); }
                }
                // Topologically sort sheetOrder (parents before children in upMap) for clean PBD propagation
                var topo = new List<int>(sheetOrder.Length);
                var vis = new HashSet<int>();
                void VisitUp(int m)
                {
                    if (!vis.Add(m)) return;
                    if (upMap.TryGetValue(m, out var up)) VisitUp(up.parent);
                    topo.Add(m);
                }
                foreach (int m in sheetOrder) VisitUp(m);
                sheetOrder = [.. topo];
                foreach (int m in sheetOrder)
                    if (upMap.TryGetValue(m, out var up) && radialTail.Contains(up.parent))
                        radialTail.Add(m);

                var sideSeen = new HashSet<(int, int)>();
                foreach (int m in sheetOrder)
                {
                    var pm = bindWorld[m].Translation;
                    var rm = new Vector2(pm.X, pm.Z) - torsoXZ;
                    float rml = rm.Length();
                    var neighbors = sheetOrder
                        .Where(s =>
                        {
                            if (s == m) return false;
                            var ps = bindWorld[s].Translation;
                            if (MathF.Abs(ps.Y - pm.Y) >= 0.045f) return false;
                            var rs = new Vector2(ps.X, ps.Z) - torsoXZ;
                            float rsl = rs.Length();
                            if (rml > 0.03f && rsl > 0.03f && Vector2.Dot(rm, rs) / (rml * rsl) < 0.5f) return false;
                            return true;
                        })
                        .Select(s => (s, d: Vector3.Distance(pm, bindWorld[s].Translation)))
                        .Where(t => t.d > 0.01f && t.d < 0.14f)
                        .OrderBy(t => t.d).Take(2);
                    foreach (var (s, d) in neighbors)
                    {
                        var key = m < s ? (m, s) : (s, m);
                        if (sideSeen.Add(key)) sideLinks.Add((key.Item1, key.Item2, d));
                    }
                }
            }
            else if (isRibbonStrand)
            {
                // Chain outward from the particle closest to the torso axis so horizontal bind ribbons droop under gravity
                sheetOrder = [.. nonArm.OrderBy(m => (new Vector2(bindWorld[m].Translation.X, bindWorld[m].Translation.Z) - torsoXZ).LengthSquared())];
                for (int idx = 1; idx < sheetOrder.Length; idx++)
                {
                    int m = sheetOrder[idx];
                    var pm = bindWorld[m].Translation;
                    int bestU = sheetOrder[0]; float bestD = Vector3.Distance(pm, bindWorld[bestU].Translation);
                    for (int j = 1; j < idx; j++)
                    {
                        float d = Vector3.Distance(pm, bindWorld[sheetOrder[j]].Translation);
                        if (d < bestD) { bestD = d; bestU = sheetOrder[j]; }
                    }
                    if (bestD > 1e-4f) upMap[m] = (bestU, bestD);
                }
            }
            var sheetSet = sheetOrder.ToHashSet();
            // Cumulative arc distance along upMap from the pinned root (handles both vertical drop and horizontal scarf tails)
            var chainDist = new Dictionary<int, float>(sheetOrder.Length);
            foreach (int m in sheetOrder)
                chainDist[m] = upMap.TryGetValue(m, out var up) ? chainDist.GetValueOrDefault(up.parent) + up.len : 0f;

            // Wide loose skirts/coats/cloaks sit well outside the legs in bind pose: keep the whole group driven by torso/hip
            // (and let leg capsules push it out via collision) instead of gluing the back of a bell skirt to the thighs.
            bool skipLegDriversGroup = false;
            if (loose && nonArm.Count >= 3 && legSegs.Count > 0)
            {
                var legDists = nonArm.Select(m => legSegs.Min(sg => DistToSegment(bindWorld[m].Translation, sg.a, sg.b))).OrderBy(d => d).ToList();
                bool anyLegSkin = nonArm.Any(m => _sharedSkin.Any(kv => kv.Value > 0.1f && kv.Key.Item1 == m && legBones.Contains(kv.Key.Item2)));
                skipLegDriversGroup = !anyLegSkin && legDists[legDists.Count / 2] > 0.17f;
            }

            foreach (int m in members)
            {
                var x = bindWorld[m].Translation;
                bool armP = isArm[m];
                bool mSharesLeg = !armP && _sharedSkin.Any(kv => kv.Value > 0.1f && kv.Key.Item1 == m && legBones.Contains(kv.Key.Item2));
                var validSegs = segs.Where(sg =>
                {
                    if (armP)
                        return sg.region is BodyRegion.LeftArm or BodyRegion.RightArm || _names[sg.bone] is "C_Chest" or "C_Spine2" or "C_Neck";
                    // Non-arm cloth: never grab A-pose forearms, and skip thigh/leg drivers for waist/torso particles above the
                    // thigh socket or for wide skirts/cloaks that sit well outside the legs (they hang from C_Hip and collide with legs).
                    if (sg.region is BodyRegion.LeftArm or BodyRegion.RightArm) return false;
                    if (sg.region is BodyRegion.LeftLeg or BodyRegion.RightLeg)
                    {
                        if (skipLegDriversGroup) return false;
                        var ab = sg.b - sg.a;
                        float lenSq = ab.LengthSquared();
                        if (lenSq >= 1e-10f && Vector3.Dot(x - sg.a, ab) / lenSq < -0.02f) return false;
                        if (!mSharesLeg && DistToSegment(x, sg.a, sg.b) > 0.17f) return false;
                    }
                    return true;
                }).ToList();
                if (validSegs.Count == 0) validSegs = segs;

                var near = validSegs.Select(sg => (sg.bone, d: DistToSegment(x, sg.a, sg.b), joint: sg.a))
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
                float drop = MathF.Max(0f, (armP ? topY : nonArmTopY) - x.Y);
                float reach = MathF.Max(0.05f, near[0].d * 0.55f + drop * 0.65f);
                _cloth[m] = true;
                var clear = new List<(int, int, float)>();
                if (!armP)
                    foreach (var (ja, jb, r0, r1) in legs)
                    {
                        var pa = bindWorld[ja].Translation; var ab = bindWorld[jb].Translation - pa;
                        float lenSq = ab.LengthSquared();
                        if (lenSq < 1e-10f) continue;
                        float tRaw = Vector3.Dot(x - pa, ab) / lenSq;
                        if (tRaw < 0f || tRaw > 1.15f) continue;
                        float tc = Math.Clamp(tRaw, 0f, 1f);
                        float d0 = Vector3.Distance(x, pa + ab * tc);
                        float limbR = r0 + (r1 - r0) * tc;
                        if (d0 < 0.28f)
                        {
                            float clearR = MathF.Min(d0, limbR + 0.015f);
                            if (clearR > 0.02f) clear.Add((ja, jb, clearR));
                        }
                    }
                if (clear.Count > 0) _clear[m] = [.. clear];
                if (sheetSet.Contains(m))
                {
                    if (!upMap.ContainsKey(m))
                    {
                        // Top / root pinned edge of a flowing cloth sheet or ribbon strand
                        _clothPull[m] = 0.45f; _clothDev[m] = 0.02f; _clothGrav[m] = 0.15f;
                    }
                    else if (isRibbonStrand)
                    {
                        _clothPull[m] = 0.01f; _clothDev[m] = 0.35f; _clothGrav[m] = 0.85f;
                    }
                    else if (radialTail.Contains(m))
                    {
                        // Horizontally-modeled free tail (scarf/cape): near-zero spring pull toward its artificial
                        // sticking-out bind pose so gravity can drape it naturally without fighting the bind pose.
                        float reachDist = MathF.Max(drop, chainDist.GetValueOrDefault(m));
                        _clothPull[m] = 0.001f;
                        _clothDev[m] = MathF.Max(0.20f, reachDist * 2.0f);
                        _clothGrav[m] = 1.0f;
                    }
                    else
                    {
                        float reachDist = MathF.Max(drop, chainDist.GetValueOrDefault(m));
                        _clothPull[m] = Math.Clamp(0.008f / (0.06f + reachDist * 1.2f), 0.006f, 0.10f);
                        _clothDev[m] = MathF.Max(0.15f, reachDist * 1.55f);
                        _clothGrav[m] = nonArmSpanY >= 0.35f || reachDist >= 0.30f ? 0.9f : 0.55f;
                    }
                }
                else if (loose) { _clothPull[m] = Math.Clamp(0.006f / reach, 0.02f, 0.14f); _clothDev[m] = MathF.Min(0.3f * reach, 0.15f); _clothGrav[m] = 0.5f; }
                else { _clothPull[m] = 0.35f; _clothDev[m] = 0.012f; _clothGrav[m] = 0.2f; }
            }

            if (hasSheet && upMap.Count > 0)
            {
                var pinned = new bool[n];
                foreach (int m in sheetOrder) if (!upMap.ContainsKey(m)) pinned[m] = true;
                var ups = sheetOrder.Where(upMap.ContainsKey).Select(m => (m, upMap[m].parent, upMap[m].len)).ToArray();
                _clothSheets.Add(new ClothSheet(sheetOrder, pinned, ups, [.. sideLinks]));
            }
        }
    }

    /// <summary>
    /// Capsules along limb bones, as thick as this mesh is there: upper and lower half surface radii from the skinned
    /// vertices of that limb segment (excluding other limbs, hanging chains, and simulated cloth/hair).
    /// </summary>
    private List<Collider> LimbCapsules(Matrix4x4[] bindWorld, HashSet<int> exclude, (string a, string b)[] segments)
    {
        var list = new List<Collider>();
        foreach (var (a, b) in segments)
        {
            if (!_byName.TryGetValue(a, out int ja) || !_byName.TryGetValue(b, out int jb)) continue;
            var pa = bindWorld[ja].Translation; var pb = bindWorld[jb].Translation;
            var ab = pb - pa;
            float lenSq = MathF.Max(ab.LengthSquared(), 1e-10f);
            var hi = new List<float>(); var lo = new List<float>();
            void Collect(bool ownOnly, float maxD)
            {
                hi.Clear(); lo.Clear();
                foreach (var (bone, samples) in _boneSamples)
                {
                    if (exclude.Contains(bone)) continue;
                    if (ownOnly && !(bone == ja || (IsAncestor(ja, bone) && !IsAncestor(jb, bone)))) continue;
                    foreach (var x in samples)
                    {
                        float t = Vector3.Dot(x - pa, ab) / lenSq;
                        if (t < 0.08f || t > 0.92f) continue;
                        float d = Vector3.Distance(x, pa + ab * t);
                        if (d >= maxD) continue;
                        (t < 0.5f ? hi : lo).Add(d);
                    }
                }
            }
            Collect(ownOnly: true, maxD: 0.22f);
            float pct = 0.65f;
            if (hi.Count + lo.Count < 20) { Collect(ownOnly: false, maxD: 0.16f); pct = 0.35f; }
            if (hi.Count + lo.Count < 20) continue;
            hi.Sort(); lo.Sort();
            float r0 = hi.Count >= 10 ? hi[(int)(hi.Count * pct)] : lo[(int)(lo.Count * pct)];
            float r1 = lo.Count >= 10 ? lo[(int)(lo.Count * pct)] : r0 * 0.85f;
            list.Add(new Collider(ja, jb, Vector3.Zero, Vector3.Zero, r0, r1, false));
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

    // ------------------------------------------------------------------ joint drivers
    // The game moves the helper joints (..._HJ: knee caps, elbows, wrists, muscles) from the turn of the joint they sit at
    // (the part's .jcns files), so the skin keeps its volume when a joint bends; the motions don't animate them.

    private (int target, SF6Viewer.Formats.Motion.DriverOutput output, int axis, (int src, SF6Viewer.Formats.Motion.DriverInput input)[] inputs)[] _drivers = [];
    private float[] _driverValues = [], _driverRest = [];
    /// <summary>Tests: SF6_NODRIVERS=1 leaves the helper joints where the motion puts them (as before drivers were read)</summary>
    private static readonly bool NoDrivers = Environment.GetEnvironmentVariable("SF6_NODRIVERS") is not null;
    public int DriverCount => _drivers.Length;
    private static readonly bool DriverLog = Environment.GetEnvironmentVariable("SF6_DRVLOG") is not null;
    private bool _driverLogged;

    /// <summary>The costume's joint drivers; the ones for bones this skeleton doesn't have are left out.</summary>
    public void SetDrivers(IEnumerable<SF6Viewer.Formats.Motion.JointDriver> drivers)
    {
        var list = new List<(int, SF6Viewer.Formats.Motion.DriverOutput, int, (int, SF6Viewer.Formats.Motion.DriverInput)[])>();
        var seen = new HashSet<string>();
        foreach (var d in drivers)
        {
            int t = _names.IndexOf(d.Target);
            if (t < 0) continue;
            var ins = d.Inputs.Select(i => (_names.IndexOf(i.Source), i)).Where(x => x.Item1 >= 0).ToArray();
            if (ins.Length == 0) continue;
            // Parts can list the same driver file: each driver counts once
            string key = $"{d.Target}|{d.Output}|{d.Axis}|" + string.Join(";", d.Inputs.Select(i => $"{i.Source},{i.Axis},{string.Join(",", i.In)},{string.Join(",", i.Out)}"));
            if (seen.Add(key)) list.Add((t, d.Output, d.Axis, ins));
        }
        _drivers = [.. list];
        _driverValues = new float[_drivers.Length];
        // The drivers give the bone's own value (Ryu's trapezius sits 9 cm out at rest), so the change from the value at
        // rest is what's added to the pose
        _driverRest = [.. _drivers.Select(d => d.inputs.Sum(x => x.input.Evaluate(0)))];
    }

    private static Vector3 AxisVector(int axis) => axis switch { 0 => Vector3.UnitX, 1 => Vector3.UnitY, _ => Vector3.UnitZ };

    /// <summary>Turn of <paramref name="q"/> about one axis, in degrees (-180..180): the twist part of the rotation</summary>
    private static float TwistDegrees(Quaternion q, int axis)
    {
        if (q.W < 0) q = -q;
        var a = AxisVector(axis);
        float deg = 2 * MathF.Atan2(Vector3.Dot(new Vector3(q.X, q.Y, q.Z), a), q.W) * 180f / MathF.PI;
        return deg > 180 ? deg - 360 : deg < -180 ? deg + 360 : deg;
    }

    private void ApplyDrivers((Vector3 s, Quaternion r, Vector3 t)[] locals)
    {
        if (_drivers.Length == 0 || NoDrivers) return;
        // All values first, from the posed joints, then the helper joints are changed
        for (int k = 0; k < _drivers.Length; k++)
        {
            float v = 0;
            foreach (var (src, input) in _drivers[k].inputs)
                v += input.Evaluate(TwistDegrees(Quaternion.Inverse(_bindParts[src].r) * locals[src].r, input.Axis));
            _driverValues[k] = v;
            if (DriverLog && !_driverLogged)
                Console.WriteLine($"drv {_names[_drivers[k].target]} {_drivers[k].output} axis{_drivers[k].axis} = {v:0.##}  <- " + string.Join(", ", _drivers[k].inputs.Select(x => $"{_names[x.src]}.{"XYZ"[x.input.Axis]} {TwistDegrees(Quaternion.Inverse(_bindParts[x.src].r) * locals[x.src].r, x.input.Axis):0}")));
        }
        _driverLogged |= DriverLog;
        for (int k = 0; k < _drivers.Length; k++)
        {
            var (target, output, axis, _) = _drivers[k];
            float v = _driverValues[k], v0 = _driverRest[k];
            if (MathF.Abs(v - v0) < 1e-5f) continue;
            var (s, r, t) = locals[target];
            switch (output)
            {
                case SF6Viewer.Formats.Motion.DriverOutput.Rotation:
                    r = Quaternion.Normalize(r * Quaternion.CreateFromAxisAngle(AxisVector(axis), (v - v0) * MathF.PI / 180f));
                    break;
                case SF6Viewer.Formats.Motion.DriverOutput.Translation:
                    t += AxisVector(axis) * ((v - v0) * 0.01f);   // centimeters
                    break;
                case SF6Viewer.Formats.Motion.DriverOutput.Scale:
                    if (v > 0.01f && v0 > 0.01f) s *= Vector3.One + AxisVector(axis) * (v / v0 - 1);
                    break;
            }
            locals[target] = (s, r, t);
        }
    }
    private static readonly string? PrintRot = Environment.GetEnvironmentVariable("SF6_PRINTROT");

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
        ApplyDrivers(locals);
        if (PrintRot is { } prx)
            for (int i = 0; i < locals.Length; i++)
                if (System.Text.RegularExpressions.Regex.IsMatch(_names[i], prx))
                {
                    var q = locals[i].r; var b = _bindParts[i].r;
                    static string E(Quaternion q)
                    {
                        // angle about each axis of a pure single-axis part (twist decomposition)
                        float ax(Vector3 a) { var p = Vector3.Dot(new Vector3(q.X, q.Y, q.Z), a); return 2 * MathF.Atan2(p, q.W) * 180 / MathF.PI; }
                        return $"x{ax(Vector3.UnitX):0} y{ax(Vector3.UnitY):0} z{ax(Vector3.UnitZ):0}";
                    }
                    Console.WriteLine($"rot {_names[i]} f{frame:0}: local {E(q)}  vs bind {E(Quaternion.Inverse(b) * q)}  bind {E(b)}");
                }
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

    /// <summary>This skeleton's hip (C_Hip) height in its bind pose, local to its parent; 0 without one</summary>
    public float BindHipHeight => HipIndex >= 0 ? _bindParts[HipIndex].t.Y : 0;
    private int HipIndex => _hip ??= _names.IndexOf("C_Hip");
    private int? _hip;

    private (Vector3 s, Quaternion r, Vector3 t)[] Sample(MotionClip clip, float frame, bool inPlace)
    {
        var locals = _bindParts.ToArray();
        bool guest = clip.RetargetScale > 0;   // another fighter's clip: rotations only, see MotionClip.RetargetScale
        foreach (var anim in clip.Bones)
        {
            if (!_byHash.TryGetValue(anim.BoneHash, out int i)) continue;
            var (s, r, t) = locals[i];
            if (anim.SamplePosition(frame) is { } p)
            {
                if (!guest) t = p;
                else if (_parents[i] < 0 || i == HipIndex) t = p * clip.RetargetScale;
            }
            if (anim.SampleRotation(frame) is { } q) r = q;
            if (!guest && anim.SampleScale(frame) is { } sc) s = sc;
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
    private Vector3[] _gravity = [], _jigGravity = []; // m/s², already multiplied by the node's gravity coefficient
    private int[] _colSet = [];             // index into _colliders sets (-1: no collision)
    private readonly List<List<Collider>> _colliders = [];
    private Vector3[] _tail = [], _prevTail = [], _jig = [], _prevJig = [], _prevTarget = [];
    private int _havokNearHeadSet = -1;     // the same without the arm and leg capsules, for particles on the head
    private bool[] _havokNearHead = [];      // Havok particle that sits on the head (scalp, bun, top of a ponytail)
    private int _havokColSet = -1;          // body colliders used by Havok particles (the largest chain collision set)
    private float[]?[] _havokColCap = [];   // per near-head Havok particle: bind-pose clearance cap per collider (prevents frame-1 kicks)
    private bool[] _havokSheetMember = [];  // Havok particle belonging to a 2D hair sheet/curtain (thin surface vs 1D centerline ponytail)
    private readonly List<ClothSheet> _havokSheets = [];   // lateral cohesion links for 2D Havok hair curtains / multi-strand tails
    private const float HavokNearHeadColRadius = 0.012f;
    private const float HavokSheetColRadius = 0.014f;
    private const float HavokColRadius = 0.028f;
    private const float HavokMaxAngle = 60f * MathF.PI / 180f;
    private static readonly Regex HeadAnchorName = new(@"^(C_)?Head($|_HJ)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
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
        _jigGravity = new Vector3[n];
        _colSet = Enumerable.Repeat(-1, n).ToArray();
        _colliders.Clear();
        _havokSheets.Clear();
        _havokColCap = new float[]?[n];
        _havokSheetMember = new bool[n];
        var simulated = new bool[n];

        // Havok hair particles → strands grown outward from the anchor along the root→tip flow (never sideways across
        // columns of a 2D hair curtain). Scalp roots directly on C_Head stay pinned to the skull so the hairline cannot
        // slide over the crown onto the face; multi-column curtains also get soft lateral cohesion links.
        foreach (var (_, anchor, members, swings) in _havokGroups)
        {
            if (!swings || members.Count == 0) continue;   // hats and other rigid props stay attached
            var anchorPos = bindWorld[anchor].Translation;
            var distAnchor = new Dictionary<int, float>(members.Count);
            foreach (int m in members) distAnchor[m] = Vector3.Distance(bindWorld[m].Translation, anchorPos);
            var ordered = members.OrderBy(m => distAnchor[m]).ToList();
            float minDa = distAnchor[ordered[0]];
            bool headAnchor = HeadAnchorName.IsMatch(_names[anchor]);

            var placedMembers = new List<int>(ordered.Count);
            var pinned = new bool[n];
            var upLinks = new List<(int child, int parent, float len)>();
            foreach (int m in ordered)
            {
                var pm = bindWorld[m].Translation;
                float dm = distAnchor[m];
                // Prefer a parent genuinely closer to the anchor along the strand flow (rejects same-row sideways neighbors)
                int best = -1; float bestScore = float.MaxValue; float bestDist = 0f;
                foreach (int p in placedMembers)
                {
                    float dr = dm - distAnchor[p];
                    if (dr < 0.025f) continue;
                    float d = Vector3.Distance(pm, bindWorld[p].Translation);
                    if (d > 0.25f || dr / d < 0.55f) continue;
                    float score = d - dr * 0.25f;
                    if (score < bestScore) { bestScore = score; best = p; bestDist = d; }
                }
                // Fallback for a mid-strand particle whose curve bends back slightly (never re-anchor a distant tip to the skull)
                if (best < 0 && dm > minDa + 0.08f && placedMembers.Count > 0)
                {
                    foreach (int p in placedMembers)
                    {
                        float dr = dm - distAnchor[p];
                        if (dr < 0.005f) continue;
                        float d = Vector3.Distance(pm, bindWorld[p].Translation);
                        if (d < bestScore) { bestScore = d; best = p; bestDist = d; }
                    }
                }
                if (best >= 0)
                {
                    _effParent[m] = best;
                    _havok[m] = true;
                    _restLen[m] = bestDist;
                    simulated[m] = true;
                    upLinks.Add((m, best, bestDist));
                }
                else
                {
                    // True strand root attached to the anchor: pin to the skull when anchored on C_Head (or zero-length tie root)
                    _effParent[m] = anchor;
                    if (headAnchor || dm < 0.015f)
                    {
                        pinned[m] = true;
                    }
                    else
                    {
                        _havok[m] = true;
                        _restLen[m] = dm;
                        simulated[m] = true;
                    }
                }
                placedMembers.Add(m);
            }

            // Soft lateral links between adjacent columns at the same depth from the anchor (keeps 2D hair sheets cohesive)
            var sideLinks = new List<(int a, int b, float len)>();
            var sideSeen = new HashSet<(int, int)>();
            foreach (int a in placedMembers)
            {
                if (pinned[a]) continue;
                var pa = bindWorld[a].Translation;
                float da = distAnchor[a];
                var neighbors = placedMembers
                    .Where(b => b != a && !pinned[b] && _effParent[a] != b && _effParent[b] != a
                                && MathF.Abs(distAnchor[b] - da) < 0.035f)
                    .Select(b => (b, d: Vector3.Distance(pa, bindWorld[b].Translation)))
                    .Where(t => t.d > 0.01f && t.d < 0.11f)
                    .OrderBy(t => t.d).Take(2);
                foreach (var (b, d) in neighbors)
                {
                    var key = a < b ? (a, b) : (b, a);
                    if (sideSeen.Add(key)) sideLinks.Add((key.Item1, key.Item2, d));
                }
            }
            if (sideLinks.Count > 0)
            {
                var sheetOrder = placedMembers.Where(m => _havok[m]).ToArray();
                if (sheetOrder.Length > 0)
                {
                    foreach (int m in sheetOrder) _havokSheetMember[m] = true;
                    _havokSheets.Add(new ClothSheet(sheetOrder, pinned, [.. upLinks], [.. sideLinks]));
                }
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
                // If a body collider set omits the neck/skull (e.g. Cammy C2's chain only has chest/arm/leg shapes),
                // add a slim neck-to-head capsule and skull sphere so long hair can't phase through the throat/head.
                if (set.Count > 0 && _byName.TryGetValue("C_Head", out int chHead) && _byName.TryGetValue("C_Neck", out int chNeck)
                    && !set.Any(c => c.Joint == chHead || c.Pair == chHead)
                    && set.Any(c => c.Joint == chNeck || c.Pair == chNeck || (_byName.TryGetValue("C_Chest", out int cc) && (c.Joint == cc || c.Pair == cc))))
                {
                    set.Add(new Collider(chNeck, chHead, Vector3.Zero, Vector3.Zero, 0.055f, 0.055f, false));
                    set.Add(new Collider(chHead, chHead, new Vector3(0f, 0.07f, 0.01f), Vector3.Zero, 0.068f, 0.068f, true));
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
                            // Jiggle: the bone itself wobbles inside a small range around its animated position.
                            // On a small-angle 2-node jiggle bone (bust, thigh, hip: limit <= 25 deg), it swings gently with jiggle gravity.
                            // On longer chains (> 2 nodes) or wide-swinging accessories (limit > 25 deg) whose root has a small
                            // positional jiggle, the segment still swings as a normal chain with full gravity, spring, and collision.
                            simulated[b] = true;
                            _jiggleRange[b] = MathF.Max(jg.Range.X, MathF.Max(jg.Range.Y, jg.Range.Z));
                            _jigGravity[b] = grav * jg.GravityCoef;
                            _damp[b] = Math.Clamp(st?.Damping ?? 0.1f, 0.02f, 0.9f);
                            _jigSpring[b] = MathF.Max(st?.SpringForce ?? 0, 0.15f);
                            if (k == bones.Count - 1) continue;
                            var segGrav = grav * g.Nodes[k + 1].GravityCoef;
                            if (bones.Count <= 2 && (node.AngleLimitRad <= 25f * MathF.PI / 180f || segGrav.Length() < 4f))
                            {
                                _gravity[b] = _jigGravity[b];
                                _tailChild[b] = bones[k + 1];
                                // A little spring even at 0, so the swing settles back instead of resting at the limit
                                _spring[b] = Math.Clamp(st?.SpringForce ?? 0f, 0.03f, 1f);
                                float jl = node.AngleLimitRad;
                                _maxAngle[b] = jl > 1e-4f ? MathF.Min(jl, MathF.PI * 0.75f) : 10f * MathF.PI / 180f;
                                _colSet[b] = -1;
                                continue;
                            }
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

        // Torso capsules from this mesh's own skinned vertices (hip → spine → chest → neck): shared by Havok hair and cloth.
        // Deduplicate colocated spine bones (C_Hip == C_Spine1 on most SF6 rigs) and sample all non-simulated torso vertices so
        // no gap ever forms across the mid/upper back.
        var torsoCapsules = new List<Collider>();
        Collider? shoulderGirdle = null;
        bool anyHavok = _havok.Any(h => h), anyCloth = _cloth.Any(c => c);
        if (anyHavok || anyCloth)
        {
            var simSet = _havokGroups.Where(g => g.swings).SelectMany(g => g.members)
                .Concat(Enumerable.Range(0, n).Where(i => i < _cloth.Length && _cloth[i])).ToHashSet();
            var torsoSamples = new List<Vector3>();
            foreach (var (bone, verts) in _boneSamples)
            {
                if (simSet.Contains(bone) || _tailChild[bone] >= 0 || _jiggleRange[bone] > 0) continue;
                if (BoneRegion(bone) != BodyRegion.Torso) continue;
                torsoSamples.AddRange(verts);
            }
            string[] spine = ["C_Hip", "C_Spine1", "C_Spine2", "C_Chest", "C_Neck"];
            var bones = new List<int>();
            foreach (var nm in spine)
                if (_byName.TryGetValue(nm, out int b) && (bones.Count == 0 || Vector3.Distance(bindWorld[b].Translation, bindWorld[bones[^1]].Translation) >= 0.01f))
                    bones.Add(b);
            for (int k = 0; k + 1 < bones.Count; k++)
            {
                var a = bindWorld[bones[k]].Translation; var b = bindWorld[bones[k + 1]].Translation;
                var ab = b - a;
                float lenSq = MathF.Max(ab.LengthSquared(), 1e-10f);
                var dists = new List<float>();
                foreach (var x in torsoSamples)
                {
                    float t = Vector3.Dot(x - a, ab) / lenSq;
                    if (t < -0.05f || t > 1.05f) continue;
                    var off = x - (a + ab * Math.Clamp(t, 0f, 1f));
                    float dl = off.Length();
                    // Back and side ribcage surface (excludes deep front bust which gets its own front-chest capsule)
                    if (dl > 0.02f && dl < 0.25f && off.Z <= 0.03f) dists.Add(dl);
                }
                if (dists.Count < 10) continue;
                dists.Sort();
                float r = Math.Clamp(dists[(int)(dists.Count * 0.65f)], 0.07f, 0.14f);
                torsoCapsules.Add(new Collider(bones[k], bones[k + 1], Vector3.Zero, Vector3.Zero, r, r, false));
            }
            // Upper-back / shoulder-girdle capsule across the shoulder blades (L_UpperArm ↔ R_UpperArm, shifted 2.5 cm down onto
            // the scapulae) so hair draped over the back rests on top of the shoulders instead of sinking in or ballooning up into the neck.
            if (anyHavok && _byName.TryGetValue("C_Chest", out int chb) && _byName.TryGetValue("L_UpperArm", out int lua) && _byName.TryGetValue("R_UpperArm", out int rua)
                && Matrix4x4.Invert(bindWorld[chb], out var invCh))
            {
                var pL = bindWorld[lua].Translation - new Vector3(0f, 0.025f, 0f);
                var pR = bindWorld[rua].Translation - new Vector3(0f, 0.025f, 0f);
                float midY = (pL.Y + pR.Y) * 0.5f, midZ = (pL.Z + pR.Z) * 0.5f;
                float minX = MathF.Min(pL.X, pR.X), maxX = MathF.Max(pL.X, pR.X);
                var shDists = new List<float>();
                foreach (var x in torsoSamples)
                {
                    if (x.Z >= midZ - 0.02f || MathF.Abs(x.Y - midY) > 0.07f || x.X < minX || x.X > maxX) continue;
                    float d = DistToSegment(x, pL, pR);
                    if (d > 0.02f && d < 0.18f) shDists.Add(d);
                }
                if (shDists.Count >= 10)
                {
                    shDists.Sort();
                    float shR = Math.Clamp(shDists[(int)(shDists.Count * 0.65f)], 0.050f, 0.080f);
                    shoulderGirdle = new Collider(chb, chb, Vector3.Transform(pL, invCh), Vector3.Transform(pR, invCh), shR, shR, false);
                }
            }
        }

        // Hair particles collide with the torso as this mesh actually is (mods change body shapes; the game's capsules fit the
        // stock body): capsules along hip → spine → chest → neck, shoulder-girdle, and front-chest/bust capsule
        _havokColSet = -1; _havokNearHeadSet = -1; _havokNearHead = [];
        if (anyHavok)
        {
            var body = new List<Collider>(torsoCapsules);
            if (shoulderGirdle is { } sg) body.Add(sg);
            if (_byName.TryGetValue("C_Chest", out int fch) && _byName.TryGetValue("C_Spine2", out int fsp2)
                && Matrix4x4.Invert(bindWorld[fch], out var invFch))
            {
                var pCh = bindWorld[fch].Translation; var pSp2 = bindWorld[fsp2].Translation;
                var frontVerts = new List<Vector3>();
                foreach (var (bone, verts) in _boneSamples)
                {
                    if (BoneRegion(bone) != BodyRegion.Torso) continue;
                    if (_havok[bone] || (bone < _cloth.Length && _cloth[bone])) continue;
                    if (_names[bone].Contains("Head", StringComparison.OrdinalIgnoreCase) || _names[bone].Contains("Neck", StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (var v in verts)
                        if (v.Y >= pSp2.Y - 0.03f && v.Y <= pCh.Y + 0.14f && v.Z > pCh.Z + 0.02f && MathF.Abs(v.X - pCh.X) < 0.22f)
                            frontVerts.Add(v);
                }
                if (frontVerts.Count >= 20)
                {
                    var xs = frontVerts.Select(v => v.X).OrderBy(v => v).ToList();
                    var ys = frontVerts.Select(v => v.Y).OrderBy(v => v).ToList();
                    var zs = frontVerts.Select(v => v.Z).OrderBy(v => v).ToList();
                    float cy = ys[(int)(ys.Count * 0.50f)];
                    float maxZ = zs[(int)(zs.Count * 0.90f)];
                    float halfW = Math.Clamp((xs[(int)(xs.Count * 0.92f)] - xs[(int)(xs.Count * 0.08f)]) * 0.5f, 0.08f, 0.18f);
                    float r = Math.Clamp((maxZ - pCh.Z) * 0.58f, 0.06f, 0.11f);
                    float endX = MathF.Max(0.02f, halfW - r * 0.65f);
                    float cz = maxZ - r;
                    var wL = new Vector3(pCh.X + endX, cy, cz);
                    var wR = new Vector3(pCh.X - endX, cy, cz);
                    body.Add(new Collider(fch, fch, Vector3.Transform(wL, invFch), Vector3.Transform(wR, invFch), r, r, false));
                }
            }
            // Swinging hair also meets the arms and legs (Mai's ponytail swept through them), measured on this mesh like the
            // torso, and the body shapes the game's own physics files define for this costume
            var simBones = _havokGroups.SelectMany(g => g.members).Concat(Enumerable.Range(0, n).Where(i => i < _cloth.Length && _cloth[i])).ToHashSet();
            if (Tune.HavokGameColliders)
                foreach (var set in _colliders.ToList())
                    foreach (var c in set)
                        if (!body.Any(x => x.Joint == c.Joint && x.Pair == c.Pair && x.Pos == c.Pos && x.PairPos == c.PairPos)) body.Add(c);
            // Add neck-to-head and skull colliders when missing so Havok braids/ponytails can't pass through the throat/head
            if (_byName.TryGetValue("C_Head", out int hHead) && _byName.TryGetValue("C_Neck", out int hNeck)
                && !body.Any(c => c.Joint == hHead || c.Pair == hHead))
            {
                body.Add(new Collider(hNeck, hHead, Vector3.Zero, Vector3.Zero, 0.055f, 0.055f, false));
                body.Add(new Collider(hHead, hHead, new Vector3(0f, 0.07f, 0.01f), Vector3.Zero, 0.068f, 0.068f, true));
            }
            // Particles on the head don't meet the arms/legs (even those imported from .chain files): raised arms beside
            // the head pushed them into the skull or flipped upper hair forward.
            var nearHeadSet = body.Where(c => BoneRegion(c.Joint) == BodyRegion.Torso && BoneRegion(c.Pair) == BodyRegion.Torso).ToList();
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
            // Per-particle bind-pose collider clearance for near-head particles: if upper hair already sits closer than
            // (r + HavokNearHeadColRadius) to a head/neck/shoulder collider in bind pose, cap that collider's push radius
            // to the bind clearance so frame 1 never kicks upper hair off the skull while lower body colliders stay full-size.
            for (int i = 0; i < n; i++)
            {
                if (!_havok[i] || _havokNearHead.Length <= i || !_havokNearHead[i]) continue;
                int hset = _havokNearHeadSet >= 0 ? _havokNearHeadSet : _havokColSet;
                if (hset < 0) continue;
                var cols = _colliders[hset];
                var pi = bindWorld[i].Translation;
                float[]? caps = null;
                for (int k = 0; k < cols.Count; k++)
                {
                    var c = cols[k];
                    var a = Vector3.Transform(c.Pos, bindWorld[c.Joint]);
                    float dist, r;
                    if (c.Sphere) { dist = Vector3.Distance(pi, a); r = c.R0; }
                    else
                    {
                        var b = Vector3.Transform(c.PairPos, bindWorld[c.Pair]);
                        var ab = b - a;
                        float t = ab.LengthSquared() > 1e-10f ? Math.Clamp(Vector3.Dot(pi - a, ab) / ab.LengthSquared(), 0f, 1f) : 0f;
                        dist = Vector3.Distance(pi, a + ab * t);
                        r = c.R0 + (c.R1 - c.R0) * t;
                    }
                    if (dist < r + HavokNearHeadColRadius)
                    {
                        if (caps is null) { caps = new float[cols.Count]; Array.Fill(caps, float.MaxValue); }
                        caps[k] = MathF.Max(0f, dist - 0.002f);
                    }
                }
                _havokColCap[i] = caps;
            }
        }
        // Clothes collide with the torso, pelvis (butt/hips), and legs as they are in this mesh (without arm capsules)
        _clothColSet = -1;
        if (anyCloth)
        {
            var set = new List<Collider>(torsoCapsules);
            if (shoulderGirdle is { } csg) set.Add(csg);
            if (_byName.TryGetValue("C_Hip", out int hip) && _byName.TryGetValue("L_Thigh", out int lt) && _byName.TryGetValue("R_Thigh", out int rt)
                && _boneSamples.TryGetValue(hip, out var hipVerts) && hipVerts.Count >= 20 && Matrix4x4.Invert(bindWorld[hip], out var invHip))
            {
                var pL = bindWorld[lt].Translation; var pR = bindWorld[rt].Translation;
                var midZ = (pL.Z + pR.Z) * 0.5f;
                var hipDists = new List<float>();
                foreach (var x in hipVerts)
                {
                    if (x.Z >= midZ - 0.02f) continue;   // back/buttocks surface
                    float d = DistToSegment(x, pL, pR);
                    if (d > 0.03f && d < 0.25f) hipDists.Add(d);
                }
                if (hipDists.Count >= 10)
                {
                    hipDists.Sort();
                    float pelvisR = Math.Clamp(hipDists[(int)(hipDists.Count * 0.70f)], 0.06f, 0.16f);
                    set.Add(new Collider(hip, hip, Vector3.Transform(pL, invHip), Vector3.Transform(pR, invHip), pelvisR, pelvisR, false));
                }
            }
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
                // Cloth particle: a damped spring around where the body bones put it, carrying part of the body's motion,
                // hanging under gravity, and kept out of the torso, pelvis, and legs
                var goal = animated[i].Translation;
                if (reset) _tail[i] = _prevTail[i] = _prevTarget[i] = goal;
                else
                {
                    var clothCarried = (goal - _prevTarget[i]) * Tune.ClothCarry;
                    _prevTarget[i] = goal;
                    _tail[i] += clothCarried; _prevTail[i] += clothCarried;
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
                // Havok particle: a free point with inertia, gently pulled toward its rigid direction from the parent,
                // kept at its rest distance from the particle above it. Its orientation stays rigid.
                var rigid = animated[i];
                var goal = rigid.Translation;
                var up = World[p].Translation;
                if (reset) { _tail[i] = _prevTail[i] = goal; _prevTarget[i] = up; }
                else
                {
                    // Carry part of the parent's translation (without skull rotation) so fast bends/rises don't fling
                    // Havok braids wildly over the front of the body before settling.
                    var hCarried = (up - _prevTarget[i]) * 0.5f;
                    _prevTarget[i] = up;
                    _tail[i] += hCarried; _prevTail[i] += hCarried;
                    var rigidDir = goal - animated[p].Translation;
                    // Measure the cone & pull relative to the simulated parent segment when the parent is itself a Havok particle
                    // (matching Chain's parent-relative angle limit), so a tilted head doesn't bend the whole lower braid forward.
                    var refDir = rigidDir;
                    if (_havok[p] && _effParent[p] >= 0)
                    {
                        int gp = _effParent[p];
                        var pRigid = animated[p].Translation - animated[gp].Translation;
                        var pSim = up - World[gp].Translation;
                        if (pRigid.LengthSquared() > 1e-10f && pSim.LengthSquared() > 1e-10f)
                            refDir = Vector3.Transform(rigidDir, FromTo(pRigid, pSim));
                    }
                    bool isNearHead = _havokNearHead.Length > i && _havokNearHead[i];
                    int hset = isNearHead && _havokNearHeadSet >= 0 ? _havokNearHeadSet : _havokColSet;
                    float hColR = isNearHead ? HavokNearHeadColRadius
                                : _havokSheetMember.Length > i && _havokSheetMember[i] ? HavokSheetColRadius
                                : HavokColRadius;
                    var caps = _havokColCap.Length > i ? _havokColCap[i] : null;
                    bool scalpRootSeg = !_havok[p] && _effParent[p] >= 0 && HeadAnchorName.IsMatch(_names[_effParent[p]]);
                    bool blocked = hset >= 0 && IsObstructed(up, up + refDir, _colliders[hset], threshold: 0.025f, maxRadii: caps);
                    float baseHmax = Tune.HavokMax * MathF.PI / 180f * amount;
                    // First segment leaving a pinned scalp root stays within its base cone so twisted stances don't roll
                    // back-of-head hair over the shoulder onto the chest; lower segments can widen up to 95° around a backbend.
                    float hmax = blocked && !scalpRootSeg ? MathF.Max(baseHmax, 95f * MathF.PI / 180f * amount) : baseHmax;
                    hmax = MathF.Min(hmax, MathF.PI);
                    float pull = blocked && !scalpRootSeg ? 0f : Tune.HavokPull;
                    var hn = _tail[i] + (_tail[i] - _prevTail[i]) * Tune.HavokKeep + (up + refDir - _tail[i]) * pull + new Vector3(0, -9.8f, 0) * gravityScale * dt2;
                    var colPush = Vector3.Zero;
                    if (hset >= 0) { var pre = hn; hn = CollideSegment(up, hn, hColR, _colliders[hset], maxRadii: caps); colPush += hn - pre; }
                    var d = hn - up;
                    float hdl = d.Length();
                    if (hdl > 1e-6f) hn = up + d * (_restLen[i] / hdl);
                    if (hset >= 0) { var pre = hn; hn = CollideSegment(up, hn, hColR, _colliders[hset], maxRadii: caps); colPush += hn - pre; }
                    // Stay within a cone around the parent-relative direction, so a strand can't fold unnaturally through the body.
                    var hq = FromTo(refDir, hn - up);
                    float ha = 2f * MathF.Acos(Math.Clamp(hq.W, -1f, 1f));
                    if (ha > hmax && ha > 1e-5f)
                    {
                        hq = Quaternion.Slerp(Quaternion.Identity, hq, hmax / ha);
                        var dirN = refDir.LengthSquared() > 1e-12f ? Vector3.Normalize(refDir) : Vector3.UnitY;
                        hn = up + Vector3.Transform(dirN, hq) * _restLen[i];
                        if (hset >= 0)
                        {
                            var pre = hn;
                            hn = CollideSegment(up, hn, hColR, _colliders[hset], maxRadii: caps);
                            colPush += hn - pre;
                            var d2 = hn - up; float l2 = d2.Length();
                            if (l2 > 1e-6f) hn = up + d2 * (_restLen[i] / l2);
                        }
                    }
                    // Dampen collision pushout so hitting the shoulders/back slides smoothly instead of bouncing like a trampoline
                    _prevTail[i] = _tail[i] + colPush * 0.7f;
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
                    var next = _jig[i] + (_jig[i] - _prevJig[i]) * (1f - _damp[i]) + (home - _jig[i]) * _jigSpring[i] + _jigGravity[i] * gravityScale * dt2;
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
            bool freeHang = _maxAngle[i] >= 75f * MathF.PI / 180f && _spring[i] < 0.02f && _gravity[i].LengthSquared() > 16f;
            var carryRef = freeHang ? head : target;
            if (reset || len < 1e-6f) { _tail[i] = _prevTail[i] = target; _prevTarget[i] = carryRef; continue; }

            // Ride along with the body: shift the point and its history together, so this adds no speed.
            // Free-hanging long strands carry only pivot translation (not skull rotation), so a backbend doesn't
            // teleport braids forward through the neck/chest.
            float follow = MathF.Max(_follow[i] + (1f - _follow[i]) * Math.Clamp(1f - amount, 0f, 1f), Tune.Carry);
            var carried = (carryRef - _prevTarget[i]) * follow;
            _prevTarget[i] = carryRef;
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
            if (_colSet[i] >= 0 && tune.ColScale > 0) tail = CollideSegment(head, tail, colR, _colliders[_colSet[i]], tune.ColScale);
            var dir = tail - head;
            float dl = dir.Length();
            tail = dl > 1e-6f ? head + dir * (len / dl) : target;
            // Angle limit: around the parent's (simulated) direction, or around the animated direction
            var limRef = tune.LimitToAnimated && animDir.LengthSquared() > 1e-12f ? Vector3.Normalize(animDir) * len : target - head;
            var lq = FromTo(limRef, tail - head);
            float angle = 2f * MathF.Acos(Math.Clamp(lq.W, -1f, 1f));
            float baseMax = MathF.Min(_maxAngle[i] * amount * tune.LimitScale, MathF.PI);
            float max = baseMax;
            // When the rigid cone axis itself points deep into a body collider (neck/chest during a backbend stretch),
            // widen a free-hanging strand up to its game angle limit instead of the halved LimitScale cone, so the clamp
            // won't shove braids through the neck onto the front chest.
            if (freeHang && limRef.LengthSquared() > 1e-10f && _colSet[i] >= 0 && tune.ColScale > 0
                && IsObstructed(head, head + limRef, _colliders[_colSet[i]], tune.ColScale, threshold: 0.025f))
                max = MathF.Min(_maxAngle[i] * amount, MathF.PI);
            bool clamped = angle > max && angle > 1e-5f;
            if (clamped)
                tail = head + Vector3.Transform(limRef, Quaternion.Slerp(Quaternion.Identity, lq, max / angle));
            if ((tune.CollideAfter || clamped) && _colSet[i] >= 0 && tune.ColScale > 0)
            {
                tail = CollideSegment(head, tail, colR, _colliders[_colSet[i]], tune.ColScale);
                var d2 = tail - head; float l2 = d2.Length();
                if (l2 > 1e-6f) tail = head + d2 * (len / l2);
            }
            var q = FromTo(target - head, tail - head);
            _prevTail[i] = _tail[i];
            _tail[i] = tail;
            World[i] = World[i] * Matrix4x4.CreateTranslation(-head) * Matrix4x4.CreateFromQuaternion(q) * Matrix4x4.CreateTranslation(head);
        }

        // Soft lateral cohesion for multi-column Havok hair curtains / thick ponytails
        if (!reset && _havokSheets.Count > 0)
        {
            foreach (var sheet in _havokSheets)
            {
                var pre = sheet.Order.Select(m => _tail[m]).ToArray();
                for (int iter = 0; iter < 2; iter++)
                {
                    foreach (var (a, b, len) in sheet.SideLinks)
                    {
                        var d = _tail[b] - _tail[a];
                        float dl = d.Length();
                        if (dl < 1e-6f) continue;
                        var corr = d * ((dl - len) / dl) * 0.25f;
                        _tail[a] += corr * 0.5f;
                        _tail[b] -= corr * 0.5f;
                    }
                    foreach (var (ch, pa, len) in sheet.UpLinks)
                    {
                        var pPos = sheet.Pinned[pa] ? World[pa].Translation : _tail[pa];
                        var d = _tail[ch] - pPos;
                        float dl = d.Length();
                        if (dl < 1e-6f) continue;
                        var corr = d * ((dl - len) / dl);
                        if (sheet.Pinned[pa]) _tail[ch] -= corr;
                        else { _tail[ch] -= corr * 0.85f; _tail[pa] += corr * 0.15f; }
                    }
                    foreach (int m in sheet.Order)
                    {
                        bool mNearHead = _havokNearHead.Length > m && _havokNearHead[m];
                        int hset = mNearHead && _havokNearHeadSet >= 0 ? _havokNearHeadSet : _havokColSet;
                        if (hset < 0) continue;
                        var caps = _havokColCap.Length > m ? _havokColCap[m] : null;
                        int pa = _effParent[m];
                        var upPos = pa >= 0 ? (_havok[pa] ? _tail[pa] : World[pa].Translation) : _tail[m];
                        _tail[m] = CollideSegment(upPos, _tail[m], mNearHead ? HavokNearHeadColRadius : HavokSheetColRadius, _colliders[hset], maxRadii: caps);
                    }
                }
                for (int k = 0; k < sheet.Order.Length; k++)
                {
                    int m = sheet.Order[k];
                    _prevTail[m] += (_tail[m] - pre[k]) * 0.65f;
                    World[m] = animated[m] with { Translation = _tail[m] };
                }
            }
        }

        // Connected cloth-sheet PBD constraints (vertical hang + soft lateral cohesion + body/leg/floor collision)
        if (!reset && _clothSheets.Count > 0)
        {
            float floorY = (World.Length > 0 ? World[0].Translation.Y : 0f) + 0.02f;
            float pbdDamp = Tune.ClothPbdDamp;
            foreach (var sheet in _clothSheets)
            {
                var pre = pbdDamp > 0f ? sheet.Order.Select(m => _tail[m]).ToArray() : null;
                for (int iter = 0; iter < 3; iter++)
                {
                    foreach (var (ch, pa, len) in sheet.UpLinks)
                    {
                        var d = _tail[ch] - _tail[pa];
                        float dl = d.Length();
                        if (dl < 1e-6f) continue;
                        var corr = d * ((dl - len) / dl);
                        if (sheet.Pinned[pa]) _tail[ch] -= corr;
                        else { _tail[ch] -= corr * 0.8f; _tail[pa] += corr * 0.2f; }
                    }
                    foreach (var (a, b, len) in sheet.SideLinks)
                    {
                        if (sheet.Pinned[a] && sheet.Pinned[b]) continue;
                        var d = _tail[b] - _tail[a];
                        float dl = d.Length();
                        if (dl < 1e-6f) continue;
                        var corr = d * ((dl - len) / dl) * 0.35f;
                        if (sheet.Pinned[a]) _tail[b] -= corr;
                        else if (sheet.Pinned[b]) _tail[a] += corr;
                        else { _tail[a] += corr * 0.5f; _tail[b] -= corr * 0.5f; }
                    }
                    foreach (int m in sheet.Order)
                    {
                        var cn = _tail[m];
                        if (_clothColSet >= 0) cn = Collide(cn, 0.01f, _colliders[_clothColSet]);
                        if (_clear.Length > m && _clear[m] is { } clear)
                            foreach (var (ja, jb, d0) in clear)
                            {
                                var a = World[ja].Translation; var ab = World[jb].Translation - a;
                                float t = Math.Clamp(Vector3.Dot(cn - a, ab) / MathF.Max(ab.LengthSquared(), 1e-10f), 0f, 1f);
                                var cp = a + ab * t; var dv = cn - cp; float dd = dv.Length();
                                if (dd < d0 && dd > 1e-6f) cn = cp + dv * (d0 / dd);
                            }
                        if (cn.Y < floorY) cn.Y = floorY;
                        _tail[m] = cn;
                    }
                }
                if (pre is not null)
                    for (int k = 0; k < sheet.Order.Length; k++)
                    {
                        int m = sheet.Order[k];
                        _prevTail[m] += (_tail[m] - pre[k]) * pbdDamp;
                    }
                foreach (int m in sheet.Order) World[m] = animated[m] with { Translation = _tail[m] };
            }
        }
    }

    private Vector3 Collide(Vector3 p, float radius, List<Collider> set, float scale = 1f, float[]? maxRadii = null)
    {
        for (int k = 0; k < set.Count; k++)
        {
            var c = set[k];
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
            if (maxRadii is not null && k < maxRadii.Length && maxRadii[k] < min) min = maxRadii[k];
            if (dist < min && dist > 1e-6f) p = closest + d * (min / dist);
        }
        return p;
    }

    /// <summary>
    /// Collides both the midpoint and the tip of segment head→tail against body colliders so a long braid/ponytail
    /// segment can't cut straight through the neck/chest when both endpoints sit just outside opposite sides.
    /// Skips the midpoint push for any collider that already contains head (prevents kicking scalp roots outward).
    /// </summary>
    private Vector3 CollideSegment(Vector3 head, Vector3 tail, float radius, List<Collider> set, float scale = 1f, float[]? maxRadii = null)
    {
        for (int k = 0; k < set.Count; k++)
        {
            var c = set[k];
            var a = Vector3.Transform(c.Pos, World[c.Joint]);
            var b = c.Sphere ? a : Vector3.Transform(c.PairPos, World[c.Pair]);
            var ab = b - a;
            float abLenSq = ab.LengthSquared();
            // Skip midpoint push if head itself is already inside this collider
            float th = !c.Sphere && abLenSq > 1e-10f ? Math.Clamp(Vector3.Dot(head - a, ab) / abLenSq, 0f, 1f) : 0f;
            float rh = c.Sphere ? c.R0 : c.R0 + (c.R1 - c.R0) * th;
            if (Vector3.Distance(head, a + ab * th) < rh * scale) continue;

            var mid = (head + tail) * 0.5f;
            float tm = !c.Sphere && abLenSq > 1e-10f ? Math.Clamp(Vector3.Dot(mid - a, ab) / abLenSq, 0f, 1f) : 0f;
            var closest = a + ab * tm;
            float rm = c.Sphere ? c.R0 : c.R0 + (c.R1 - c.R0) * tm;
            var d = mid - closest;
            float dist = d.Length(), min = rm * scale + radius;
            if (maxRadii is not null && k < maxRadii.Length && maxRadii[k] < min) min = maxRadii[k];
            if (dist < min && dist > 1e-6f) tail += d * ((min - dist) / dist);
        }
        return Collide(tail, radius, set, scale, maxRadii);
    }

    /// <summary>True when the midpoint or endpoint of segment start→end penetrates deeper than threshold into any collider.</summary>
    private bool IsObstructed(Vector3 start, Vector3 end, List<Collider> set, float scale = 1f, float threshold = 0.015f, float[]? maxRadii = null)
    {
        var mid = (start + end) * 0.5f;
        for (int k = 0; k < set.Count; k++)
        {
            var c = set[k];
            float cap = maxRadii is not null && k < maxRadii.Length ? maxRadii[k] : float.MaxValue;
            var a = Vector3.Transform(c.Pos, World[c.Joint]);
            var b = c.Sphere ? a : Vector3.Transform(c.PairPos, World[c.Pair]);
            var ab = b - a;
            float abLenSq = ab.LengthSquared();
            float tm = !c.Sphere && abLenSq > 1e-10f ? Math.Clamp(Vector3.Dot(mid - a, ab) / abLenSq, 0f, 1f) : 0f;
            float rm = MathF.Min((c.Sphere ? c.R0 : c.R0 + (c.R1 - c.R0) * tm) * scale, cap);
            if (Vector3.Distance(mid, a + ab * tm) < rm - threshold) return true;
            float te = !c.Sphere && abLenSq > 1e-10f ? Math.Clamp(Vector3.Dot(end - a, ab) / abLenSq, 0f, 1f) : 0f;
            float re = MathF.Min((c.Sphere ? c.R0 : c.R0 + (c.R1 - c.R0) * te) * scale, cap);
            if (Vector3.Distance(end, a + ab * te) < re - threshold) return true;
        }
        return false;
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
