using System.Buffers.Binary;
using System.Numerics;

namespace SF6Viewer.Formats.Mesh;

/// <summary>
/// Removes triangles from an SF6 .mesh file in place: each erased triangle's three indices are set to the same vertex,
/// so it has no area and draws nothing. Nothing else in the file changes (vertices, weights, skeleton, blend shapes,
/// streaming info), so the mesh stays exactly what the game expects.
/// The erased triangles are given as LOD0 triangle numbers (the order <see cref="MeshFile.Read"/> lists them). The
/// lower LODs and the shadow meshes have their own triangles: each of their triangles is erased when the nearest LOD0
/// triangle of the same material is erased.
/// </summary>
public static class MeshEraser
{
    private sealed record Sub(int Material, int FaceCount, int FaceStart, int VertexStart);

    public sealed record Result(byte[] Data, int Lod0Erased, int OtherErased, int LodCount, int ShadowLodCount, long ShadowHeader = 0);

    public static Result Apply(byte[] original, IReadOnlyCollection<int> erasedLod0Triangles)
    {
        var data = (byte[])original.Clone();
        var (version, _) = MeshFile.ReadHeader(data);
        if (!MeshFile.Sf6InternalVersions.Contains(version)) throw new NotSupportedException($"Mesh internal version {version} is not supported");

        long meshGroupOffset = I64(data, 16 + 16);
        long shadowGroupOffset = I64(data, 16 + 24);
        long meshBufferOffset = I64(data, 16 + 56);
        if (meshGroupOffset == 0 || meshBufferOffset == 0) throw new InvalidDataException("Mesh has no geometry");

        // Buffers
        long elementOffset = I64(data, meshBufferOffset);
        long vertexBufferOffset = I64(data, meshBufferOffset + 8);
        int vertexBufferSize = (int)U32(data, meshBufferOffset + 28);
        int elementCount = U16(data, meshBufferOffset + 34);
        int faceBufferEnd = (int)U32(data, meshBufferOffset + 36);
        long faceBufferOffset = vertexBufferOffset + vertexBufferSize;
        int faceBufferSize = faceBufferEnd - vertexBufferSize;
        var posStarts = new List<int>();
        int posEnd = vertexBufferSize;
        for (int i = 0; i < elementCount; i++)
        {
            long e = elementOffset + i * 8L;
            if (U16(data, e) == 0) posStarts.Add((int)U32(data, e + 4));
        }
        if (posStarts.Count == 0) throw new InvalidDataException("Mesh has no position data");
        for (int i = 0; i < elementCount; i++)
        {
            int start = (int)U32(data, elementOffset + i * 8L + 4);
            if (start > posStarts[0] && start < posEnd) posEnd = start;
        }
        int vertexCount = (posEnd - posStarts[0]) / 12;
        bool index32 = data[meshGroupOffset + 6] != 0;
        int isz = index32 ? 4 : 2;

        uint ReadIndex(int idx) => index32
            ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)(faceBufferOffset + idx * 4L)))
            : BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)(faceBufferOffset + idx * 2L)));
        void WriteIndex(int idx, uint v)
        {
            if (index32) BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan((int)(faceBufferOffset + idx * 4L)), v);
            else BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan((int)(faceBufferOffset + idx * 2L)), (ushort)v);
        }
        Vector3 Pos(int posStart, long v)
        {
            long o = vertexBufferOffset + posStart + v * 12;
            if (o < 0 || o + 12 > data.Length) return new Vector3(float.NaN);
            return new Vector3(F32(data, o), F32(data, o + 4), F32(data, o + 8));
        }

        // Main LODs
        int mainLodCount = (sbyte)data[meshGroupOffset];
        long mainOffsets = I64(data, meshGroupOffset + 56);   // after counts (8), bounding sphere (16) and box (32)
        var mainLods = new List<List<Sub>>();
        for (int l = 0; l < mainLodCount; l++)
            mainLods.Add(ReadLod(data, I64(data, mainOffsets + l * 8L)));
        if (mainLods.Count == 0) throw new InvalidDataException("Mesh has no LODs");

        // LOD0: erase exactly, and remember every LOD0 triangle's center by material to match the other LODs
        var erased = new HashSet<int>(erasedLod0Triangles);
        var centers = new Dictionary<int, List<(Vector3 c, bool erased)>>();
        int tri = 0, lod0Erased = 0;
        foreach (var s in mainLods[0])
        {
            for (int f = 0; f + 2 < s.FaceCount; f += 3, tri++)
            {
                int i0 = s.FaceStart + f;
                if ((i0 + 3) * isz > faceBufferSize) continue;
                uint a = ReadIndex(i0) + (uint)s.VertexStart, b = ReadIndex(i0 + 1) + (uint)s.VertexStart, c = ReadIndex(i0 + 2) + (uint)s.VertexStart;
                bool del = erased.Contains(tri);
                if (!centers.TryGetValue(s.Material, out var list)) centers[s.Material] = list = [];
                list.Add(((Pos(posStarts[0], a) + Pos(posStarts[0], b) + Pos(posStarts[0], c)) / 3f, del));
                if (!del) continue;
                uint first = ReadIndex(i0);
                WriteIndex(i0 + 1, first);
                WriteIndex(i0 + 2, first);
                lod0Erased++;
            }
        }

        var patched = new HashSet<(int start, int count)>();
        foreach (var s in mainLods[0]) patched.Add((s.FaceStart, s.FaceCount));
        var grids = centers.ToDictionary(kv => kv.Key, kv => new CenterGrid(kv.Value));

        int other = 0;
        void Match(List<Sub> lod, int posStart)
        {
            foreach (var s in lod)
            {
                if (!patched.Add((s.FaceStart, s.FaceCount))) continue;   // shares LOD0's (or an earlier LOD's) faces
                if (!grids.TryGetValue(s.Material, out var grid) || !grid.AnyErased) continue;
                for (int f = 0; f + 2 < s.FaceCount; f += 3)
                {
                    int i0 = s.FaceStart + f;
                    if ((i0 + 3) * isz > faceBufferSize) break;
                    var c = (Pos(posStart, ReadIndex(i0) + (long)s.VertexStart) + Pos(posStart, ReadIndex(i0 + 1) + (long)s.VertexStart)
                             + Pos(posStart, ReadIndex(i0 + 2) + (long)s.VertexStart)) / 3f;
                    if (float.IsNaN(c.X) || !grid.NearestIsErased(c)) continue;
                    uint first = ReadIndex(i0);
                    WriteIndex(i0 + 1, first);
                    WriteIndex(i0 + 2, first);
                    other++;
                }
            }
        }
        for (int l = 1; l < mainLods.Count; l++) Match(mainLods[l], posStarts[0]);

        // Shadow LODs: the same LOD layout behind a shorter header (its offsets field is found by checking which
        // candidate gives valid LODs). A shadow mesh with its own vertices uses the second position element.
        int shadowLods = 0;
        if (shadowGroupOffset > 0 && shadowGroupOffset + 64 < data.Length)
        {
            int count = (sbyte)data[shadowGroupOffset];
            List<List<Sub>>? shadow = null;
            foreach (int field in new[] { 8, 16, 56 })
            {
                if (count is <= 0 or > 16) break;
                long offs = I64(data, shadowGroupOffset + field);
                if (offs <= 0 || offs + count * 8L > data.Length) continue;
                try
                {
                    var lods = new List<List<Sub>>();
                    for (int l = 0; l < count; l++)
                    {
                        long lo = I64(data, offs + l * 8L);
                        if (lo <= 0 || lo + 16 > data.Length) throw new InvalidDataException();
                        var lod = ReadLod(data, lo);
                        if (lod.Count == 0 || lod.Any(x => x.FaceCount < 0 || (long)(x.FaceStart + x.FaceCount) * isz > faceBufferSize)) throw new InvalidDataException();
                        lods.Add(lod);
                    }
                    shadow = lods;
                    break;
                }
                catch { }
            }
            if (shadow is not null)
            {
                int shadowPos = posStarts.Count > 1 ? posStarts[1] : posStarts[0];
                foreach (var lod in shadow)
                {
                    // shares a main LOD's faces: already done; otherwise matched like a lower LOD
                    bool own = lod.Any(x => !patched.Contains((x.FaceStart, x.FaceCount)));
                    Match(lod, own && posStarts.Count > 1 ? shadowPos : posStarts[0]);
                    shadowLods++;
                }
            }
        }

        return new Result(data, lod0Erased, other, mainLods.Count, shadowLods, shadowGroupOffset);
    }

    private static List<Sub> ReadLod(byte[] data, long lodOffset)
    {
        int groupCount = data[lodOffset];
        long groupOffsets = I64(data, lodOffset + 8);
        if (groupOffsets <= 0 || groupOffsets + groupCount * 8L > data.Length) throw new InvalidDataException("Bad LOD");
        var subs = new List<Sub>();
        for (int g = 0; g < groupCount; g++)
        {
            long go = I64(data, groupOffsets + g * 8L);
            if (go <= 0 || go + 16 > data.Length) throw new InvalidDataException("Bad mesh group");
            int subCount = data[go + 1];
            long so = go + 16;
            for (int s = 0; s < subCount; s++, so += 24)
                subs.Add(new Sub(data[so], (int)U32(data, so + 4), (int)U32(data, so + 8), (int)U32(data, so + 12)));
        }
        return subs;
    }

    /// <summary>LOD0 triangle centers of one material, bucketed for a nearest-center lookup.</summary>
    private sealed class CenterGrid
    {
        private const float Cell = 0.02f;
        private readonly Dictionary<(int, int, int), List<(Vector3 c, bool erased)>> _cells = [];
        public bool AnyErased { get; }

        public CenterGrid(List<(Vector3 c, bool erased)> centers)
        {
            foreach (var e in centers)
            {
                if (float.IsNaN(e.c.X)) continue;
                var k = Key(e.c);
                if (!_cells.TryGetValue(k, out var l)) _cells[k] = l = [];
                l.Add(e);
                AnyErased |= e.erased;
            }
        }

        private static (int, int, int) Key(Vector3 p) => ((int)MathF.Floor(p.X / Cell), (int)MathF.Floor(p.Y / Cell), (int)MathF.Floor(p.Z / Cell));

        public bool NearestIsErased(Vector3 p)
        {
            var (x, y, z) = Key(p);
            float best = float.MaxValue; bool erased = false;
            for (int r = 0; r <= 6; r++)
            {
                if (best <= (r - 1) * Cell * ((r - 1) * Cell) && r > 0) break;
                for (int dx = -r; dx <= r; dx++)
                for (int dy = -r; dy <= r; dy++)
                for (int dz = -r; dz <= r; dz++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Max(Math.Abs(dy), Math.Abs(dz))) != r) continue;
                    if (!_cells.TryGetValue((x + dx, y + dy, z + dz), out var l)) continue;
                    foreach (var e in l)
                    {
                        float d = Vector3.DistanceSquared(p, e.c);
                        if (d < best) { best = d; erased = e.erased; }
                    }
                }
            }
            return erased;
        }
    }

    private static long I64(byte[] d, long o) => BinaryPrimitives.ReadInt64LittleEndian(d.AsSpan((int)o));
    private static uint U32(byte[] d, long o) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan((int)o));
    private static ushort U16(byte[] d, long o) => BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan((int)o));
    private static float F32(byte[] d, long o) => BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan((int)o));
}
