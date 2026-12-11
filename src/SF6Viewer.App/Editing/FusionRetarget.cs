using System.Numerics;
using SF6Viewer.Formats.Mesh;

namespace SF6Viewer.App.Editing;

/// <summary>User fit for one bone when moving clothes to another fighter: a world offset (mm) and a scale around the bone.</summary>
public sealed class BoneFit
{
    public Vector3 OffsetMm { get; set; }
    public float Scale { get; set; } = 1f;
    public bool IsDefault => OffsetMm == Vector3.Zero && Math.Abs(Scale - 1f) < 1e-4f;
}

/// <summary>
/// Moves a part mesh from one fighter's skeleton onto another's (cross-character Outfit Fusion). Every bone that both
/// skeletons have by name takes the target fighter's bind position; bones only the source has (skirt, ribbon, Havok
/// particles) follow their nearest shared ancestor with their own offset. Vertices are re-skinned into that bind pose with
/// their own weights, so the clothes sit on the target's body and stay bound to the same bones.
/// </summary>
public static class FusionRetarget
{
    public sealed record Result(MeshData Mesh, int SharedBones, int SourceOnlyBones, List<(string Name, int Vertices)> WeightedBones, int BodyWeightVertices = 0);

    /// <param name="sourceBody">Submeshes of the source fighter's own skin (to measure its body width per bone), if any.</param>
    /// <param name="targetBody">Submeshes of the target fighter's skin.</param>
    public static Result Retarget(MeshData source, MeshData target, IReadOnlyDictionary<string, BoneFit>? fits = null,
        IEnumerable<int>? sourceBody = null, IEnumerable<int>? targetBody = null, bool followBodyWeights = true,
        ISet<string>? physicsBones = null)
    {
        var targetBodyList = targetBody?.ToList();
        int n = source.Bones.Count;
        var srcWorld = WorldMatrices(source.Bones);
        var tgtWorld = WorldMatrices(target.Bones);
        var tgtByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < target.Bones.Count; i++) tgtByName.TryAdd(target.Bones[i].Name, i);
        var isShared = new bool[n];
        for (int i = 0; i < n; i++) isShared[i] = tgtByName.ContainsKey(source.Bones[i].Name);
        int Parent(int i) => source.Bones[i].Parent is int p && p >= 0 && p < n && p != i ? p : -1;

        // Nearest shared bone at or above each bone: source-only bones (skirt, ribbons, Havok particles) are fitted with it
        var anchor = new int[n];
        for (int i = 0; i < n; i++)
        {
            int a = i, guard = 0;
            while (a >= 0 && !isShared[a] && guard++ < n) a = Parent(a);
            anchor[i] = a;
        }

        // Body width: how much thinner or bulkier the target is around each shared bone (measured on both skins), so
        // the clothes are scaled across the limb (not along it) to the new body. The user's thickness multiplies it.
        var auto = sourceBody is not null && targetBody is not null
            ? BodyWidthRatios(source, srcWorld, sourceBody, target, tgtWorld, targetBodyList!, tgtByName)
            : new Dictionary<int, float>();
        var axis = new Vector3[n];
        var factor = new float[n];
        for (int i = 0; i < n; i++)
        {
            factor[i] = 1f;
            if (!isShared[i]) continue;
            axis[i] = BoneAxis(source, srcWorld, i, tgtByName);
            float f = auto.GetValueOrDefault(i, 1f) * (fits?.GetValueOrDefault(source.Bones[i].Name)?.Scale ?? 1f);
            factor[i] = Math.Clamp(f, 0.3f, 3f);
        }
        // v -> o + S (v - o), S scaling by f across the axis (isotropic when the bone has no clear axis)
        Matrix4x4 ScaleAbout(int a)
        {
            if (a < 0 || Math.Abs(factor[a] - 1f) < 1e-4f) return Matrix4x4.Identity;
            float f = factor[a];
            var ax = axis[a];
            Matrix4x4 sm;
            if (ax.LengthSquared() < 0.5f) sm = Matrix4x4.CreateScale(f);
            else
            {
                float k = 1f - f;   // S = f I + (1 - f) a a^T
                sm = new Matrix4x4(
                    f + k * ax.X * ax.X, k * ax.X * ax.Y, k * ax.X * ax.Z, 0,
                    k * ax.Y * ax.X, f + k * ax.Y * ax.Y, k * ax.Y * ax.Z, 0,
                    k * ax.Z * ax.X, k * ax.Z * ax.Y, f + k * ax.Z * ax.Z, 0,
                    0, 0, 0, 1);
            }
            var o = srcWorld[a].Translation;
            return Matrix4x4.CreateTranslation(-o) * sm * Matrix4x4.CreateTranslation(o);
        }
        var scaleOf = new Matrix4x4[n];
        for (int i = 0; i < n; i++) scaleOf[i] = ScaleAbout(anchor[i]);

        // Source bind pose with source-only bones moved by their anchor's scale (so a skirt bone stays inside its skirt)
        var srcFit = new Matrix4x4[n];
        for (int i = 0; i < n; i++)
        {
            srcFit[i] = srcWorld[i];
            if (!isShared[i]) srcFit[i].Translation = Vector3.Transform(srcWorld[i].Translation, scaleOf[i]);
        }

        // Target bind pose for each source bone: shared bones take the target's, source-only bones hang from their parent
        var newWorld = new Matrix4x4[n];
        var fitOffset = new Vector3[n];   // user offset (m) for this bone's vertices; source-only bones inherit their parent's
        var done = new bool[n];
        int shared = isShared.Count(x => x);
        Matrix4x4 Eval(int i, int depth)
        {
            if (done[i]) return newWorld[i];
            done[i] = true;
            var b = source.Bones[i];
            var own = (fits?.GetValueOrDefault(b.Name)?.OffsetMm ?? Vector3.Zero) * 0.001f;
            int p = depth < n ? Parent(i) : -1;
            if (isShared[i])
            {
                newWorld[i] = tgtWorld[tgtByName[b.Name]];
                fitOffset[i] = own;
            }
            else if (p >= 0)
            {
                var parent = Eval(p, depth + 1);
                var local = Matrix4x4.Invert(srcFit[p], out var invP) ? srcFit[i] * invP : b.LocalTransform;
                newWorld[i] = local * parent;
                fitOffset[i] = fitOffset[p] + own;
            }
            else { newWorld[i] = srcFit[i]; fitOffset[i] = own; }
            return newWorld[i];
        }
        for (int i = 0; i < n; i++) Eval(i, 0);

        // Per-bone vertex matrix: source bind -> body-width scale -> into the bone -> target bind (+ user offset);
        // normals use the same without the scale
        var skin = new Matrix4x4[n];
        var skinN = new Matrix4x4[n];
        for (int i = 0; i < n; i++)
        {
            if (!Matrix4x4.Invert(srcFit[i], out var invSrc)) invSrc = source.Bones[i].InverseBind;
            var m = scaleOf[i] * invSrc * newWorld[i];
            m.Translation += fitOffset[i];
            skin[i] = m;
            skinN[i] = invSrc * newWorld[i];
        }
        // Source-only bones (cloth / chain / Havok particles) move with the clothes they carry
        for (int i = 0; i < n; i++) if (!isShared[i]) newWorld[i].Translation += fitOffset[i];

        int vc = source.VertexCount > 0 ? source.VertexCount : source.Positions.Length / 3;
        var pos = (float[])source.Positions.Clone();
        var nor = (float[])source.Normals.Clone();
        var tan = (float[])source.Tangents.Clone();
        var weightedCount = new int[n];
        bool hasW = source.BoneIndices is not null && source.BoneWeights is not null && source.WeightedBoneMap.Length > 0;
        if (hasW)
        {
            int tStride = tan.Length >= vc * 4 ? 4 : 3;
            for (int v = 0; v < vc; v++)
            {
                var p = new Vector3(source.Positions[v * 3], source.Positions[v * 3 + 1], source.Positions[v * 3 + 2]);
                var nn = new Vector3(source.Normals[v * 3], source.Normals[v * 3 + 1], source.Normals[v * 3 + 2]);
                var tt = tan.Length >= (v + 1) * tStride ? new Vector3(tan[v * tStride], tan[v * tStride + 1], tan[v * tStride + 2]) : Vector3.Zero;
                Vector3 po = Vector3.Zero, no = Vector3.Zero, to = Vector3.Zero;
                float wsum = 0;
                int best = -1; float bestW = 0;
                for (int j = 0; j < 6; j++)
                {
                    float w = source.BoneWeights![v * 6 + j];
                    if (w <= 0) continue;
                    int wi = source.BoneIndices![v * 6 + j];
                    if (wi < 0 || wi >= source.WeightedBoneMap.Length) continue;
                    int bi = source.WeightedBoneMap[wi];
                    if (bi < 0 || bi >= n) continue;
                    po += Vector3.Transform(p, skin[bi]) * w;
                    no += Vector3.TransformNormal(nn, skinN[bi]) * w;
                    to += Vector3.TransformNormal(tt, skinN[bi]) * w;
                    wsum += w;
                    if (w > bestW) { bestW = w; best = bi; }
                }
                if (wsum <= 0) continue;
                po /= wsum;
                pos[v * 3] = po.X; pos[v * 3 + 1] = po.Y; pos[v * 3 + 2] = po.Z;
                if (no.LengthSquared() > 1e-12f) { no = Vector3.Normalize(no); nor[v * 3] = no.X; nor[v * 3 + 1] = no.Y; nor[v * 3 + 2] = no.Z; }
                if (to.LengthSquared() > 1e-12f && tan.Length >= (v + 1) * tStride) { to = Vector3.Normalize(to); tan[v * tStride] = to.X; tan[v * tStride + 1] = to.Y; tan[v * tStride + 2] = to.Z; }
                if (best >= 0) weightedCount[best]++;
            }
        }

        // The moved skeleton: locals rebuilt from the new bind pose so source-only bones keep their new place after the merge
        var bones = new List<Bone>(n);
        for (int i = 0; i < n; i++)
        {
            var b = source.Bones[i];
            int p = b.Parent;
            var local = p >= 0 && p < n && p != i && Matrix4x4.Invert(newWorld[p], out var invP) ? newWorld[i] * invP : newWorld[i];
            var inv = Matrix4x4.Invert(newWorld[i], out var iw) ? iw : b.InverseBind;
            bones.Add(b with { LocalTransform = local, InverseBind = inv });
        }

        var boneIdx = source.BoneIndices;
        var boneW = source.BoneWeights;
        var wmap = source.WeightedBoneMap;
        int transferred = 0;
        if (followBodyWeights && hasW && targetBodyList is { Count: > 0 })
        {
            // Source-only bones that aren't simulated (twist / rotY / _HJ helpers the source fighter's joint constraints
            // turned) don't move on this fighter, so clothes on them may also take the body's weights
            var keep = new bool[n];
            for (int i = 0; i < n; i++)
            {
                if (isShared[i]) continue;
                keep[i] = IsPhysicsBone(source, i, physicsBones);
            }
            (boneIdx, boneW, wmap, transferred) = TransferBodyWeights(source, pos, vc, keep, bones, newWorld, target, tgtWorld, targetBodyList);
        }

        var (min, max) = Bounds(pos, vc);
        var mesh = new MeshData
        {
            VertexCount = source.VertexCount,
            BoundsMin = min,
            BoundsMax = max,
            Positions = pos,
            Normals = nor,
            Tangents = tan,
            Uv0 = source.Uv0,
            Uv1 = source.Uv1,
            Colors = source.Colors,
            BoneIndices = boneIdx,
            BoneWeights = boneW,
            Indices = source.Indices,
            SubMeshes = source.SubMeshes,
            MaterialNames = source.MaterialNames,
            Bones = bones,
            WeightedBoneMap = wmap,
        };
        var weighted = Enumerable.Range(0, n).Where(i => weightedCount[i] > 0)
            .OrderByDescending(i => weightedCount[i]).Select(i => (source.Bones[i].Name, weightedCount[i])).ToList();
        return new Result(mesh, shared, n - shared, weighted, transferred);
    }

    /// <summary>
    /// Clothes lying on the skin take the target body's own skin weights there (blended out from 2 cm to 10 cm away), so
    /// they bend with the body's helper bones (buttocks, chest, shoulders) instead of the source fighter's weights.
    /// Weights on physics bones (skirt, ribbon, jiggle, Havok cloth) are kept; vertices mostly on them aren't changed.
    /// Target bones the source lacks are added to the bone list.
    /// </summary>
    /// <summary>A bone driven by physics: in the chain file, or a Havok / sim particle (or under such a group root).</summary>
    private static bool IsPhysicsBone(MeshData mesh, int bone, ISet<string>? chainBones)
    {
        for (int b = bone, guard = 0; b >= 0 && b < mesh.Bones.Count && guard < 64; b = mesh.Bones[b].Parent, guard++)
        {
            string nm = mesh.Bones[b].Name;
            if (chainBones?.Contains(nm) == true) return true;
            if (nm.StartsWith("Havok", StringComparison.OrdinalIgnoreCase) || nm.StartsWith("sim_", StringComparison.OrdinalIgnoreCase)
                || nm.Contains("SimJoint", StringComparison.OrdinalIgnoreCase)) return true;
            if (mesh.Bones[b].Parent == b) break;
        }
        return false;
    }

    private static (ushort[], float[], int[], int) TransferBodyWeights(MeshData source, float[] pos, int vc, bool[] keepBone,
        List<Bone> bones, Matrix4x4[] newWorld, MeshData target, Matrix4x4[] tgtWorld, List<int> targetBody)
    {
        const float Near = 0.02f, Far = 0.10f, Cell = 0.02f;
        var srcIdx = source.BoneIndices!; var srcW = source.BoneWeights!;
        if (target.BoneIndices is null || target.BoneWeights is null || target.WeightedBoneMap.Length == 0)
            return (srcIdx, srcW, source.WeightedBoneMap, 0);

        // Target skin vertices in a grid
        var bodyVerts = new List<uint>();
        var seen = new HashSet<uint>();
        foreach (int si in targetBody)
        {
            if (si < 0 || si >= target.SubMeshes.Count) continue;
            var sm = target.SubMeshes[si];
            for (int k = sm.IndexStart; k < sm.IndexStart + sm.IndexCount && k < target.Indices.Length; k++)
                if (seen.Add(target.Indices[k])) bodyVerts.Add(target.Indices[k]);
        }
        static (int, int, int) Key(Vector3 p) => ((int)MathF.Floor(p.X / Cell), (int)MathF.Floor(p.Y / Cell), (int)MathF.Floor(p.Z / Cell));
        Vector3 TP(uint v) => new(target.Positions[v * 3], target.Positions[v * 3 + 1], target.Positions[v * 3 + 2]);
        var grid = new Dictionary<(int, int, int), List<uint>>();
        foreach (var v in bodyVerts)
        {
            var k = Key(TP(v));
            if (!grid.TryGetValue(k, out var l)) grid[k] = l = [];
            l.Add(v);
        }

        // Bone lookup by name, adding target bones (with their ancestors) the source doesn't have
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < bones.Count; i++) byName.TryAdd(bones[i].Name, i);
        var worlds = new List<Matrix4x4>(newWorld);
        int BoneFor(int tb, int depth = 0)
        {
            var tbone = target.Bones[tb];
            if (byName.TryGetValue(tbone.Name, out int bi)) return bi;
            int parent = tbone.Parent >= 0 && tbone.Parent < target.Bones.Count && tbone.Parent != tb && depth < 64 ? BoneFor(tbone.Parent, depth + 1) : -1;
            var w = tgtWorld[tb];
            var local = parent >= 0 && Matrix4x4.Invert(worlds[parent], out var ip) ? w * ip : w;
            bones.Add(new Bone(tbone.Name, parent, local, Matrix4x4.Invert(w, out var iw) ? iw : tbone.InverseBind));
            worlds.Add(w);
            bi = bones.Count - 1;
            byName[tbone.Name] = bi;
            return bi;
        }
        var wmap = source.WeightedBoneMap.ToList();
        var slotOf = new Dictionary<int, int>();
        for (int i = 0; i < wmap.Count; i++) slotOf.TryAdd(wmap[i], i);
        int SlotFor(int bone)
        {
            if (slotOf.TryGetValue(bone, out int s)) return s;
            wmap.Add(bone);
            return slotOf[bone] = wmap.Count - 1;
        }

        // Nearest skin vertex per eligible clothes vertex (parallel; read-only), then the weights are mixed in order
        var nearest = new int[vc];
        var blend = new float[vc];
        Parallel.For(0, vc, v =>
        {
            nearest[v] = -1;
            float total = 0, phys = 0;
            for (int j = 0; j < 6; j++)
            {
                float w = srcW[v * 6 + j];
                if (w <= 0) continue;
                int wi = srcIdx[v * 6 + j];
                int b = wi >= 0 && wi < source.WeightedBoneMap.Length ? source.WeightedBoneMap[wi] : -1;
                if (b < 0 || b >= keepBone.Length) return;
                total += w;
                if (keepBone[b]) phys += w;
            }
            // mostly simulated (skirt, ribbon): keep; a little jiggle on top of body weights: only the body part changes
            if (total <= 0 || phys >= 0.5f * total) return;

            var p = new Vector3(pos[v * 3], pos[v * 3 + 1], pos[v * 3 + 2]);
            var (kx, ky, kz) = Key(p);
            uint bestV = 0; float bestD = Far * Far; bool found = false;
            // nearby cells first; a wider ring only while nothing closer than the rings already searched was found
            for (int ring = 1; ring <= 5 && !(found && bestD <= (ring - 1) * Cell * (ring - 1) * Cell); ring++)
                for (int dx = -ring; dx <= ring; dx++)
                for (int dy = -ring; dy <= ring; dy++)
                for (int dz = -ring; dz <= ring; dz++)
                {
                    if (ring > 1 && Math.Max(Math.Abs(dx), Math.Max(Math.Abs(dy), Math.Abs(dz))) != ring) continue;
                    if (!grid.TryGetValue((kx + dx, ky + dy, kz + dz), out var list)) continue;
                    foreach (var bv in list)
                    {
                        float d = Vector3.DistanceSquared(p, TP(bv));
                        if (d < bestD) { bestD = d; bestV = bv; found = true; }
                    }
                }
            if (!found) return;
            float t = Math.Clamp((Far - MathF.Sqrt(bestD)) / (Far - Near), 0f, 1f);
            if (t <= 0) return;
            nearest[v] = (int)bestV;
            blend[v] = t;
        });

        var outIdx = (ushort[])srcIdx.Clone();
        var outW = (float[])srcW.Clone();
        int changed = 0;
        var mix = new Dictionary<int, float>();
        for (int v = 0; v < vc; v++)
        {
            if (nearest[v] < 0) continue;
            uint bestV = (uint)nearest[v];
            float t = blend[v];
            float total = 0;
            for (int j = 0; j < 6; j++) total += Math.Max(0, srcW[v * 6 + j]);

            mix.Clear();
            float physShare = 0;
            for (int j = 0; j < 6; j++)
            {
                float w = srcW[v * 6 + j];
                if (w <= 0) continue;
                int b = source.WeightedBoneMap[srcIdx[v * 6 + j]];
                bool sim = keepBone[b];
                if (sim) physShare += w / total;
                mix[b] = mix.GetValueOrDefault(b) + w / total * (sim ? 1 : 1 - t);
            }
            t *= 1 - physShare;   // the body's weights replace only the non-simulated share
            float bt = 0;
            for (int j = 0; j < 6; j++) bt += Math.Max(0, target.BoneWeights[bestV * 6 + j]);
            if (bt <= 0) continue;
            for (int j = 0; j < 6; j++)
            {
                float w = target.BoneWeights[bestV * 6 + j];
                if (w <= 0) continue;
                int twi = target.BoneIndices[bestV * 6 + j];
                if (twi < 0 || twi >= target.WeightedBoneMap.Length) continue;
                int tb = target.WeightedBoneMap[twi];
                if (tb < 0 || tb >= target.Bones.Count) continue;
                int b = BoneFor(tb);
                mix[b] = mix.GetValueOrDefault(b) + w / bt * t;
            }
            var top = mix.Where(kv => kv.Value > 1e-4f).OrderByDescending(kv => kv.Value).Take(6).ToList();
            float sum = top.Sum(kv => kv.Value);
            if (sum <= 0) continue;
            for (int j = 0; j < 6; j++)
            {
                if (j < top.Count) { outIdx[v * 6 + j] = (ushort)SlotFor(top[j].Key); outW[v * 6 + j] = top[j].Value / sum; }
                else { outIdx[v * 6 + j] = 0; outW[v * 6 + j] = 0; }
            }
            changed++;
        }
        return (outIdx, outW, wmap.ToArray(), changed);
    }

    /// <summary>Bones a set of submeshes is skinned to (largest weight per vertex), most vertices first.</summary>
    public static List<(string Name, int Vertices, bool Shared)> WeightedBones(MeshData mesh, IEnumerable<int> subMeshes, MeshData target)
    {
        var names = new HashSet<string>(target.Bones.Select(b => b.Name), StringComparer.OrdinalIgnoreCase);
        var count = new Dictionary<int, int>();
        if (mesh.BoneIndices is null || mesh.BoneWeights is null || mesh.WeightedBoneMap.Length == 0) return [];
        var seen = new HashSet<uint>();
        foreach (int si in subMeshes)
        {
            var sm = mesh.SubMeshes[si];
            for (int k = sm.IndexStart; k < sm.IndexStart + sm.IndexCount && k < mesh.Indices.Length; k++)
            {
                uint v = mesh.Indices[k];
                if (!seen.Add(v)) continue;
                int best = -1; float bw = 0;
                for (int j = 0; j < 6; j++)
                {
                    float w = mesh.BoneWeights[v * 6 + j];
                    if (w <= bw) continue;
                    int wi = mesh.BoneIndices[v * 6 + j];
                    if (wi < 0 || wi >= mesh.WeightedBoneMap.Length) continue;
                    bw = w; best = mesh.WeightedBoneMap[wi];
                }
                if (best >= 0 && best < mesh.Bones.Count) count[best] = count.GetValueOrDefault(best) + 1;
            }
        }
        return count.OrderByDescending(kv => kv.Value)
            .Select(kv => (mesh.Bones[kv.Key].Name, kv.Value, names.Contains(mesh.Bones[kv.Key].Name))).ToList();
    }

    /// <summary>Direction of a bone (towards its farthest shared, non-helper child), or zero when it has none.</summary>
    private static Vector3 BoneAxis(MeshData mesh, Matrix4x4[] world, int bone, Dictionary<string, int> sharedNames)
    {
        var o = world[bone].Translation;
        Vector3 best = Vector3.Zero; float bestLen = 0.02f;
        for (int c = 0; c < mesh.Bones.Count; c++)
        {
            if (mesh.Bones[c].Parent != bone || c == bone) continue;
            string nm = mesh.Bones[c].Name;
            if (!sharedNames.ContainsKey(nm) || nm.Contains("_HJ", StringComparison.OrdinalIgnoreCase)) continue;
            var d = world[c].Translation - o;
            float len = d.Length();
            if (len > bestLen) { bestLen = len; best = d / len; }
        }
        return best;
    }

    /// <summary>
    /// Target / source body width per shared source bone: the mean distance of the skin vertices skinned mostly to that
    /// bone from the bone's axis line, on each fighter. Bones with too little skin on either side are left out.
    /// </summary>
    private static Dictionary<int, float> BodyWidthRatios(MeshData src, Matrix4x4[] srcWorld, IEnumerable<int> srcBody,
        MeshData tgt, Matrix4x4[] tgtWorld, IEnumerable<int> tgtBody, Dictionary<string, int> tgtByName)
    {
        var srcByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < src.Bones.Count; i++) srcByName.TryAdd(src.Bones[i].Name, i);
        var rs = MeanRadius(src, srcWorld, srcBody, tgtByName);
        var rt = MeanRadius(tgt, tgtWorld, tgtBody, srcByName);
        var result = new Dictionary<int, float>();
        foreach (var (bone, (sum, count)) in rs)
        {
            if (count < 40 || sum <= 0) continue;
            if (!tgtByName.TryGetValue(src.Bones[bone].Name, out int tb) || !rt.TryGetValue(tb, out var t) || t.Count < 40) continue;
            float ratio = (t.Sum / t.Count) / (sum / count);
            result[bone] = Math.Clamp(ratio, 0.6f, 1.6f);
        }
        return result;
    }

    private static Dictionary<int, (float Sum, int Count)> MeanRadius(MeshData mesh, Matrix4x4[] world, IEnumerable<int> subs, Dictionary<string, int> otherNames)
    {
        var acc = new Dictionary<int, (float, int)>();
        if (mesh.BoneIndices is null || mesh.BoneWeights is null || mesh.WeightedBoneMap.Length == 0) return acc;
        var axes = new Dictionary<int, Vector3>();
        var seen = new HashSet<uint>();
        foreach (int si in subs)
        {
            if (si < 0 || si >= mesh.SubMeshes.Count) continue;
            var sm = mesh.SubMeshes[si];
            for (int k = sm.IndexStart; k < sm.IndexStart + sm.IndexCount && k < mesh.Indices.Length; k++)
            {
                uint v = mesh.Indices[k];
                if (!seen.Add(v)) continue;
                int best = -1; float bw = 0;
                for (int j = 0; j < 6; j++)
                {
                    float w = mesh.BoneWeights[v * 6 + j];
                    if (w <= bw) continue;
                    int wi = mesh.BoneIndices[v * 6 + j];
                    if (wi < 0 || wi >= mesh.WeightedBoneMap.Length) continue;
                    bw = w; best = mesh.WeightedBoneMap[wi];
                }
                if (best < 0 || best >= mesh.Bones.Count || bw < 0.6f || !otherNames.ContainsKey(mesh.Bones[best].Name)) continue;
                if (!axes.TryGetValue(best, out var ax)) axes[best] = ax = BoneAxis(mesh, world, best, otherNames);
                var d = new Vector3(mesh.Positions[v * 3], mesh.Positions[v * 3 + 1], mesh.Positions[v * 3 + 2]) - world[best].Translation;
                if (ax.LengthSquared() > 0.5f) d -= Vector3.Dot(d, ax) * ax;
                var (s0, c0) = acc.GetValueOrDefault(best);
                acc[best] = (s0 + d.Length(), c0 + 1);
            }
        }
        return acc;
    }

    private static Matrix4x4[] WorldMatrices(IReadOnlyList<Bone> bones)
    {
        var world = new Matrix4x4[bones.Count];
        var done = new bool[bones.Count];
        Matrix4x4 Eval(int i, int depth)
        {
            if (done[i]) return world[i];
            int p = bones[i].Parent;
            world[i] = p >= 0 && p < bones.Count && p != i && depth < bones.Count
                ? bones[i].LocalTransform * Eval(p, depth + 1)
                : bones[i].LocalTransform;
            done[i] = true;
            return world[i];
        }
        for (int i = 0; i < bones.Count; i++) Eval(i, 0);
        return world;
    }

    private static (Vector3, Vector3) Bounds(float[] pos, int vc)
    {
        if (vc == 0) return (Vector3.Zero, Vector3.Zero);
        var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
        for (int v = 0; v < vc; v++)
        {
            var p = new Vector3(pos[v * 3], pos[v * 3 + 1], pos[v * 3 + 2]);
            min = Vector3.Min(min, p); max = Vector3.Max(max, p);
        }
        return (min, max);
    }
}
