using System.Numerics;
using SF6Viewer.App.Rendering;

namespace SF6Viewer.App.Editing;

/// <summary>
/// Paint mode's airbrush: a soft round spray on the screen, painted into each material's <see cref="PaintLayer"/>.
/// Every visible triangle under the brush is filled in its UV space; each texel's screen position (interpolated from
/// the triangle's corners in the pose on screen) gives its distance from the brush center, so the spray lands where
/// the mouse is, round on screen, whatever the UV layout. A depth buffer over the brush keeps it on the surface in front.
/// </summary>
public static class PaintBrush
{
    /// <summary>Spray settings: color is sRGB 0..1; strength is how much of the brush is laid on in this dab (0..1);
    /// opacity the most coverage the paint builds up to; hardness 0 = soft edge, 1 = hard edge</summary>
    public readonly record struct Spray(Vector3 Color, float Strength, float Opacity, float Hardness, bool Erase, float DepthRange, bool ClothesOnly);

    /// <returns>Material keys whose layers changed</returns>
    public static List<string> Dab(ModelRenderer model, Matrix4x4 viewProj, Vector2 mouse, Vector2 screen, float radius, Spray s,
        Func<GpuPart, CpuMaterial, bool> canPaint, Func<string, bool, PaintLayer?> layerFor)
    {
        var changed = new List<string>();
        if (s.Strength <= 0 || radius <= 0) return changed;
        var (depth, size, origin, projected) = EraseBrush.DepthAround(model, viewProj, mouse, screen, radius);
        float r2 = radius * radius;
        // Per layer: strongest brush value at each texel this dab (triangles share edges; a texel is sprayed once)
        var perLayer = new Dictionary<string, (PaintLayer layer, Dictionary<int, float> hits)>();

        foreach (var (part, scr, triMat) in projected)
        {
            var m = part.Mesh;
            var idx = m.Indices;
            var uv = m.Uv0;
            for (int t = 0; t < idx.Length / 3; t++)
            {
                int d = triMat[t];
                if (d < 0 || part.Erased.Contains(t)) continue;
                var (_, _, mat, group) = part.Draws[d];
                if (mat.Hidden || part.HiddenGroups.Contains(group) || s.ClothesOnly && mat.Skin) continue;
                int i0 = (int)idx[t * 3], i1 = (int)idx[t * 3 + 1], i2 = (int)idx[t * 3 + 2];
                if (i0 >= scr.Length || i1 >= scr.Length || i2 >= scr.Length) continue;
                var a = scr[i0]; var b = scr[i1]; var c = scr[i2];
                if (a.Z <= 0 || b.Z <= 0 || c.Z <= 0) continue;
                // Screen bounds against the brush circle
                float minX = MathF.Min(a.X, MathF.Min(b.X, c.X)), maxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
                float minY = MathF.Min(a.Y, MathF.Min(b.Y, c.Y)), maxY = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
                float cx = Math.Clamp(mouse.X, minX, maxX), cy = Math.Clamp(mouse.Y, minY, maxY);
                if ((cx - mouse.X) * (cx - mouse.X) + (cy - mouse.Y) * (cy - mouse.Y) > r2) continue;
                if (!canPaint(part, mat)) continue;
                string key = MaterialEditStore.MaterialKey(part.Label, mat.Name);
                if (!perLayer.TryGetValue(key, out var entry))
                {
                    if (layerFor(key, !s.Erase) is not { } layer) continue;
                    perLayer[key] = entry = (layer, new Dictionary<int, float>());
                }
                FillTriangle(entry.layer, entry.hits, uv, i0, i1, i2, a, b, c, mouse, radius, s, depth, size, origin);
            }
        }

        var col = new Vector3(s.Color.X, s.Color.Y, s.Color.Z) * 255f;
        foreach (var (key, (layer, hits)) in perLayer)
        {
            if (hits.Count == 0) continue;
            var px = layer.Rgba;
            int n = layer.Size, x0 = n, y0 = n, x1 = -1, y1 = -1;
            foreach (var (i, f) in hits)
            {
                float k = f * s.Strength;
                int o = i * 4;
                float aOld = px[o + 3] / 255f;
                if (s.Erase)
                {
                    px[o + 3] = (byte)MathF.Round(aOld * (1 - k) * 255f);
                }
                else
                {
                    float target = MathF.Max(aOld, s.Opacity);
                    float aNew = aOld + (target - aOld) * k;
                    // The new color is laid over what is there in proportion to this dab
                    float w = aNew > 1e-5f ? Math.Clamp(k * target / aNew, 0, 1) : 1;
                    if (aOld <= 1e-5f) w = 1;
                    px[o] = (byte)MathF.Round(px[o] + (col.X - px[o]) * w);
                    px[o + 1] = (byte)MathF.Round(px[o + 1] + (col.Y - px[o + 1]) * w);
                    px[o + 2] = (byte)MathF.Round(px[o + 2] + (col.Z - px[o + 2]) * w);
                    byte na = (byte)Math.Clamp(MathF.Round(aNew * 255f), 0, 255);
                    // Always move at least one step while spraying, so low strengths still reach the target
                    if (na == px[o + 3] && aNew < target - 1e-4f) na++;
                    px[o + 3] = na;
                }
                int x = i % n, y = i / n;
                x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
            }
            layer.MarkDirty(x0, y0, x1, y1);
            changed.Add(key);
        }
        return changed;
    }

    /// <summary>The brush strength at each texel of one triangle (with a one-texel rim, so UV seams don't show a gap).</summary>
    private static void FillTriangle(PaintLayer layer, Dictionary<int, float> hits, float[] uv, int i0, int i1, int i2,
        Vector3 a, Vector3 b, Vector3 c, Vector2 mouse, float radius, Spray s, float[] depth, int size, Vector2 origin)
    {
        int n = layer.Size;
        var p0 = new Vector2(uv[i0 * 2] * n, uv[i0 * 2 + 1] * n);
        var p1 = new Vector2(uv[i1 * 2] * n, uv[i1 * 2 + 1] * n);
        var p2 = new Vector2(uv[i2 * 2] * n, uv[i2 * 2 + 1] * n);
        float area = (p1.X - p0.X) * (p2.Y - p0.Y) - (p2.X - p0.X) * (p1.Y - p0.Y);
        if (MathF.Abs(area) < 1e-6f || float.IsNaN(area)) return;
        float minX = MathF.Min(p0.X, MathF.Min(p1.X, p2.X)) - 1, maxX = MathF.Max(p0.X, MathF.Max(p1.X, p2.X)) + 1;
        float minY = MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y)) - 1, maxY = MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y)) + 1;
        if (maxX - minX > n * 2 || maxY - minY > n * 2) return;
        // Collapsed on screen (seen edge-on, or squashed away by a mod): nothing to spray
        float screenArea = MathF.Abs((b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y));
        if (screenArea < 1e-4f) return;
        // One texel outside each edge, in barycentric units (distance / altitude)
        float l0 = Vector2.Distance(p1, p2), l1 = Vector2.Distance(p2, p0), l2 = Vector2.Distance(p0, p1);
        float absA = MathF.Abs(area);
        float m0 = -l0 / absA, m1 = -l1 / absA, m2 = -l2 / absA;
        float hard = Math.Clamp(s.Hardness, 0, 0.98f);
        float invR = 1f / radius;
        for (int y = (int)MathF.Floor(minY); y <= (int)MathF.Ceiling(maxY); y++)
            for (int x = (int)MathF.Floor(minX); x <= (int)MathF.Ceiling(maxX); x++)
            {
                var p = new Vector2(x + 0.5f, y + 0.5f);
                float b0 = ((p1.X - p.X) * (p2.Y - p.Y) - (p2.X - p.X) * (p1.Y - p.Y)) / area;
                float b1 = ((p2.X - p.X) * (p0.Y - p.Y) - (p0.X - p.X) * (p2.Y - p.Y)) / area;
                float b2 = 1 - b0 - b1;
                if (b0 < m0 || b1 < m1 || b2 < m2) continue;
                // Outside the triangle (the rim): its nearest point inside stands for it
                if (b0 < 0 || b1 < 0 || b2 < 0)
                {
                    b0 = MathF.Max(b0, 0); b1 = MathF.Max(b1, 0); b2 = MathF.Max(b2, 0);
                    float sum = b0 + b1 + b2; b0 /= sum; b1 /= sum; b2 /= sum;
                }
                var q = a * b0 + b * b1 + c * b2;
                float dist = Vector2.Distance(new Vector2(q.X, q.Y), mouse) * invR;
                if (dist >= 1) continue;
                float front = EraseBrush.NearestAround(depth, size, origin, EraseBrush.Cell, q, 1);
                if (front != float.MaxValue && q.Z > front + s.DepthRange) continue;
                float f = dist <= hard ? 1 : 1 - SmoothStep((dist - hard) / (1 - hard));
                if (f <= 0) continue;
                int wx = ((x % n) + n) % n, wy = ((y % n) + n) % n, i = wy * n + wx;
                if (!hits.TryGetValue(i, out var old) || f > old) hits[i] = f;
            }
    }

    private static float SmoothStep(float t) { t = Math.Clamp(t, 0, 1); return t * t * (3 - 2 * t); }
}
