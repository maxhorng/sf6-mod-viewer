using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using SF6Viewer.Formats.Mesh;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App.Editing;

/// <summary>
/// A costume's Havok cloth (.havokcloth) is made for the exact vertices of its original mesh. A rebuilt mesh (Outfit
/// Fusion) no longer matches it, and in game the cloth pieces get pulled out of shape (A.K.I. C4's leg bandage
/// stretched across the stage). Mods that replace such a mesh switch the cloth off in its havok.user. This does the
/// same, and the pieces only the cloth moved are skinned to the body next to them instead, so they still follow it.
/// </summary>
public static class HavokClothFix
{
    /// <summary>The part's havok.user files (esfCCC_SSS_PP_havok.user.2, also the _WT_ variant).</summary>
    public static IEnumerable<string> UserPaths(int ch, int co, int part)
    {
        string dir = $"natives/stm/product/model/esf/esf{ch:000}/{co:000}/";
        yield return $"{dir}esf{ch:000}_{co:000}_{part:00}_havok.user.2";
        yield return $"{dir}esf{ch:000}_{co:000}_{part:00}_WT_havok.user.2";
    }

    /// <summary>A copy of a havok.user with its cloth switched off (the flag 16 bytes from the end: 1 on, 0 off; the file
    /// ends with the ints 1, 2, 3). Null when the file doesn't have that layout.</summary>
    public static byte[]? Disabled(byte[] user)
    {
        int n = user.Length;
        if (n < 0x40 || BinaryPrimitives.ReadUInt32LittleEndian(user.AsSpan(n - 12)) != 1
            || BinaryPrimitives.ReadUInt32LittleEndian(user.AsSpan(n - 8)) != 2 || BinaryPrimitives.ReadUInt32LittleEndian(user.AsSpan(n - 4)) != 3)
            return null;
        uint flag = BinaryPrimitives.ReadUInt32LittleEndian(user.AsSpan(n - 16));
        if (flag > 1) return null;
        var copy = (byte[])user.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(n - 16), 0);
        return copy;
    }

    /// <summary>The .havokcloth a havok.user names (natives path with version), or null.</summary>
    public static string? ClothPath(byte[] user)
    {
        var m = Regex.Match(Encoding.Unicode.GetString(user, 0, user.Length & ~1), @"Product/Model/[\w/]+\.havokcloth", RegexOptions.IgnoreCase);
        return m.Success ? "natives/stm/" + m.Value.ToLowerInvariant() + ".1.x64" : null;
    }

    /// <summary>Retargets the costume folder and file prefix in a havok.user's UTF-16 paths (same length).</summary>
    public static byte[] Retarget(byte[] user, int ch, int fromCo, int toCo)
    {
        var copy = (byte[])user.Clone();
        foreach (var (a, b) in new[] { ($"esf{ch:000}/{fromCo:000}/", $"esf{ch:000}/{toCo:000}/"), ($"esf{ch:000}_{fromCo:000}_", $"esf{ch:000}_{toCo:000}_") })
        {
            var from = Encoding.Unicode.GetBytes(a); var to = Encoding.Unicode.GetBytes(b);
            for (int i = copy.AsSpan().IndexOf(from); i >= 0; )
            {
                to.CopyTo(copy, i);
                int next = copy.AsSpan(i + from.Length).IndexOf(from);
                i = next < 0 ? -1 : i + from.Length + next;
            }
        }
        return copy;
    }

    /// <summary>Bone names a .havokcloth mentions (its skeleton: the bones the cloth reads and the ones it moves).</summary>
    public static HashSet<string> Names(byte[] cloth)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(Encoding.ASCII.GetString(cloth), @"[A-Za-z][A-Za-z0-9_]{2,63}"))
            set.Add(m.Value);
        return set;
    }

    /// <summary>The fighter's base skeleton (.fbxskel): joints the game moves without any cloth.</summary>
    public static HashSet<string> FighterJoints(GameFileSystem vfs, int ch)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (vfs.ReadFile($"natives/stm/product/animation/esf/esf{ch:000}/esf{ch:000}.fbxskel.5") is not { Length: > 0x30 } d) return set;
        try
        {
            // header: u32 version, 'skln', u64, u64 entriesOffset (0x10), u64 hashTable, u32 count (0x20); entries 64 bytes,
            // each starting with the offset of its UTF-16 name
            long offset = BinaryPrimitives.ReadInt64LittleEndian(d.AsSpan(0x10));
            int count = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(0x20));
            for (int i = 0; i < count && offset + (i + 1) * 64L <= d.Length; i++)
            {
                long no = BinaryPrimitives.ReadInt64LittleEndian(d.AsSpan((int)(offset + i * 64L)));
                if (no <= 0 || no >= d.Length) continue;
                int end = (int)no;
                while (end + 1 < d.Length && (d[end] | d[end + 1]) != 0) end += 2;
                set.Add(Encoding.Unicode.GetString(d, (int)no, end - (int)no));
            }
        }
        catch { set.Clear(); }
        return set;
    }

    /// <summary>Joints the part's joint drivers (_jcs.user.2 → .jcns) move.</summary>
    public static HashSet<string> DriverTargets(GameFileSystem vfs, string meshPath)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var m = meshPath.Replace('\\', '/');
        string dir = m[..m.LastIndexOf('/')], up = dir.Contains('/') ? dir[..dir.LastIndexOf('/')] : dir;
        string file = Path.GetFileName(m);
        int dot = file.IndexOf(".mesh", StringComparison.OrdinalIgnoreCase);
        string name = dot > 0 ? file[..dot] : file;
        foreach (var cand in new[] { $"{up}/{name}_jcs.user.2", $"{dir}/{name}_jcs.user.2" })
        {
            if (vfs.ReadFile(cand) is not { } ub) continue;
            foreach (var jf in SF6Viewer.Formats.Motion.JointDriverFile.ListedFiles(ub))
                try
                {
                    if (vfs.ReadFile("natives/stm/" + jf + ".22") is { } jb)
                        foreach (var drv in SF6Viewer.Formats.Motion.JointDriverFile.Read(jb)) set.Add(drv.Target);
                }
                catch { }
            break;
        }
        return set;
    }

    /// <summary>
    /// The bones the cloth moves: named by the cloth, not moved by anything else (<paramref name="alive"/>), and laid out
    /// like cloth particles: leaf bones in a flat set of siblings named alike (n2_down_01..11 under C_Hip), at least 6
    /// (3 when named "sim"), or Havok* / sim_* bones. Helper bones the cloth only reads (hip, jaw, hair) aren't included.
    /// </summary>
    public static HashSet<string> ClothParticles(MeshData mesh, ISet<string> clothNames, ISet<string> alive)
    {
        var hasChild = new bool[mesh.Bones.Count];
        foreach (var b in mesh.Bones) if (b.Parent >= 0 && b.Parent < hasChild.Length) hasChild[b.Parent] = true;
        var groups = new Dictionary<(int, string), List<string>>();
        for (int i = 0; i < mesh.Bones.Count; i++)
        {
            string n = mesh.Bones[i].Name;
            if (hasChild[i] || !clothNames.Contains(n) || alive.Contains(n)) continue;
            var key = (mesh.Bones[i].Parent, Regex.Replace(n, @"\d+", "#"));
            if (!groups.TryGetValue(key, out var l)) groups[key] = l = [];
            l.Add(n);
        }
        var dead = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ((_, stem), names) in groups)
        {
            bool sim = stem.Contains("sim", StringComparison.OrdinalIgnoreCase);
            if (names.Count >= (sim ? 3 : 6) || stem.StartsWith("Havok", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("sim_", StringComparison.OrdinalIgnoreCase))
                dead.UnionWith(names);
        }
        return dead;
    }

    /// <summary>
    /// Vertices mostly on <paramref name="dead"/> bones take the weights of the nearest vertex that has none (the body or
    /// clothes they hang from); a little weight on dead bones is dropped. Returns how many vertices changed.
    /// </summary>
    public static int FollowNearest(MeshData mesh, ISet<string> dead)
    {
        if (mesh.BoneIndices is not { } idx || mesh.BoneWeights is not { } wts || dead.Count == 0) return 0;
        var deadSlot = new bool[mesh.WeightedBoneMap.Length];
        for (int s = 0; s < deadSlot.Length; s++)
        {
            int b = mesh.WeightedBoneMap[s];
            deadSlot[s] = b >= 0 && b < mesh.Bones.Count && dead.Contains(mesh.Bones[b].Name);
        }
        if (!deadSlot.Contains(true)) return 0;

        int vc = Math.Min(mesh.VertexCount, Math.Min(idx.Length, wts.Length) / 6);
        var share = new float[vc];
        for (int v = 0; v < vc; v++)
        {
            float total = 0, d = 0;
            for (int k = 0; k < 6; k++)
            {
                float w = wts[v * 6 + k];
                if (w <= 0) continue;
                total += w;
                int s = idx[v * 6 + k];
                if (s < deadSlot.Length && deadSlot[s]) d += w;
            }
            share[v] = total > 0 ? d / total : 0;
        }
        Vector3 P(int v) => new(mesh.Positions[v * 3], mesh.Positions[v * 3 + 1], mesh.Positions[v * 3 + 2]);
        var anchors = Enumerable.Range(0, vc).Where(v => share[v] == 0).ToArray();
        if (anchors.Length == 0) return 0;
        var anchorPos = anchors.Select(P).ToArray();

        var moved = Enumerable.Range(0, vc).Where(v => share[v] > 0).ToArray();
        var nearest = new int[moved.Length];
        Parallel.For(0, moved.Length, i =>
        {
            int v = moved[i];
            if (share[v] < 0.5f) { nearest[i] = -1; return; }
            var p = P(v);
            float best = float.MaxValue; int bi = -1;
            for (int a = 0; a < anchorPos.Length; a++)
            {
                float dd = Vector3.DistanceSquared(p, anchorPos[a]);
                if (dd < best) { best = dd; bi = anchors[a]; }
            }
            nearest[i] = bi;
        });
        for (int i = 0; i < moved.Length; i++)
        {
            int v = moved[i];
            if (nearest[i] >= 0)
            {
                Array.Copy(idx, nearest[i] * 6, idx, v * 6, 6);
                Array.Copy(wts, nearest[i] * 6, wts, v * 6, 6);
                continue;
            }
            // mostly on the body: only the dead part goes, the rest is scaled back up to 1
            float keep = 0;
            for (int k = 0; k < 6; k++)
            {
                int s = idx[v * 6 + k];
                if (s < deadSlot.Length && deadSlot[s]) { wts[v * 6 + k] = 0; idx[v * 6 + k] = 0; }
                else keep += Math.Max(0, wts[v * 6 + k]);
            }
            if (keep > 0) for (int k = 0; k < 6; k++) wts[v * 6 + k] /= keep;
        }
        return moved.Length;
    }
}
