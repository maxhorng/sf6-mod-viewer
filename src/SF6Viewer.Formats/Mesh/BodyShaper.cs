using System.Buffers.Binary;
using System.Numerics;

namespace SF6Viewer.Formats.Mesh;

/// <summary>Body shape sizes, 1 = unchanged (both sides alike).</summary>
public sealed record BodyShape(float Bust = 1, float Waist = 1, float Hips = 1, float Thighs = 1, float Calves = 1, float Arms = 1, float Shoulders = 1)
{
    public bool IsNeutral => ToArray().All(v => MathF.Abs(v - 1) < 0.001f);
    public float[] ToArray() => [Bust, Waist, Hips, Thighs, Calves, Arms, Shoulders];
    public static BodyShape FromArray(IReadOnlyList<float> a)
    {
        float G(int i) => i < a.Count && float.IsFinite(a[i]) ? Math.Clamp(a[i], 0.3f, 3f) : 1f;
        return new BodyShape(G(0), G(1), G(2), G(3), G(4), G(5), G(6));
    }
}

/// <summary>
/// Changes a body's proportions by moving vertices in the bind pose, by the bones they are skinned to: the bust forward,
/// the waist and hips around the spine, thighs / calves / arms around their bones (so limbs keep their length), the
/// shoulders outward. Each vertex moves by its own weights, so seams stay closed, and every mesh of a costume (body,
/// clothes) moves the same way because the pivots come from the shared skeleton. The vertex count and order never
/// change, so cloth physics and everything else in the file stay valid.
/// </summary>
public static class BodyShaper
{
    private enum Region : byte { None, Bust, Waist, Hips, Thigh, Calf, Arm, Shoulder }

    private sealed class Rig
    {
        public Region[] Region = [];
        public int[] Side = [];           // 0 left, 1 right (center bones: 0)
        public Vector3 Lung, Spine, Hip;
        public float BustY;
        public bool HasBust, HasWaist, HasHips;
        public Vector3?[] Thigh = new Vector3?[2], Knee = new Vector3?[2], Foot = new Vector3?[2];
        public Vector3?[] UpperArm = new Vector3?[2], ForeArm = new Vector3?[2], Hand = new Vector3?[2];
    }

    private static Region Classify(string name, out int side)
    {
        side = name.StartsWith("R_", StringComparison.Ordinal) ? 1 : 0;
        bool sided = name.StartsWith("L_", StringComparison.Ordinal) || name.StartsWith("R_", StringComparison.Ordinal);
        if (!sided)
        {
            if (name == "C_Lung") return Region.Bust;
            if (name is "C_Spine1" or "C_Spine2" || name.StartsWith("C_Abs", StringComparison.Ordinal)) return Region.Waist;
            if (name == "C_Hip") return Region.Hips;
            return Region.None;
        }
        string n = name[2..];
        bool Has(string s) => n.Contains(s, StringComparison.Ordinal);
        bool Starts(string s) => n.StartsWith(s, StringComparison.Ordinal);
        if (Starts("Bust")) return Region.Bust;
        if (Starts("Hip") || Starts("Pelvis")) return Region.Hips;
        if (Has("Thigh") || Starts("Hamstring") || Starts("VLmuscle") || Starts("VMmuscle") || Starts("RFmuscle")) return Region.Thigh;
        if (Starts("Knee") || Starts("Shin") || Has("Calf")) return Region.Calf;
        if (Starts("UpperArm") || Starts("Arm_rotX") || Starts("Biceps") || Starts("Triceps") || Starts("Elbow") || Starts("ForeArm") || Starts("Wrist"))
            return Region.Arm;
        if (Starts("Shoulder") || Starts("Scapula") || Starts("Deltoid") || Starts("Trapezius") || Starts("Clavicle") || Has("SholderEdge") || Has("ShoulderEdge"))
            return Region.Shoulder;
        return Region.None;
    }

    private static readonly string[] StopWords = ["Hand", "Foot", "Toe", "Ankle", "Metatarsal", "Neck", "Head", "Face", "Thumb", "Index", "Middle", "Ring", "Pinky", "Finger"];

    private static bool Stops(string name) =>
        name.StartsWith("C_", StringComparison.Ordinal) || name.Equals("Root", StringComparison.OrdinalIgnoreCase)
        || StopWords.Any(x => name.Contains(x, StringComparison.Ordinal));

    /// <summary>The offset with its length capped: clothes far out from the body (a skirt hem) move like the surface below, not more.</summary>
    private static Vector3 Cap(Vector3 o, float max)
    {
        float len = o.Length();
        return len > max ? o * (max / len) : o;
    }

    private static Rig BuildRig(IReadOnlyList<Bone> bones)
    {
        var rig = new Rig { Region = new Region[bones.Count], Side = new int[bones.Count] };
        var at = new Dictionary<string, Vector3>(StringComparer.Ordinal);
        for (int i = 0; i < bones.Count; i++)
        {
            rig.Region[i] = Classify(bones[i].Name, out rig.Side[i]);
            if (Matrix4x4.Invert(bones[i].InverseBind, out var w)) at[bones[i].Name] = w.Translation;
        }
        // Clothes on simulated / helper bones (sleeves, skirts, bracelets) follow the body part they hang from: the region
        // of the nearest ancestor with one, unless the way up passes a hand, foot, the head or a main (C_) bone first
        var own = (Region[])rig.Region.Clone();
        var ownSide = (int[])rig.Side.Clone();
        for (int i = 0; i < bones.Count; i++)
        {
            if (own[i] != Region.None) continue;
            for (int b = i, guard = 0; b >= 0 && b < bones.Count && guard < 64; b = bones[b].Parent, guard++)
            {
                if (own[b] != Region.None) { rig.Region[i] = own[b]; rig.Side[i] = ownSide[b]; break; }
                if (Stops(bones[b].Name)) break;
            }
        }
        Vector3? P(string n) => at.TryGetValue(n, out var v) ? v : null;
        if (P("C_Lung") is { } lung && P("C_Neck") is { } neck) { rig.Lung = lung; rig.BustY = (2 * lung.Y + neck.Y) / 3; rig.HasBust = true; }
        if ((P("C_Spine1") ?? P("C_Spine2")) is { } spine) { rig.Spine = spine; rig.HasWaist = true; }
        if (P("C_Hip") is { } hip) { rig.Hip = hip; rig.HasHips = true; }
        for (int s = 0; s < 2; s++)
        {
            string x = s == 0 ? "L_" : "R_";
            rig.Thigh[s] = P(x + "Thigh"); rig.Knee[s] = P(x + "Knee"); rig.Foot[s] = P(x + "Foot");
            rig.UpperArm[s] = P(x + "UpperArm"); rig.ForeArm[s] = P(x + "ForeArm"); rig.Hand[s] = P(x + "Hand");
        }
        return rig;
    }

    private static Vector3 Closest(Vector3 p, Vector3 a, Vector3 b)
    {
        var ab = b - a;
        float len2 = ab.LengthSquared();
        if (len2 < 1e-10f) return a;
        return a + ab * Math.Clamp(Vector3.Dot(p - a, ab) / len2, 0f, 1f);
    }

    /// <summary>How far one vertex moves. <paramref name="bone"/>/<paramref name="weight"/>: its skin influences (skeleton bones).</summary>
    private static Vector3 Displace(Rig rig, BodyShape s, Vector3 p, ReadOnlySpan<int> bone, ReadOnlySpan<float> weight)
    {
        Span<float> w = stackalloc float[16];   // region * 2 + side
        for (int k = 0; k < bone.Length; k++)
        {
            int b = bone[k];
            if (weight[k] <= 0 || b < 0 || b >= rig.Region.Length || rig.Region[b] == Region.None) continue;
            w[(int)rig.Region[b] * 2 + rig.Side[b]] += weight[k];
        }
        var d = Vector3.Zero;

        float bust = MathF.Min(1f, w[(int)Region.Bust * 2 + 0]) + MathF.Min(1f, w[(int)Region.Bust * 2 + 1]);
        if (bust > 0 && rig.HasBust && s.Bust != 1)
            d += Cap(new Vector3(0.35f * p.X, 0.35f * (p.Y - rig.BustY), MathF.Max(0, p.Z - rig.Lung.Z)), 0.2f) * ((s.Bust - 1) * MathF.Min(1, bust));
        float waist = MathF.Min(1f, w[(int)Region.Waist * 2 + 0]);
        if (waist > 0 && rig.HasWaist && s.Waist != 1)
            d += Cap(new Vector3(p.X - rig.Spine.X, 0, p.Z - rig.Spine.Z), 0.18f) * ((s.Waist - 1) * waist);
        float hips = MathF.Min(1, MathF.Min(1f, w[(int)Region.Hips * 2 + 0]) + MathF.Min(1f, w[(int)Region.Hips * 2 + 1]));
        if (hips > 0 && rig.HasHips && s.Hips != 1)
            d += Cap(new Vector3(p.X - rig.Hip.X, 0, p.Z - rig.Hip.Z), 0.22f) * ((s.Hips - 1) * hips);

        for (int side = 0; side < 2; side++)
        {
            float t = MathF.Min(1f, w[(int)Region.Thigh * 2 + side]);
            if (t > 0 && s.Thighs != 1 && rig.Thigh[side] is { } th && rig.Knee[side] is { } kn)
                d += Cap(p - Closest(p, th, kn), 0.12f) * ((s.Thighs - 1) * t);
            float c = MathF.Min(1f, w[(int)Region.Calf * 2 + side]);
            if (c > 0 && s.Calves != 1 && rig.Knee[side] is { } kn2 && rig.Foot[side] is { } ft)
                d += Cap(p - Closest(p, kn2, ft), 0.09f) * ((s.Calves - 1) * c);
            float a = MathF.Min(1f, w[(int)Region.Arm * 2 + side]);
            if (a > 0 && s.Arms != 1 && rig.UpperArm[side] is { } ua && rig.ForeArm[side] is { } fa)
            {
                var q = Closest(p, ua, fa);
                if (rig.Hand[side] is { } hd)
                {
                    var q2 = Closest(p, fa, hd);
                    if (Vector3.DistanceSquared(p, q2) < Vector3.DistanceSquared(p, q)) q = q2;
                }
                d += Cap(p - q, 0.08f) * ((s.Arms - 1) * a);
            }
            float sh = MathF.Min(1f, w[(int)Region.Shoulder * 2 + side]);
            if (sh > 0 && s.Shoulders != 1 && rig.UpperArm[side] is { } joint)
            {
                // around the shoulder joint, but never toward the neck
                var o = p - joint;
                o.X = side == 0 ? MathF.Max(0, o.X) : MathF.Min(0, o.X);
                if (side == 0 ? joint.X < 0 : joint.X > 0) o.X = 0;   // unexpected skeleton orientation: no sideways push
                d += Cap(o, 0.15f) * ((s.Shoulders - 1) * sh);
            }
        }
        return d;
    }

    /// <summary>The mesh's vertex positions with the shape applied (all <see cref="MeshData.VertexCount"/> vertices), or null when nothing moves.</summary>
    public static float[]? Shape(MeshData m, BodyShape s)
    {
        if (s.IsNeutral || m.BoneIndices is null || m.BoneWeights is null || m.Bones.Count == 0) return null;
        var rig = BuildRig(m.Bones);
        if (!rig.Region.Any(r => r != Region.None)) return null;
        var map = m.WeightedBoneMap;
        var result = (float[])m.Positions.Clone();
        bool any = false;
        Parallel.For(0, m.VertexCount, () => (new int[6], new float[6]), (v, _, buf) =>
        {
            var (bi, bw) = buf;
            for (int k = 0; k < 6; k++)
            {
                int slot = m.BoneIndices[v * 6 + k];
                bi[k] = slot < map.Length ? map[slot] : -1;
                bw[k] = m.BoneWeights[v * 6 + k];
            }
            var p = new Vector3(m.Positions[v * 3], m.Positions[v * 3 + 1], m.Positions[v * 3 + 2]);
            var d = Displace(rig, s, p, bi, bw);
            if (d != Vector3.Zero)
            {
                result[v * 3] += d.X; result[v * 3 + 1] += d.Y; result[v * 3 + 2] += d.Z;
                any = true;
            }
            return buf;
        }, _ => { });
        return any ? result : null;
    }

    public sealed record Result(byte[] Data, int Moved, float MaxMove);

    /// <summary>
    /// The .mesh file with the shape applied in place: every position stream (main LODs, a shadow mesh with its own
    /// vertices) moves by its own weight stream. The bounds grow by the largest move so the game doesn't cull the edges.
    /// Null when the mesh has no skin or nothing moves.
    /// </summary>
    public static Result? Apply(byte[] original, BodyShape s)
    {
        if (s.IsNeutral) return null;
        var mesh = MeshFile.Read(original);
        if (mesh.BoneIndices is null || mesh.Bones.Count == 0) return null;
        var rig = BuildRig(mesh.Bones);
        var map = mesh.WeightedBoneMap;
        var data = (byte[])original.Clone();

        long meshGroupOffset = I64(data, 16 + 16);
        long meshBufferOffset = I64(data, 16 + 56);
        long elementOffset = I64(data, meshBufferOffset);
        long vb = I64(data, meshBufferOffset + 8);
        int vertexBufferSize = (int)U32(data, meshBufferOffset + 28);
        int elementCount = U16(data, meshBufferOffset + 34);
        var elements = new List<(int type, int start)>();
        for (int i = 0; i < elementCount; i++) elements.Add((U16(data, elementOffset + i * 8L), (int)U32(data, elementOffset + i * 8L + 4)));

        int moved = 0;
        float maxMove = 0;
        Span<int> bi = stackalloc int[6];
        Span<float> bw = stackalloc float[6];
        int[] shifts = [0, 10, 20, 32, 42, 52];
        for (int e = 0; e < elements.Count; e++)
        {
            if (elements[e].type != 0) continue;
            int posStart = elements[e].start;
            int end = vertexBufferSize;
            foreach (var x in elements) if (x.start > posStart && x.start < end) end = x.start;
            int count = (end - posStart) / 12;
            int weightStart = -1;
            for (int f = e + 1; f < elements.Count && elements[f].type != 0; f++)
                if (elements[f].type == 4) { weightStart = elements[f].start; break; }
            if (weightStart < 0 || weightStart + count * 16L > vertexBufferSize) continue;
            for (int v = 0; v < count; v++)
            {
                long wo = vb + weightStart + v * 16L;
                ulong packed = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan((int)wo));
                for (int k = 0; k < 6; k++)
                {
                    int slot = (int)((packed >> shifts[k]) & 0x3FF);
                    bi[k] = slot < map.Length ? map[slot] : -1;
                    bw[k] = data[wo + 8 + k] / 255f;
                }
                long po = vb + posStart + v * 12L;
                var p = new Vector3(F32(data, po), F32(data, po + 4), F32(data, po + 8));
                var d = Displace(rig, s, p, bi, bw);
                if (d == Vector3.Zero) continue;
                p += d;
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan((int)po), p.X);
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan((int)po + 4), p.Y);
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan((int)po + 8), p.Z);
                moved++;
                maxMove = MathF.Max(maxMove, d.Length());
            }
        }
        if (moved == 0) return null;

        // Bounding sphere (center + radius) and box (min, max as vec4) after the LOD counts
        if (meshGroupOffset > 0 && meshGroupOffset + 56 <= data.Length && maxMove > 0)
        {
            long sphere = meshGroupOffset + 8, box = meshGroupOffset + 24;
            Add(sphere + 12, maxMove);
            for (int i = 0; i < 3; i++) { Add(box + i * 4, -maxMove); Add(box + 16 + i * 4, maxMove); }
        }
        return new Result(data, moved, maxMove);

        void Add(long o, float v) => BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan((int)o), F32(data, o) + v);
    }

    private static long I64(byte[] d, long o) => BinaryPrimitives.ReadInt64LittleEndian(d.AsSpan((int)o));
    private static uint U32(byte[] d, long o) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan((int)o));
    private static ushort U16(byte[] d, long o) => BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan((int)o));
    private static float F32(byte[] d, long o) => BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan((int)o));
}
