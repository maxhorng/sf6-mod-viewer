using System.Numerics;
using SF6Viewer.Formats.Mesh;

namespace SF6Viewer.App.Editing;

/// <summary>Per-piece deformation settings used during Outfit Fusion to prevent body/cloth clipping.</summary>
public sealed class PieceDeformSettings
{
    /// <summary>Uniform push along welded vertex normals, in millimeters (-10 .. +30 mm).</summary>
    public float InflateMm { get; set; }
    /// <summary>Axis offsets in millimeters (e.g. nudge a collar or skirt up/down/forward/back).</summary>
    public Vector3 OffsetMm { get; set; }
    /// <summary>When true, automatically pushes cloth vertices outside the selected body submeshes.</summary>
    public bool AutoAntiClip { get; set; }
    /// <summary>Target safety clearance outside the body surface for AutoAntiClip, in millimeters (default 3.0 mm).</summary>
    public float ClearanceMm { get; set; } = 3.0f;
    /// <summary>Maximum penetration depth searched when pushing vertices out of the body, in millimeters (default 55 mm).</summary>
    public float MaxDepthMm { get; set; } = 55.0f;
    /// <summary>Number of Laplacian smoothing passes around pushed-out vertices (default 4).</summary>
    public int SmoothPasses { get; set; } = 4;

    public bool HasAnyEffect =>
        MathF.Abs(InflateMm) > 0.001f
        || OffsetMm.LengthSquared() > 0.0001f
        || AutoAntiClip;

    public PieceDeformSettings Clone() => new()
    {
        InflateMm = InflateMm,
        OffsetMm = OffsetMm,
        AutoAntiClip = AutoAntiClip,
        ClearanceMm = ClearanceMm,
        MaxDepthMm = MaxDepthMm,
        SmoothPasses = SmoothPasses,
    };
}

/// <summary>
/// Fast bind-pose mesh deformation for Outfit Fusion:
///   - Seam-safe normal inflation (welds coincident UV-seam vertices so seams never crack)
///   - Spatial-hash-accelerated Auto Anti-Clipping (shrinkwraps penetrating cloth vertices outside body triangles)
///   - Topology-aware displacement smoothing with push-floor clamping so peaks stay outside the body
/// </summary>
public static class MeshDeformer
{
    /// <summary>Spatial index over one or more body submeshes for fast closest-point queries.</summary>
    public sealed class BodyCollider
    {
        private const float CellSize = 0.025f; // 2.5 cm cells
        private const float InvCell = 1f / CellSize;

        private readonly Vector3[] _a, _b, _c;
        private readonly Vector3[] _na, _nb, _nc;
        private readonly Vector3[] _faceNorm;
        private readonly Dictionary<long, List<int>> _grid = new();
        public int TriangleCount => _a.Length;

        public BodyCollider(IEnumerable<(MeshData mesh, int subMeshIndex)> bodyPieces)
        {
            var la = new List<Vector3>();
            var lb = new List<Vector3>();
            var lc = new List<Vector3>();
            var lna = new List<Vector3>();
            var lnb = new List<Vector3>();
            var lnc = new List<Vector3>();
            var lfn = new List<Vector3>();

            foreach (var (mesh, smIdx) in bodyPieces)
            {
                if (smIdx < 0 || smIdx >= mesh.SubMeshes.Count) continue;
                var sm = mesh.SubMeshes[smIdx];
                for (int k = 0; k + 2 < sm.IndexCount; k += 3)
                {
                    int i0 = (int)mesh.Indices[sm.IndexStart + k];
                    int i1 = (int)mesh.Indices[sm.IndexStart + k + 1];
                    int i2 = (int)mesh.Indices[sm.IndexStart + k + 2];
                    var p0 = ReadVec3(mesh.Positions, i0);
                    var p1 = ReadVec3(mesh.Positions, i1);
                    var p2 = ReadVec3(mesh.Positions, i2);
                    var cross = Vector3.Cross(p1 - p0, p2 - p0);
                    if (cross.LengthSquared() < 1e-12f) continue;

                    var fn = Vector3.Normalize(cross);
                    var n0 = SafeNormalize(ReadVec3(mesh.Normals, i0), fn);
                    var n1 = SafeNormalize(ReadVec3(mesh.Normals, i1), fn);
                    var n2 = SafeNormalize(ReadVec3(mesh.Normals, i2), fn);
                    // Ensure face normal agrees with vertex normals' average outward direction
                    if (Vector3.Dot(fn, n0 + n1 + n2) < 0) fn = -fn;

                    int triIdx = la.Count;
                    la.Add(p0); lb.Add(p1); lc.Add(p2);
                    lna.Add(n0); lnb.Add(n1); lnc.Add(n2);
                    lfn.Add(fn);

                    var mn = Vector3.Min(p0, Vector3.Min(p1, p2));
                    var mx = Vector3.Max(p0, Vector3.Max(p1, p2));
                    int x0 = Cell(mn.X), y0 = Cell(mn.Y), z0 = Cell(mn.Z);
                    int x1 = Cell(mx.X), y1 = Cell(mx.Y), z1 = Cell(mx.Z);
                    for (int x = x0; x <= x1; x++)
                        for (int y = y0; y <= y1; y++)
                            for (int z = z0; z <= z1; z++)
                            {
                                long key = PackCell(x, y, z);
                                if (!_grid.TryGetValue(key, out var list)) _grid[key] = list = new List<int>(8);
                                list.Add(triIdx);
                            }
                }
            }

            _a = la.ToArray(); _b = lb.ToArray(); _c = lc.ToArray();
            _na = lna.ToArray(); _nb = lnb.ToArray(); _nc = lnc.ToArray();
            _faceNorm = lfn.ToArray();
        }

        public bool FindClosest(Vector3 p, float maxDist, out Vector3 closest, out Vector3 normal, out float distSq)
        {
            closest = default;
            normal = Vector3.UnitY;
            distSq = maxDist * maxDist;
            if (_a.Length == 0) return false;

            int r = Math.Clamp((int)MathF.Ceiling(maxDist * InvCell), 1, 6);
            int cx = Cell(p.X), cy = Cell(p.Y), cz = Cell(p.Z);
            bool found = false;
            var visited = new HashSet<int>();

            for (int x = cx - r; x <= cx + r; x++)
                for (int y = cy - r; y <= cy + r; y++)
                    for (int z = cz - r; z <= cz + r; z++)
                    {
                        if (!_grid.TryGetValue(PackCell(x, y, z), out var tris)) continue;
                        for (int ti = 0; ti < tris.Count; ti++)
                        {
                            int t = tris[ti];
                            if (!visited.Add(t)) continue;
                            var q = ClosestPointOnTriangle(p, _a[t], _b[t], _c[t], out float u, out float v, out float w);
                            float d2 = Vector3.DistanceSquared(p, q);
                            if (d2 < distSq)
                            {
                                distSq = d2;
                                closest = q;
                                normal = SafeNormalize(_na[t] * u + _nb[t] * v + _nc[t] * w, _faceNorm[t]);
                                found = true;
                            }
                        }
                    }

            return found;
        }

        private static int Cell(float v) => (int)MathF.Floor(v * InvCell);
        private static long PackCell(int x, int y, int z) =>
            ((long)(x + 0x100000) << 42) | ((long)(y + 0x100000) << 21) | (long)(z + 0x100000);
    }

    /// <summary>
    /// Applies deformation to the specified submesh indices of <paramref name="mesh"/>, returning cloned
    /// Positions and Normals arrays (leaving <paramref name="mesh"/> untouched).
    /// </summary>
    public static (float[] positions, float[] normals, int pushedVertices) DeformSubMeshes(
        MeshData mesh, IReadOnlyList<int> subMeshIndices, PieceDeformSettings settings, BodyCollider? bodyCollider)
    {
        var outPos = (float[])mesh.Positions.Clone();
        var outNorm = (float[])mesh.Normals.Clone();
        if (!settings.HasAnyEffect || subMeshIndices.Count == 0)
            return (outPos, outNorm, 0);

        // 1. Gather unique raw vertices belonging to the target submeshes, and weld coincident UV-seam vertices
        var rawVerts = new HashSet<int>();
        var triangles = new List<(int a, int b, int c)>();
        foreach (int smIdx in subMeshIndices)
        {
            if (smIdx < 0 || smIdx >= mesh.SubMeshes.Count) continue;
            var sm = mesh.SubMeshes[smIdx];
            for (int k = 0; k + 2 < sm.IndexCount; k += 3)
            {
                int i0 = (int)mesh.Indices[sm.IndexStart + k];
                int i1 = (int)mesh.Indices[sm.IndexStart + k + 1];
                int i2 = (int)mesh.Indices[sm.IndexStart + k + 2];
                rawVerts.Add(i0); rawVerts.Add(i1); rawVerts.Add(i2);
                triangles.Add((i0, i1, i2));
            }
        }
        if (rawVerts.Count == 0) return (outPos, outNorm, 0);

        var weldIndexOfRaw = new Dictionary<int, int>(rawVerts.Count);
        var weldByPosKey = new Dictionary<(int, int, int), int>(rawVerts.Count);
        var weldPositions = new List<Vector3>(rawVerts.Count);
        var weldNormalSums = new List<Vector3>(rawVerts.Count);

        foreach (int v in rawVerts)
        {
            var p = ReadVec3(mesh.Positions, v);
            var n = ReadVec3(mesh.Normals, v);
            var key = ((int)MathF.Round(p.X * 100000f), (int)MathF.Round(p.Y * 100000f), (int)MathF.Round(p.Z * 100000f));
            if (!weldByPosKey.TryGetValue(key, out int wIdx))
            {
                wIdx = weldPositions.Count;
                weldByPosKey[key] = wIdx;
                weldPositions.Add(p);
                weldNormalSums.Add(n);
            }
            else
            {
                weldNormalSums[wIdx] += n;
            }
            weldIndexOfRaw[v] = wIdx;
        }

        int wCount = weldPositions.Count;
        var weldNormals = new Vector3[wCount];
        for (int i = 0; i < wCount; i++)
            weldNormals[i] = SafeNormalize(weldNormalSums[i], Vector3.UnitY);

        // 2. Apply uniform offset + normal inflate
        var offsetM = settings.OffsetMm * 0.001f;
        float inflateM = settings.InflateMm * 0.001f;
        var currentPos = new Vector3[wCount];
        for (int i = 0; i < wCount; i++)
            currentPos[i] = weldPositions[i] + offsetM + weldNormals[i] * inflateM;

        // 3. Auto Anti-Clipping push-out against body collider
        int pushedCount = 0;
        if (settings.AutoAntiClip && bodyCollider is { TriangleCount: > 0 })
        {
            float marginM = Math.Clamp(settings.ClearanceMm, 0f, 200f) * 0.001f;
            float maxDepthM = Math.Clamp(settings.MaxDepthMm, 5f, 500f) * 0.001f;

            var pushVec = new Vector3[wCount];
            var pushDir = new Vector3[wCount];
            var minPushMag = new float[wCount];

            // Parallel query across welded vertices (BodyCollider is read-only)
            Parallel.For(0, wCount, i =>
            {
                var p = currentPos[i];
                if (!bodyCollider.FindClosest(p, maxDepthM, out var q, out var bn, out _)) return;
                float signedDist = Vector3.Dot(p - q, bn);
                if (signedDist >= marginM) return;
                if (signedDist < -maxDepthM) return;
                // Avoid pulling opposite-side external cloth that happens to be near another limb
                if (signedDist > 0f && Vector3.Dot(weldNormals[i], bn) < -0.45f) return;

                float push = marginM - signedDist;
                pushDir[i] = bn;
                minPushMag[i] = push;
                pushVec[i] = bn * push;
                Interlocked.Increment(ref pushedCount);
            });

            if (pushedCount > 0)
            {
                // Build welded adjacency for smooth transition around pushed areas
                int passes = Math.Clamp(settings.SmoothPasses, 0, 12);
                if (passes > 0)
                {
                    var adj = new HashSet<int>[wCount];
                    for (int i = 0; i < wCount; i++) adj[i] = [];
                    foreach (var (a, b, c) in triangles)
                    {
                        int wa = weldIndexOfRaw[a], wb = weldIndexOfRaw[b], wc = weldIndexOfRaw[c];
                        if (wa != wb) { adj[wa].Add(wb); adj[wb].Add(wa); }
                        if (wb != wc) { adj[wb].Add(wc); adj[wc].Add(wb); }
                        if (wc != wa) { adj[wc].Add(wa); adj[wa].Add(wc); }
                    }

                    var next = new Vector3[wCount];
                    for (int pass = 0; pass < passes; pass++)
                    {
                        for (int i = 0; i < wCount; i++)
                        {
                            var nbrs = adj[i];
                            if (nbrs.Count == 0) { next[i] = pushVec[i]; continue; }
                            var sum = pushVec[i] * 2f;
                            foreach (int nb in nbrs) sum += pushVec[nb];
                            var avg = sum / (nbrs.Count + 2f);

                            // Keep penetrating vertices at or above their required clearance floor
                            if (minPushMag[i] > 0f)
                            {
                                float proj = Vector3.Dot(avg, pushDir[i]);
                                if (proj < minPushMag[i])
                                    avg += pushDir[i] * (minPushMag[i] - proj);
                            }
                            next[i] = avg;
                        }
                        (pushVec, next) = (next, pushVec);
                    }
                }

                for (int i = 0; i < wCount; i++)
                    currentPos[i] += pushVec[i];
            }
        }

        // 4. Write deformed positions back to raw vertices
        foreach (int v in rawVerts)
        {
            var p = currentPos[weldIndexOfRaw[v]];
            outPos[v * 3] = p.X;
            outPos[v * 3 + 1] = p.Y;
            outPos[v * 3 + 2] = p.Z;
        }

        // 5. Recompute welded normals when AutoAntiClip deformed the silhouette so shading follows the new shape
        if (pushedCount > 0)
        {
            var accum = new Vector3[wCount];
            foreach (var (a, b, c) in triangles)
            {
                int wa = weldIndexOfRaw[a], wb = weldIndexOfRaw[b], wc = weldIndexOfRaw[c];
                var cross = Vector3.Cross(currentPos[wb] - currentPos[wa], currentPos[wc] - currentPos[wa]);
                if (cross.LengthSquared() < 1e-12f) continue;
                accum[wa] += cross; accum[wb] += cross; accum[wc] += cross;
            }
            for (int i = 0; i < wCount; i++)
            {
                if (accum[i].LengthSquared() > 1e-12f)
                {
                    var nn = Vector3.Normalize(accum[i]);
                    if (Vector3.Dot(nn, weldNormals[i]) < 0) nn = -nn;
                    weldNormals[i] = nn;
                }
            }
            foreach (int v in rawVerts)
            {
                // Blend updated smooth normal with original to preserve hard creases where untouched
                var orig = ReadVec3(mesh.Normals, v);
                var upd = weldNormals[weldIndexOfRaw[v]];
                var n = SafeNormalize(Vector3.Lerp(orig, upd, 0.75f), orig);
                outNorm[v * 3] = n.X; outNorm[v * 3 + 1] = n.Y; outNorm[v * 3 + 2] = n.Z;
            }
        }

        return (outPos, outNorm, pushedCount);
    }

    private static Vector3 ReadVec3(float[] arr, int v) => new(arr[v * 3], arr[v * 3 + 1], arr[v * 3 + 2]);

    private static Vector3 SafeNormalize(Vector3 v, Vector3 fallback)
    {
        float lenSq = v.LengthSquared();
        return lenSq > 1e-12f ? v / MathF.Sqrt(lenSq) : fallback;
    }

    /// <summary>Exact closest point on triangle (a,b,c) with barycentric coordinates (u,v,w), Ericson Real-Time Collision Detection.</summary>
    private static Vector3 ClosestPointOnTriangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c, out float u, out float v, out float w)
    {
        var ab = b - a;
        var ac = c - a;
        var ap = p - a;
        float d1 = Vector3.Dot(ab, ap);
        float d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0f && d2 <= 0f) { u = 1; v = 0; w = 0; return a; }

        var bp = p - b;
        float d3 = Vector3.Dot(ab, bp);
        float d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0f && d4 <= d3) { u = 0; v = 1; w = 0; return b; }

        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0f && d1 >= 0f && d3 <= 0f)
        {
            v = d1 / (d1 - d3); u = 1f - v; w = 0;
            return a + ab * v;
        }

        var cp = p - c;
        float d5 = Vector3.Dot(ab, cp);
        float d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0f && d5 <= d6) { u = 0; v = 0; w = 1; return c; }

        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0f && d2 >= 0f && d6 <= 0f)
        {
            w = d2 / (d2 - d6); u = 1f - w; v = 0;
            return a + ac * w;
        }

        float va = d3 * d6 - d5 * d4;
        if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
        {
            float t = (d4 - d3) / ((d4 - d3) + (d5 - d6));
            u = 0; v = 1f - t; w = t;
            return b + (c - b) * t;
        }

        float denom = 1f / (va + vb + vc);
        v = vb * denom;
        w = vc * denom;
        u = 1f - v - w;
        return a + ab * v + ac * w;
    }
}
