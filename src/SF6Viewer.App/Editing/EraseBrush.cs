using System.Numerics;
using SF6Viewer.App.Rendering;

namespace SF6Viewer.App.Editing;

/// <summary>
/// Erase mode's round brush: finds the triangles under the mouse in the pose on screen. The vertices are skinned on the
/// CPU exactly like the shader does, projected to the screen, and a triangle is taken when its center is inside the
/// brush circle and it is visible there (within a depth range behind the nearest surface at that spot, from a small
/// depth buffer over the brush), so the brush doesn't reach through to the back of the body.
/// </summary>
public static class EraseBrush
{
    public sealed record Hit(GpuPart Part, List<int> Triangles);

    /// <param name="mouse">Mouse position in window pixels (ImGui's coordinates)</param>
    /// <param name="screen">Window size in the same pixels</param>
    /// <param name="depthRange">How far behind the front surface the brush still reaches (meters)</param>
    /// <param name="restore">Pick erased triangles (to put back) instead of visible ones</param>
    public static List<Hit> Pick(ModelRenderer model, Matrix4x4 viewProj, Vector2 mouse, Vector2 screen, float radius,
        float depthRange, bool clothesOnly, bool restore, Func<GpuPart, bool> canEdit, Func<GpuPart, CpuMaterial, bool>? locked = null)
    {
        var (depth, size, origin, projected) = DepthAround(model, viewProj, mouse, screen, radius);
        var hits = new List<Hit>();
        float r2 = radius * radius;
        foreach (var (part, scr, triMat) in projected)
        {
            if (!canEdit(part)) continue;
            var idx = part.Mesh.Indices;
            var tris = new List<int>();
            for (int t = 0; t < idx.Length / 3; t++)
            {
                int d = triMat[t];
                if (d < 0 || part.Erased.Contains(t) != restore) continue;
                var (_, _, mat, group) = part.Draws[d];
                if (mat.Hidden || part.HiddenGroups.Contains(group) || clothesOnly && mat.Skin) continue;
                if (!restore && locked is not null && locked(part, mat)) continue;   // locked: the brush leaves it alone
                var a = scr[idx[t * 3]]; var b = scr[idx[t * 3 + 1]]; var c = scr[idx[t * 3 + 2]];
                if (a.Z <= 0 || b.Z <= 0 || c.Z <= 0) continue;
                var center = (a + b + c) / 3f;
                if (Vector2.DistanceSquared(new Vector2(center.X, center.Y), mouse) > r2) continue;
                // Put back: erased triangles aren't in the depth buffer, compare with what is drawn around them
                float front = NearestAround(depth, size, origin, Cell, center, restore ? 2 : 1);
                if (front == float.MaxValue || center.Z <= front + depthRange) tris.Add(t);
            }
            if (tris.Count > 0) hits.Add(new Hit(part, tris));
        }
        if (Environment.GetEnvironmentVariable("SF6_ERASE_DEBUG") is not null)
            Console.WriteLine($"brush: mouse={mouse} radius={radius} picked={hits.Sum(h => h.Triangles.Count)}");
        return hits;
    }

    internal const float Cell = 2f;

    /// <summary>
    /// A small depth buffer over the brush square (<see cref="Cell"/> px cells): the nearest drawn surface at every spot, so
    /// a brush takes what is visible there (plus a depth range behind it), also on surfaces that curve away. Also the
    /// screen positions of every visible part's vertices.
    /// </summary>
    internal static (float[] depth, int size, Vector2 origin, List<(GpuPart part, Vector3[] scr, int[] triMat)> projected) DepthAround(
        ModelRenderer model, Matrix4x4 viewProj, Vector2 mouse, Vector2 screen, float radius)
    {
        int size = Math.Max(1, (int)MathF.Ceiling(radius * 2 / Cell) + 1);
        var origin = mouse - new Vector2(radius, radius);
        var depth = new float[size * size];
        Array.Fill(depth, float.MaxValue);
        var projected = new List<(GpuPart part, Vector3[] scr, int[] triMat)>();

        foreach (var part in model.Parts)
        {
            if (!part.Visible || part.Mesh is null) continue;
            var (scr, triMat) = Projected(model, part, viewProj, screen);
            projected.Add((part, scr, triMat));
            var idx = part.Mesh.Indices;
            for (int t = 0; t < idx.Length / 3; t++)
            {
                int d = triMat[t];
                if (d < 0 || part.Erased.Contains(t)) continue;
                var (_, _, mat, group) = part.Draws[d];
                if (mat.Hidden || part.HiddenGroups.Contains(group)) continue;
                var a = scr[idx[t * 3]]; var b = scr[idx[t * 3 + 1]]; var c = scr[idx[t * 3 + 2]];
                if (a.Z <= 0 || b.Z <= 0 || c.Z <= 0) continue;
                Rasterize(depth, size, origin, Cell, a, b, c);
            }
        }

        return (depth, size, origin, projected);
    }

    /// <summary>Writes the triangle's depth (clip w, interpolated on screen) into the cells whose centers it covers.</summary>
    internal static void Rasterize(float[] depth, int size, Vector2 origin, float cell, Vector3 a, Vector3 b, Vector3 c)
    {
        float minX = MathF.Min(a.X, MathF.Min(b.X, c.X)), maxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
        float minY = MathF.Min(a.Y, MathF.Min(b.Y, c.Y)), maxY = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
        int x0 = Math.Max(0, (int)MathF.Ceiling((minX - origin.X) / cell - 0.5f)), x1 = Math.Min(size - 1, (int)MathF.Floor((maxX - origin.X) / cell - 0.5f));
        int y0 = Math.Max(0, (int)MathF.Ceiling((minY - origin.Y) / cell - 0.5f)), y1 = Math.Min(size - 1, (int)MathF.Floor((maxY - origin.Y) / cell - 0.5f));
        if (x0 > x1 || y0 > y1)
        {
            // Smaller than a cell: its center stands for it
            var m = (a + b + c) / 3f;
            int cx = (int)((m.X - origin.X) / cell), cy = (int)((m.Y - origin.Y) / cell);
            if (cx >= 0 && cy >= 0 && cx < size && cy < size) depth[cy * size + cx] = MathF.Min(depth[cy * size + cx], m.Z);
            return;
        }
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                var p = origin + new Vector2((x + 0.5f) * cell, (y + 0.5f) * cell);
                if (Barycentric(p, a, b, c) is not { } w) continue;
                float z = w.X * a.Z + w.Y * b.Z + w.Z * c.Z;
                ref float dst = ref depth[y * size + x];
                if (z < dst) dst = z;
            }
    }

    /// <summary>The nearest surface in the cells around a point (a few cells, so thin gaps between triangles don't count).</summary>
    internal static float NearestAround(float[] depth, int size, Vector2 origin, float cell, Vector3 p, int reach)
    {
        int cx = (int)((p.X - origin.X) / cell), cy = (int)((p.Y - origin.Y) / cell);
        float best = float.MaxValue;
        for (int y = Math.Max(0, cy - reach); y <= Math.Min(size - 1, cy + reach); y++)
            for (int x = Math.Max(0, cx - reach); x <= Math.Min(size - 1, cx + reach); x++)
                best = MathF.Min(best, depth[y * size + x]);
        return best;
    }

    // Erase mode holds the pose still: the projection only changes with the camera (or a new pose), not every dab
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GpuPart, Cached> Cache = new();
    private sealed record Cached(Matrix4x4 ViewProj, Vector2 Screen, float PoseKey, Vector3[] Scr, int[] TriMat);

    internal static (Vector3[] scr, int[] triMat) Projected(ModelRenderer model, GpuPart part, Matrix4x4 viewProj, Vector2 screen)
    {
        float poseKey = 0;
        if (model.SkinMatrices(part) is { } skin)
            for (int j = 0; j < skin.Length; j++) poseKey += skin[j].M41 * (j + 1) + skin[j].M42 * 0.37f + skin[j].M43 * 0.71f + skin[j].M11;
        if (Cache.TryGetValue(part, out var c) && c.ViewProj == viewProj && c.Screen == screen && c.PoseKey == poseKey) return (c.Scr, c.TriMat);
        var scr = Project(model, part, viewProj, screen);
        var triMat = c?.TriMat ?? TriangleDraws(part);
        Cache.AddOrUpdate(part, new Cached(viewProj, screen, poseKey, scr, triMat));
        return (scr, triMat);
    }

    /// <summary>Which draw (material / group) each triangle belongs to.</summary>
    private static int[] TriangleDraws(GpuPart part)
    {
        var r = new int[part.Mesh.Indices.Length / 3];
        Array.Fill(r, -1);
        for (int d = 0; d < part.Draws.Count; d++)
        {
            var (start, count, _, _) = part.Draws[d];
            for (int t = start / 3; t < (start + count) / 3 && t < r.Length; t++) r[t] = d;
        }
        return r;
    }

    /// <summary>Screen position (pixels) and view depth (clip w; 0 when behind the camera) of every vertex in the current pose.</summary>
    private static Vector3[] Project(ModelRenderer model, GpuPart part, Matrix4x4 viewProj, Vector2 screen)
    {
        var m = part.Mesh;
        uint maxIndex = m.Indices.Length > 0 ? m.Indices.Max() : 0;
        int n = (int)Math.Min(maxIndex + 1, (uint)m.VertexCount);
        var skin = model.SkinMatrices(part);
        var result = new Vector3[n];
        bool weights = skin is not null && m.BoneIndices is not null && m.BoneWeights is not null;
        Parallel.For(0, n, v =>
        {
            var pos = part.Positions;
            var p = new Vector3(pos[v * 3], pos[v * 3 + 1], pos[v * 3 + 2]);
            if (weights)
            {
                Vector3 s = Vector3.Zero; float ws = 0;
                for (int k = 0; k < 6; k++)
                {
                    float w = m.BoneWeights![v * 6 + k];
                    if (w <= 0) continue;
                    int j = m.BoneIndices![v * 6 + k];
                    if (j >= skin!.Length) continue;
                    s += Vector3.Transform(p, skin[j]) * w;
                    ws += w;
                }
                if (ws > 0) p = s / ws;
            }
            var c = Vector4.Transform(new Vector4(p, 1), viewProj);
            if (c.W <= 1e-5f) { result[v] = new Vector3(0, 0, 0); return; }
            result[v] = new Vector3((c.X / c.W * 0.5f + 0.5f) * screen.X, (0.5f - c.Y / c.W * 0.5f) * screen.Y, c.W);
        });
        return result;
    }

    internal static Vector3? Barycentric(Vector2 p, Vector3 a, Vector3 b, Vector3 c)
    {
        float d = (b.Y - c.Y) * (a.X - c.X) + (c.X - b.X) * (a.Y - c.Y);
        if (MathF.Abs(d) < 1e-9f) return null;
        float wa = ((b.Y - c.Y) * (p.X - c.X) + (c.X - b.X) * (p.Y - c.Y)) / d;
        float wb = ((c.Y - a.Y) * (p.X - c.X) + (a.X - c.X) * (p.Y - c.Y)) / d;
        float wc = 1 - wa - wb;
        return wa >= 0 && wb >= 0 && wc >= 0 ? new Vector3(wa, wb, wc) : null;
    }
}
