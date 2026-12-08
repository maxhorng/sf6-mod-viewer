using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace SF6Viewer.Formats.Mesh;

/// <summary>One submesh selected from a source mesh to include in a merged mesh.</summary>
public sealed class MeshMergePiece
{
    public required MeshData Source { get; init; }
    public required int SubMeshIndex { get; init; }
    public required string MaterialName { get; init; }
    public int? GroupOverride { get; init; }
    /// <summary>Optional modified bind-pose positions (same length as Source.Positions, xyz per vertex).</summary>
    public float[]? PositionsOverride { get; init; }
    /// <summary>Optional modified bind-pose normals (same length as Source.Normals, xyz per vertex).</summary>
    public float[]? NormalsOverride { get; init; }
}

/// <summary>
/// Merges submeshes (with skeleton union &amp; bone-weight remapping) and serializes SF6 .mesh.230110883 files
/// (internal version 220705151, matching RE-Mesh-Editor's working SF6 layout).
/// </summary>
public static class MeshWriter
{
    private const uint Sf6ExportVersion = 220705151;
    private static readonly int[] WeightShifts = [0, 10, 20, 32, 42, 52];

    /// <summary>
    /// Builds a unified <see cref="MeshData"/> from selected pieces of one or more source meshes.
    /// Skeletons are unioned by bone name (keeping <paramref name="baseSkeletonSource"/> bone order first),
    /// and 6-bone vertex weight indices are remapped to the unified weighted bone table.
    /// </summary>
    public static MeshData Merge(IReadOnlyList<MeshMergePiece> pieces, MeshData? baseSkeletonSource = null)
    {
        if (pieces.Count == 0)
            throw new ArgumentException("At least one submesh piece is required to merge.", nameof(pieces));

        // 1. Unified material list (preserving first-seen order)
        var materialNames = new List<string>();
        var matIndexByName = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var p in pieces)
        {
            if (!matIndexByName.ContainsKey(p.MaterialName))
            {
                matIndexByName[p.MaterialName] = materialNames.Count;
                materialNames.Add(p.MaterialName);
            }
        }

        // 2. Unified skeleton (union by bone name, base skeleton first so bone IDs stay stable)
        var bones = new List<Bone>();
        var boneIndexByName = new Dictionary<string, int>(StringComparer.Ordinal);
        var boneIndexByNameCI = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        void AddSkeleton(MeshData src)
        {
            if (src.Bones.Count == 0) return;
            // First pass: register any missing bones (preserve original parent names)
            var pending = new List<(int srcIdx, int dstIdx)>();
            for (int i = 0; i < src.Bones.Count; i++)
            {
                var b = src.Bones[i];
                if (boneIndexByName.ContainsKey(b.Name) || boneIndexByNameCI.ContainsKey(b.Name)) continue;
                int idx = bones.Count;
                boneIndexByName[b.Name] = idx;
                boneIndexByNameCI[b.Name] = idx;
                bones.Add(b);
                pending.Add((i, idx));
            }
            // Second pass: resolve parents by name
            foreach (var (srcIdx, dstIdx) in pending)
            {
                var b = src.Bones[srcIdx];
                int newParent = -1;
                if (b.Parent >= 0 && b.Parent < src.Bones.Count)
                {
                    var pName = src.Bones[b.Parent].Name;
                    if (!boneIndexByName.TryGetValue(pName, out newParent))
                        boneIndexByNameCI.TryGetValue(pName, out newParent);
                }
                bones[dstIdx] = b with { Parent = newParent };
            }
        }

        var skelBase = baseSkeletonSource ?? pieces[0].Source;
        AddSkeleton(skelBase);

        // For any secondary source mesh, only add bones that are actually weighted by an included piece
        // (plus their ancestor chain up to an existing bone in skelBase). This keeps the base skeleton's
        // exact bone count and hierarchy intact for SF6 Havok Cloth when extra custom bones are unused.
        foreach (var src in pieces.Select(p => p.Source).Distinct())
        {
            if (src == skelBase || src.Bones.Count == 0) continue;
            var needed = new HashSet<int>();
            if (src.BoneIndices is not null && src.BoneWeights is not null && src.WeightedBoneMap.Length > 0)
            {
                foreach (var piece in pieces.Where(p => p.Source == src))
                {
                    var sm = src.SubMeshes[piece.SubMeshIndex];
                    for (int k = 0; k < sm.IndexCount; k++)
                    {
                        int v = (int)src.Indices[sm.IndexStart + k];
                        for (int j = 0; j < 6; j++)
                        {
                            if (src.BoneWeights[v * 6 + j] <= 0) continue;
                            int wi = src.BoneIndices[v * 6 + j];
                            if (wi < 0 || wi >= src.WeightedBoneMap.Length) continue;
                            int bi = src.WeightedBoneMap[wi];
                            // Walk ancestor chain until we reach a bone already in the unified skeleton or root
                            int guard = 0;
                            while (bi >= 0 && bi < src.Bones.Count && guard++ < src.Bones.Count)
                            {
                                var bName = src.Bones[bi].Name;
                                if (boneIndexByName.ContainsKey(bName) || boneIndexByNameCI.ContainsKey(bName)) break;
                                if (!needed.Add(bi)) break;
                                bi = src.Bones[bi].Parent;
                            }
                        }
                    }
                }
            }
            if (needed.Count == 0) continue;
            var pending = new List<(int srcIdx, int dstIdx)>();
            foreach (int i in needed.OrderBy(x => x))
            {
                var b = src.Bones[i];
                if (boneIndexByName.ContainsKey(b.Name) || boneIndexByNameCI.ContainsKey(b.Name)) continue;
                int idx = bones.Count;
                boneIndexByName[b.Name] = idx;
                boneIndexByNameCI[b.Name] = idx;
                bones.Add(b);
                pending.Add((i, idx));
            }
            foreach (var (srcIdx, dstIdx) in pending)
            {
                var b = src.Bones[srcIdx];
                int newParent = -1;
                if (b.Parent >= 0 && b.Parent < src.Bones.Count)
                {
                    var pName = src.Bones[b.Parent].Name;
                    if (!boneIndexByName.TryGetValue(pName, out newParent))
                        boneIndexByNameCI.TryGetValue(pName, out newParent);
                }
                bones[dstIdx] = b with { Parent = newParent };
            }
        }

        // Compute consistent world & inverse bind transforms for the unified skeleton
        var worldMats = ComputeWorldMatrices(bones);
        for (int i = 0; i < bones.Count; i++)
        {
            if (Matrix4x4.Invert(worldMats[i], out var inv))
                bones[i] = bones[i] with { InverseBind = inv };
        }

        // Helper: resolve a source's weighted bone index -> unified bone index
        int ResolveUnionBone(MeshData src, int srcWeightIdx)
        {
            if (src.WeightedBoneMap.Length == 0 || srcWeightIdx < 0 || srcWeightIdx >= src.WeightedBoneMap.Length) return 0;
            int srcBone = src.WeightedBoneMap[srcWeightIdx];
            if (srcBone < 0 || srcBone >= src.Bones.Count) return 0;
            var name = src.Bones[srcBone].Name;
            if (boneIndexByName.TryGetValue(name, out int ub)) return ub;
            if (boneIndexByNameCI.TryGetValue(name, out ub)) return ub;
            return 0;
        }

        // 3. Determine unified vertex attribute flags
        bool hasUv1 = pieces.Any(p => p.Source.Uv1 is not null);
        bool hasColors = pieces.Any(p => p.Source.Colors is not null);
        bool hasWeights = bones.Count > 0 && pieces.Any(p => p.Source.BoneIndices is not null && p.Source.BoneWeights is not null);

        // Build unified WeightedBoneMap: start with base weighted bones (if small enough), then append any newly referenced bones.
        var weightedBoneList = new List<int>();
        var weightSlotByBone = new Dictionary<int, int>();

        int GetOrAddWeightSlot(int unionBone)
        {
            if (unionBone < 0 || unionBone >= bones.Count) unionBone = 0;
            if (weightSlotByBone.TryGetValue(unionBone, out int slot)) return slot;
            slot = weightedBoneList.Count;
            weightedBoneList.Add(unionBone);
            weightSlotByBone[unionBone] = slot;
            return slot;
        }

        // First collect all actually-used union bones to make sure we stay under SF6's 10-bit (1024) limit
        var usedUnionBones = new HashSet<int>();
        if (hasWeights)
        {
            foreach (var piece in pieces)
            {
                var src = piece.Source;
                if (src.BoneIndices is null || src.BoneWeights is null) continue;
                var sm = src.SubMeshes[piece.SubMeshIndex];
                for (int k = 0; k < sm.IndexCount; k++)
                {
                    int v = (int)src.Indices[sm.IndexStart + k];
                    for (int j = 0; j < 6; j++)
                        if (src.BoneWeights[v * 6 + j] > 0)
                            usedUnionBones.Add(ResolveUnionBone(src, src.BoneIndices[v * 6 + j]));
                }
            }
            // Keep base weighted bone order first if base + extra <= 1024; otherwise keep only used bones (still in base order first)
            bool keepAllBase = skelBase.WeightedBoneMap.Length + usedUnionBones.Count <= 1024;
            for (int i = 0; i < skelBase.WeightedBoneMap.Length; i++)
            {
                int ub = ResolveUnionBone(skelBase, i);
                if (keepAllBase || usedUnionBones.Contains(ub))
                    GetOrAddWeightSlot(ub);
            }
            foreach (int ub in usedUnionBones.OrderBy(x => x))
                GetOrAddWeightSlot(ub);
        }

        // 4. Compact and concatenate each piece's vertices & indices
        var positions = new List<float>();
        var normals = new List<float>();
        var tangents = new List<float>();
        var uv0 = new List<float>();
        var uv1 = hasUv1 ? new List<float>() : null;
        var colors = hasColors ? new List<byte>() : null;
        var boneIndices = hasWeights ? new List<ushort>() : null;
        var boneWeights = hasWeights ? new List<float>() : null;
        var indices = new List<uint>();
        var subMeshes = new List<SubMesh>();

        var bMin = new Vector3(float.MaxValue);
        var bMax = new Vector3(float.MinValue);

        // Sort pieces by GroupId ascending so groups are contiguous
        var ordered = pieces
            .Select(p => (piece: p, group: p.GroupOverride ?? p.Source.SubMeshes[p.SubMeshIndex].Group))
            .OrderBy(x => x.group)
            .ToList();

        foreach (var (piece, groupId) in ordered)
        {
            var src = piece.Source;
            var sm = src.SubMeshes[piece.SubMeshIndex];
            if (sm.IndexCount <= 0) continue;

            var srcPos = piece.PositionsOverride ?? src.Positions;
            var srcNorm = piece.NormalsOverride ?? src.Normals;

            int vertexBase = positions.Count / 3;
            int indexStart = indices.Count;
            var localMap = new Dictionary<int, uint>();

            for (int k = 0; k < sm.IndexCount; k++)
            {
                int sv = (int)src.Indices[sm.IndexStart + k];
                if (!localMap.TryGetValue(sv, out uint dstV))
                {
                    dstV = (uint)(vertexBase + localMap.Count);
                    localMap[sv] = dstV;

                    float px = srcPos[sv * 3], py = srcPos[sv * 3 + 1], pz = srcPos[sv * 3 + 2];
                    positions.Add(px); positions.Add(py); positions.Add(pz);
                    var vp = new Vector3(px, py, pz);
                    bMin = Vector3.Min(bMin, vp);
                    bMax = Vector3.Max(bMax, vp);

                    normals.Add(srcNorm[sv * 3]); normals.Add(srcNorm[sv * 3 + 1]); normals.Add(srcNorm[sv * 3 + 2]);
                    tangents.Add(src.Tangents[sv * 4]); tangents.Add(src.Tangents[sv * 4 + 1]); tangents.Add(src.Tangents[sv * 4 + 2]); tangents.Add(src.Tangents[sv * 4 + 3]);
                    uv0.Add(src.Uv0[sv * 2]); uv0.Add(src.Uv0[sv * 2 + 1]);

                    if (uv1 is not null)
                    {
                        if (src.Uv1 is not null) { uv1.Add(src.Uv1[sv * 2]); uv1.Add(src.Uv1[sv * 2 + 1]); }
                        else { uv1.Add(src.Uv0[sv * 2]); uv1.Add(src.Uv0[sv * 2 + 1]); }
                    }
                    if (colors is not null)
                    {
                        if (src.Colors is not null)
                        {
                            colors.Add(src.Colors[sv * 4]); colors.Add(src.Colors[sv * 4 + 1]);
                            colors.Add(src.Colors[sv * 4 + 2]); colors.Add(src.Colors[sv * 4 + 3]);
                        }
                        else { colors.Add(255); colors.Add(255); colors.Add(255); colors.Add(255); }
                    }
                    if (boneIndices is not null && boneWeights is not null)
                    {
                        if (src.BoneIndices is not null && src.BoneWeights is not null)
                        {
                            for (int j = 0; j < 6; j++)
                            {
                                float w = src.BoneWeights[sv * 6 + j];
                                ushort slot = w > 0
                                    ? (ushort)Math.Clamp(GetOrAddWeightSlot(ResolveUnionBone(src, src.BoneIndices[sv * 6 + j])), 0, 1023)
                                    : (ushort)0;
                                boneIndices.Add(slot);
                                boneWeights.Add(w);
                            }
                        }
                        else
                        {
                            ushort rootSlot = (ushort)Math.Clamp(GetOrAddWeightSlot(0), 0, 1023);
                            boneIndices.Add(rootSlot); boneWeights.Add(1f);
                            for (int j = 1; j < 6; j++) { boneIndices.Add(0); boneWeights.Add(0f); }
                        }
                    }
                }
                indices.Add(dstV);
            }

            subMeshes.Add(new SubMesh(groupId, matIndexByName[piece.MaterialName], indexStart, sm.IndexCount));
        }

        if (bMin.X > bMax.X) { bMin = -Vector3.One; bMax = Vector3.One; }

        return new MeshData
        {
            VertexCount = positions.Count / 3,
            BoundsMin = bMin,
            BoundsMax = bMax,
            Positions = positions.ToArray(),
            Normals = normals.ToArray(),
            Tangents = tangents.ToArray(),
            Uv0 = uv0.ToArray(),
            Uv1 = uv1?.ToArray(),
            Colors = colors?.ToArray(),
            BoneIndices = boneIndices?.ToArray(),
            BoneWeights = boneWeights?.ToArray(),
            Indices = indices.ToArray(),
            SubMeshes = subMeshes,
            MaterialNames = materialNames,
            Bones = bones,
            WeightedBoneMap = weightedBoneList.ToArray(),
        };
    }

    /// <summary>Serializes a <see cref="MeshData"/> into a complete SF6 .mesh.230110883 binary.</summary>
    public static byte[] Write(MeshData input)
    {
        // Compact each submesh into its own contiguous vertex range so local indices start at 0
        // and stay within u16 unless a single submesh exceeds 65,535 vertices.
        var packed = PackPerSubmesh(input, out var packedSubs, out bool index32);

        bool hasSkel = packed.Bones.Count > 0;
        bool hasUv1 = packed.Uv1 is not null;
        bool hasWeights = hasSkel && packed.BoneIndices is not null && packed.BoneWeights is not null && packed.WeightedBoneMap.Length > 0;
        bool hasColors = packed.Colors is not null;

        int matCount = packed.MaterialNames.Count;
        int boneCount = packed.Bones.Count;
        int remapCount = packed.WeightedBoneMap.Length;
        int nameCount = matCount + boneCount;

        var groups = packedSubs.GroupBy(s => s.Group).OrderBy(g => g.Key).ToList();
        var worldMats = hasSkel ? ComputeWorldMatrices(packed.Bones) : [];
        var invBindMats = hasSkel ? ComputeInverseBindMatrices(packed.Bones, worldMats) : [];
        var boneAabbs = hasWeights ? ComputeBoneAabbs(packed, invBindMats) : [];

        // Bounding sphere & AABB
        var bMin = packed.BoundsMin;
        var bMax = packed.BoundsMax;
        var center = (bMin + bMax) * 0.5f;
        float radius = Vector3.Distance(bMin, bMax) * 0.5f;

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        // ---- 1. File Header (0xA8 bytes = 168 bytes) ----
        bw.Write(new byte[0xA8]);

        // ---- 2. Main Mesh Header (@0xA8) ----
        long meshGroupOffset = ms.Position;
        bw.Write((sbyte)1);                           // lodGroupCount
        bw.Write((sbyte)matCount);                    // materialCount
        bw.Write((sbyte)(hasUv1 ? 2 : 1));            // uvCount
        bw.Write((sbyte)(hasWeights ? 9 : 0));        // skinWeightCount (SF6 expects 9)
        bw.Write((ushort)packedSubs.Count);           // totalMeshCount
        bw.Write((sbyte)(index32 ? 1 : 0));           // index32
        bw.Write((byte)0);                            // sharedLodBits
        WriteVec4(bw, center.X, center.Y, center.Z, radius);
        WriteVec4(bw, bMin.X, bMin.Y, bMin.Z, 0f);
        WriteVec4(bw, bMax.X, bMax.Y, bMax.Z, 0f);
        long lodOffsetsPtrPos = ms.Position;
        bw.Write(0L);                                 // offset of LOD offsets
        long lodOffsetsTablePos = ms.Position;
        bw.Write(0L);                                 // lod0Offset placeholder
        Align(ms, 16);

        // ---- 3. LOD0 Header & Groups ----
        long lod0Offset = ms.Position;
        bw.Write((byte)groups.Count);
        bw.Write((byte)0);                            // vertexFormat
        bw.Write((ushort)0);                          // reserved
        bw.Write(0.02668f);                           // lodDistance
        long groupOffsetsTablePos = ms.Position + 8;
        bw.Write(groupOffsetsTablePos);
        long groupOffsetSlotStart = ms.Position;
        bw.Write(new byte[groups.Count * 8]);
        Align(ms, 16);

        // Precompute face buffer starts per submesh (even-aligned for u16)
        int faceCursor = 0;
        var subFaceStarts = new Dictionary<PackedSub, int>();
        foreach (var g in groups)
        {
            foreach (var sub in g)
            {
                if (!index32 && (faceCursor & 1) != 0) faceCursor++;
                subFaceStarts[sub] = faceCursor;
                faceCursor += sub.IndexCount;
            }
        }
        if (!index32 && (faceCursor & 1) != 0) faceCursor++;

        var groupOffsets = new long[groups.Count];
        for (int gi = 0; gi < groups.Count; gi++)
        {
            groupOffsets[gi] = ms.Position;
            var g = groups[gi];
            var subs = g.ToList();
            uint grpVerts = (uint)subs.Sum(s => s.VertexCount);
            uint grpFaces = (uint)subs.Sum(s => (!index32 && (s.IndexCount & 1) != 0) ? s.IndexCount + 1 : s.IndexCount);
            bw.Write((byte)g.Key);
            bw.Write((byte)subs.Count);
            bw.Write((ushort)0); bw.Write((ushort)0); bw.Write((ushort)0);
            bw.Write(grpVerts);
            bw.Write(grpFaces);
            foreach (var sub in subs)
            {
                bw.Write((byte)sub.MaterialIndex);
                bw.Write((byte)0);                    // isQuad
                bw.Write((byte)0);                    // vbIndex
                bw.Write((byte)0);
                bw.Write((uint)sub.IndexCount);
                bw.Write((uint)subFaceStarts[sub]);
                bw.Write((uint)sub.VertexStart);
                bw.Write(0u); bw.Write(0u);           // streaming offsets
            }
        }
        Align(ms, 16);

        // ---- 4. Skeleton ----
        long skeletonOffset = 0;
        if (hasSkel)
        {
            skeletonOffset = ms.Position;
            bw.Write((uint)boneCount);
            bw.Write((uint)remapCount);
            bw.Write(0UL);
            long skelPtrsPos = ms.Position;
            bw.Write(0L); bw.Write(0L); bw.Write(0L); bw.Write(0L); // hdr, local, world, invBind
            for (int i = 0; i < remapCount; i++)
                bw.Write((ushort)packed.WeightedBoneMap[i]);
            Align(ms, 16);

            long boneHdrOff = ms.Position;
            WriteBoneHeaders(bw, packed.Bones);
            Align(ms, 16);

            long localMatOff = ms.Position;
            foreach (var b in packed.Bones) WriteMat4(bw, b.LocalTransform);
            Align(ms, 16);

            long worldMatOff = ms.Position;
            foreach (var m in worldMats) WriteMat4(bw, m);
            Align(ms, 16);

            long invBindOff = ms.Position;
            foreach (var m in invBindMats) WriteMat4(bw, m);
            Align(ms, 16);

            long saved = ms.Position;
            ms.Position = skelPtrsPos;
            bw.Write(boneHdrOff);
            bw.Write(localMatOff);
            bw.Write(worldMatOff);
            bw.Write(invBindOff);
            ms.Position = saved;
        }

        // ---- 5. Material Remap, Bone Remap, Name Offsets & UTF-8 Strings ----
        long materialRemapOffset = ms.Position;
        for (int i = 0; i < matCount; i++) bw.Write((ushort)i);
        Align(ms, 16);

        long boneRemapOffset = 0;
        if (hasSkel)
        {
            boneRemapOffset = ms.Position;
            for (int i = 0; i < boneCount; i++) bw.Write((ushort)(matCount + i));
            Align(ms, 16);
        }

        long nameOffsetsOffset = ms.Position;
        bw.Write(new byte[nameCount * 8]);
        Align(ms, 16);

        var nameStrOffs = new long[nameCount];
        for (int i = 0; i < matCount; i++)
        {
            nameStrOffs[i] = ms.Position;
            bw.Write(Encoding.UTF8.GetBytes(packed.MaterialNames[i]));
            bw.Write((byte)0);
        }
        for (int i = 0; i < boneCount; i++)
        {
            nameStrOffs[matCount + i] = ms.Position;
            bw.Write(Encoding.UTF8.GetBytes(packed.Bones[i].Name));
            bw.Write((byte)0);
        }
        Align(ms, 16);

        // ---- 6. Bone AABBs ----
        long aabbOffset = 0;
        if (hasWeights && boneAabbs.Length > 0)
        {
            aabbOffset = ms.Position;
            bw.Write((uint)boneAabbs.Length);
            bw.Write(0u);
            bw.Write(aabbOffset + 16);
            foreach (var (mn, mx) in boneAabbs)
            {
                WriteVec4(bw, mn.X, mn.Y, mn.Z, 1f);
                WriteVec4(bw, mx.X, mx.Y, mx.Z, 1f);
            }
            Align(ms, 16);
        }

        // ---- 7. Vertex Buffer & Face Buffer Layout ----
        int vc = packed.VertexCount;
        var elements = new List<(ushort type, ushort stride, int start)>();
        int vbCursor = 0;
        void AddElem(ushort type, ushort stride)
        {
            elements.Add((type, stride, vbCursor));
            vbCursor += vc * stride;
        }
        AddElem(0, 12); // Position
        AddElem(1, 8);  // NorTan
        AddElem(2, 4);  // Uv0
        if (hasUv1) AddElem(3, 4);
        if (hasWeights) AddElem(4, 16);
        if (hasColors) AddElem(5, 4);
        // Align vbSize to 16 bytes so face buffer starts cleanly aligned
        int vbSize = (vbCursor + 15) & ~15;
        int fbSize = faceCursor * (index32 ? 4 : 2);
        int unpaddedBufSize = vbSize + fbSize;
        int totalBufSize = (unpaddedBufSize + 15) & ~15;

        // MeshBuffer Header (64 bytes)
        long meshBufferOffset = ms.Position;
        bw.Write(new byte[64]);

        // Streaming Info Header (16 zero bytes)
        long streamingInfoOffset = ms.Position;
        bw.Write(new byte[16]);

        // Vertex Element Descriptors
        long elementOffset = ms.Position;
        foreach (var (type, stride, start) in elements)
        {
            bw.Write(type);
            bw.Write(stride);
            bw.Write((uint)start);
        }
        Align(ms, 16);

        // ---- 8. Vertex Buffer ----
        long vertexBufferOffset = ms.Position;
        // Position (float3)
        for (int i = 0; i < vc * 3; i++) bw.Write(packed.Positions[i]);
        // NorTan (sbyte4 norm + sbyte4 tan)
        for (int v = 0; v < vc; v++)
        {
            var n = new Vector3(packed.Normals[v * 3], packed.Normals[v * 3 + 1], packed.Normals[v * 3 + 2]);
            float nLen = n.Length();
            if (nLen > 1e-6f) n /= nLen; else n = Vector3.UnitY;
            bw.Write(ToSByte(n.X)); bw.Write(ToSByte(n.Y)); bw.Write(ToSByte(n.Z)); bw.Write((sbyte)0);

            var t = new Vector3(packed.Tangents[v * 4], packed.Tangents[v * 4 + 1], packed.Tangents[v * 4 + 2]);
            float tLen = t.Length();
            if (tLen > 1e-6f) t /= tLen; else t = Vector3.UnitX;
            sbyte hand = packed.Tangents[v * 4 + 3] < 0 ? (sbyte)-128 : (sbyte)127;
            bw.Write(ToSByte(t.X)); bw.Write(ToSByte(t.Y)); bw.Write(ToSByte(t.Z)); bw.Write(hand);
        }
        // Uv0 (half2)
        for (int i = 0; i < vc * 2; i++) bw.Write((Half)packed.Uv0[i]);
        // Uv1 (half2)
        if (hasUv1 && packed.Uv1 is not null)
            for (int i = 0; i < vc * 2; i++) bw.Write((Half)packed.Uv1[i]);
        // Weights (6x 10-bit indices + 6 weight bytes + 2 zero bytes)
        if (hasWeights && packed.BoneIndices is not null && packed.BoneWeights is not null)
        {
            Span<byte> wb = stackalloc byte[8];
            for (int v = 0; v < vc; v++)
            {
                ulong idxPacked = 0;
                int sum = 0;
                int maxSlot = 0;
                wb.Clear();
                for (int k = 0; k < 6; k++)
                {
                    uint bi = (uint)Math.Clamp((int)packed.BoneIndices[v * 6 + k], 0, 1023);
                    idxPacked |= (ulong)bi << WeightShifts[k];
                    int w = (int)MathF.Round(Math.Clamp(packed.BoneWeights[v * 6 + k], 0f, 1f) * 255f);
                    wb[k] = (byte)Math.Clamp(w, 0, 255);
                    sum += wb[k];
                    if (wb[k] > wb[maxSlot]) maxSlot = k;
                }
                if (sum == 0) wb[0] = 255;
                else if (sum != 255) wb[maxSlot] = (byte)Math.Clamp(wb[maxSlot] + (255 - sum), 0, 255);

                bw.Write(idxPacked);
                bw.Write(wb);
            }
        }
        // Colors (rgba8)
        if (hasColors && packed.Colors is not null)
            bw.Write(packed.Colors, 0, vc * 4);

        // Pad vertex buffer to vbSize
        long vbPad = vbSize - (ms.Position - vertexBufferOffset);
        if (vbPad > 0) bw.Write(new byte[vbPad]);

        // ---- 9. Face Buffer ----
        int writtenIndices = 0;
        foreach (var g in groups)
        {
            foreach (var sub in g)
            {
                int targetStart = subFaceStarts[sub];
                while (writtenIndices < targetStart)
                {
                    if (index32) bw.Write(0u); else bw.Write((ushort)0);
                    writtenIndices++;
                }
                for (int i = 0; i < sub.IndexCount; i++)
                {
                    uint localIdx = packed.Indices[sub.IndexStart + i] - (uint)sub.VertexStart;
                    if (index32) bw.Write(localIdx); else bw.Write((ushort)localIdx);
                    writtenIndices++;
                }
            }
        }
        while (writtenIndices < faceCursor)
        {
            if (index32) bw.Write(0u); else bw.Write((ushort)0);
            writtenIndices++;
        }
        Align(ms, 16);

        // ---- 10. Patch all headers & offset tables ----
        uint fileSize = (uint)ms.Length;
        byte[] bytes = ms.ToArray();
        var span = bytes.AsSpan();

        // File header (0x00..0xA8) — matches RE-Mesh-Editor SF6 layout (lodGroupNameHash, 0x8283 flags, sf6UnknCount=6)
        ushort contentFlags = (ushort)(0x8280 | (aabbOffset != 0 ? 0x0001 : 0) | (hasSkel ? 0x0002 : 0));
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x00..], MeshFile.Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x04..], Sf6ExportVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x08..], fileSize);
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x0C..], 0xCB142B8Fu);
        BinaryPrimitives.WriteUInt16LittleEndian(span[0x10..], contentFlags);
        BinaryPrimitives.WriteInt16LittleEndian(span[0x12..], 6);
        BinaryPrimitives.WriteInt16LittleEndian(span[0x14..], (short)nameCount);
        BinaryPrimitives.WriteInt64LittleEndian(span[0x20..], meshGroupOffset);
        BinaryPrimitives.WriteInt64LittleEndian(span[0x48..], meshBufferOffset);
        BinaryPrimitives.WriteInt64LittleEndian(span[0x60..], aabbOffset);
        BinaryPrimitives.WriteInt64LittleEndian(span[0x68..], skeletonOffset);
        BinaryPrimitives.WriteInt64LittleEndian(span[0x70..], materialRemapOffset);
        BinaryPrimitives.WriteInt64LittleEndian(span[0x78..], boneRemapOffset);
        BinaryPrimitives.WriteInt64LittleEndian(span[0x88..], streamingInfoOffset);
        BinaryPrimitives.WriteInt64LittleEndian(span[0x90..], nameOffsetsOffset);
        BinaryPrimitives.WriteInt64LittleEndian(span[0x98..], vertexBufferOffset);

        // Main mesh LOD offset pointers
        BinaryPrimitives.WriteInt64LittleEndian(span[(int)lodOffsetsPtrPos..], lodOffsetsTablePos);
        BinaryPrimitives.WriteInt64LittleEndian(span[(int)lodOffsetsTablePos..], lod0Offset);

        // LOD0 group offsets
        for (int gi = 0; gi < groups.Count; gi++)
            BinaryPrimitives.WriteInt64LittleEndian(span[(int)(groupOffsetSlotStart + gi * 8)..], groupOffsets[gi]);

        // Name string offsets
        for (int i = 0; i < nameCount; i++)
            BinaryPrimitives.WriteInt64LittleEndian(span[(int)(nameOffsetsOffset + i * 8)..], nameStrOffs[i]);

        // MeshBuffer header (64 bytes + 16-byte streamingInfo block = 80 bytes)
        var mb = span.Slice((int)meshBufferOffset, 64);
        BinaryPrimitives.WriteInt64LittleEndian(mb[0x00..], elementOffset);
        BinaryPrimitives.WriteInt64LittleEndian(mb[0x08..], vertexBufferOffset);
        BinaryPrimitives.WriteInt64LittleEndian(mb[0x10..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(mb[0x18..], (uint)totalBufSize);
        BinaryPrimitives.WriteUInt32LittleEndian(mb[0x1C..], (uint)vbSize);
        BinaryPrimitives.WriteUInt16LittleEndian(mb[0x20..], (ushort)elements.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(mb[0x22..], (ushort)elements.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(mb[0x24..], (uint)unpaddedBufSize);
        BinaryPrimitives.WriteUInt32LittleEndian(mb[0x28..], (uint)unpaddedBufSize);
        BinaryPrimitives.WriteInt16LittleEndian(mb[0x2C..], 27104); // SF6 vertexElementSize constant
        BinaryPrimitives.WriteInt16LittleEndian(mb[0x2E..], -1);    // SF6 unkn1 constant

        return bytes;
    }

    private sealed record PackedSub(int Group, int MaterialIndex, int IndexStart, int IndexCount, int VertexStart, int VertexCount);

    private static MeshData PackPerSubmesh(MeshData src, out List<PackedSub> packedSubs, out bool index32)
    {
        var positions = new List<float>();
        var normals = new List<float>();
        var tangents = new List<float>();
        var uv0 = new List<float>();
        var uv1 = src.Uv1 is not null ? new List<float>() : null;
        var colors = src.Colors is not null ? new List<byte>() : null;
        var bIdx = src.BoneIndices is not null ? new List<ushort>() : null;
        var bWt = src.BoneWeights is not null ? new List<float>() : null;
        var indices = new List<uint>();
        packedSubs = [];
        index32 = false;

        var bMin = new Vector3(float.MaxValue);
        var bMax = new Vector3(float.MinValue);

        foreach (var sm in src.SubMeshes)
        {
            if (sm.IndexCount <= 0) continue;
            int vStart = positions.Count / 3;
            int iStart = indices.Count;
            var map = new Dictionary<int, uint>();
            for (int k = 0; k < sm.IndexCount; k++)
            {
                int sv = (int)src.Indices[sm.IndexStart + k];
                if (!map.TryGetValue(sv, out uint dv))
                {
                    dv = (uint)(vStart + map.Count);
                    map[sv] = dv;
                    float px = src.Positions[sv * 3], py = src.Positions[sv * 3 + 1], pz = src.Positions[sv * 3 + 2];
                    positions.Add(px); positions.Add(py); positions.Add(pz);
                    var vp = new Vector3(px, py, pz);
                    bMin = Vector3.Min(bMin, vp); bMax = Vector3.Max(bMax, vp);
                    normals.Add(src.Normals[sv * 3]); normals.Add(src.Normals[sv * 3 + 1]); normals.Add(src.Normals[sv * 3 + 2]);
                    tangents.Add(src.Tangents[sv * 4]); tangents.Add(src.Tangents[sv * 4 + 1]); tangents.Add(src.Tangents[sv * 4 + 2]); tangents.Add(src.Tangents[sv * 4 + 3]);
                    uv0.Add(src.Uv0[sv * 2]); uv0.Add(src.Uv0[sv * 2 + 1]);
                    if (uv1 is not null && src.Uv1 is not null) { uv1.Add(src.Uv1[sv * 2]); uv1.Add(src.Uv1[sv * 2 + 1]); }
                    if (colors is not null && src.Colors is not null)
                    {
                        colors.Add(src.Colors[sv * 4]); colors.Add(src.Colors[sv * 4 + 1]);
                        colors.Add(src.Colors[sv * 4 + 2]); colors.Add(src.Colors[sv * 4 + 3]);
                    }
                    if (bIdx is not null && bWt is not null && src.BoneIndices is not null && src.BoneWeights is not null)
                        for (int j = 0; j < 6; j++) { bIdx.Add(src.BoneIndices[sv * 6 + j]); bWt.Add(src.BoneWeights[sv * 6 + j]); }
                }
                indices.Add(dv);
            }
            int vCount = map.Count;
            if (vCount > 65535) index32 = true;
            packedSubs.Add(new PackedSub(sm.Group, sm.MaterialIndex, iStart, sm.IndexCount, vStart, vCount));
        }

        if (bMin.X > bMax.X) { bMin = src.BoundsMin; bMax = src.BoundsMax; }

        return new MeshData
        {
            VertexCount = positions.Count / 3,
            BoundsMin = bMin,
            BoundsMax = bMax,
            Positions = positions.ToArray(),
            Normals = normals.ToArray(),
            Tangents = tangents.ToArray(),
            Uv0 = uv0.ToArray(),
            Uv1 = uv1?.ToArray(),
            Colors = colors?.ToArray(),
            BoneIndices = bIdx?.ToArray(),
            BoneWeights = bWt?.ToArray(),
            Indices = indices.ToArray(),
            SubMeshes = packedSubs.Select(s => new SubMesh(s.Group, s.MaterialIndex, s.IndexStart, s.IndexCount)).ToList(),
            MaterialNames = src.MaterialNames,
            Bones = src.Bones,
            WeightedBoneMap = src.WeightedBoneMap,
        };
    }

    private static Matrix4x4[] ComputeWorldMatrices(IReadOnlyList<Bone> bones)
    {
        var world = new Matrix4x4[bones.Count];
        var done = new bool[bones.Count];
        Matrix4x4 Eval(int i, int depth)
        {
            if (done[i]) return world[i];
            int p = bones[i].Parent;
            world[i] = (p >= 0 && p < bones.Count && p != i && depth < bones.Count)
                ? bones[i].LocalTransform * Eval(p, depth + 1)
                : bones[i].LocalTransform;
            done[i] = true;
            return world[i];
        }
        for (int i = 0; i < bones.Count; i++) Eval(i, 0);
        return world;
    }

    private static Matrix4x4[] ComputeInverseBindMatrices(IReadOnlyList<Bone> bones, Matrix4x4[] world)
    {
        var inv = new Matrix4x4[bones.Count];
        for (int i = 0; i < bones.Count; i++)
            inv[i] = Matrix4x4.Invert(world[i], out var m) ? m : bones[i].InverseBind;
        return inv;
    }

    private static void WriteBoneHeaders(BinaryWriter bw, IReadOnlyList<Bone> bones)
    {
        int n = bones.Count;
        var firstChild = Enumerable.Repeat((short)-1, n).ToArray();
        var nextSibling = Enumerable.Repeat((short)-1, n).ToArray();
        var lastChild = Enumerable.Repeat(-1, n).ToArray();
        var byName = new Dictionary<string, int>(n, StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < n; i++)
        {
            byName.TryAdd(bones[i].Name, i);
            int p = bones[i].Parent;
            if (p < 0 || p >= n || p == i) continue;
            if (firstChild[p] < 0) firstChild[p] = (short)i;
            else nextSibling[lastChild[p]] = (short)i;
            lastChild[p] = i;
        }

        for (int i = 0; i < n; i++)
        {
            short sym = (short)i;
            string name = bones[i].Name;
            string? mirror = null;
            if (name.StartsWith("L_", StringComparison.Ordinal)) mirror = "R_" + name[2..];
            else if (name.StartsWith("R_", StringComparison.Ordinal)) mirror = "L_" + name[2..];
            else if (name.Contains("_L_", StringComparison.Ordinal)) mirror = name.Replace("_L_", "_R_");
            else if (name.Contains("_R_", StringComparison.Ordinal)) mirror = name.Replace("_R_", "_L_");
            if (mirror is not null && byName.TryGetValue(mirror, out int mi)) sym = (short)mi;

            bw.Write((ushort)i);
            bw.Write((short)bones[i].Parent);
            bw.Write(nextSibling[i]);
            bw.Write(firstChild[i]);
            bw.Write(sym);
            bw.Write((ushort)0); bw.Write(0u); // 6 bytes padding
        }
    }

    private static (Vector3 min, Vector3 max)[] ComputeBoneAabbs(MeshData mesh, Matrix4x4[] invBind)
    {
        int rc = mesh.WeightedBoneMap.Length;
        var mins = new Vector3[rc];
        var maxs = new Vector3[rc];
        var has = new bool[rc];
        Array.Fill(mins, new Vector3(float.MaxValue));
        Array.Fill(maxs, new Vector3(float.MinValue));

        if (mesh.BoneIndices is not null && mesh.BoneWeights is not null)
        {
            for (int v = 0; v < mesh.VertexCount; v++)
            {
                var pos = new Vector3(mesh.Positions[v * 3], mesh.Positions[v * 3 + 1], mesh.Positions[v * 3 + 2]);
                for (int k = 0; k < 6; k++)
                {
                    if (mesh.BoneWeights[v * 6 + k] <= 0) continue;
                    int slot = mesh.BoneIndices[v * 6 + k];
                    if (slot < 0 || slot >= rc) continue;
                    int boneIdx = mesh.WeightedBoneMap[slot];
                    if (boneIdx < 0 || boneIdx >= invBind.Length) continue;
                    var local = Vector3.Transform(pos, invBind[boneIdx]);
                    mins[slot] = Vector3.Min(mins[slot], local);
                    maxs[slot] = Vector3.Max(maxs[slot], local);
                    has[slot] = true;
                }
            }
        }

        var result = new (Vector3, Vector3)[rc];
        for (int i = 0; i < rc; i++)
            result[i] = has[i] ? (mins[i], maxs[i]) : (new Vector3(-0.05f), new Vector3(0.05f));
        return result;
    }

    private static sbyte ToSByte(float v) => (sbyte)Math.Clamp((int)MathF.Round(v * 127f), -127, 127);

    private static void WriteVec4(BinaryWriter bw, float x, float y, float z, float w)
    {
        bw.Write(x); bw.Write(y); bw.Write(z); bw.Write(w);
    }

    private static void WriteMat4(BinaryWriter bw, Matrix4x4 m)
    {
        bw.Write(m.M11); bw.Write(m.M12); bw.Write(m.M13); bw.Write(m.M14);
        bw.Write(m.M21); bw.Write(m.M22); bw.Write(m.M23); bw.Write(m.M24);
        bw.Write(m.M31); bw.Write(m.M32); bw.Write(m.M33); bw.Write(m.M34);
        bw.Write(m.M41); bw.Write(m.M42); bw.Write(m.M43); bw.Write(m.M44);
    }

    private static void Align(MemoryStream ms, int alignment)
    {
        long rem = ms.Position % alignment;
        if (rem != 0) ms.Write(new byte[alignment - rem]);
    }
}
