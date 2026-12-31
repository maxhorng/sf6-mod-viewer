using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using SF6Viewer.Formats.Hashing;

namespace SF6Viewer.Formats.Motion;

/// <summary>Keyframes of one channel. Times are in frames (as stored), values sorted by time.</summary>
public sealed class KeyTrack<T>(float[] times, T[] values)
{
    public float[] Times { get; } = times;
    public T[] Values { get; } = values;

    /// <summary>Finds the two keys around <paramref name="frame"/> and the blend factor between them.</summary>
    public (int a, int b, float t) Locate(float frame)
    {
        var ts = Times;
        if (ts.Length == 1 || frame <= ts[0]) return (0, 0, 0);
        if (frame >= ts[^1]) return (ts.Length - 1, ts.Length - 1, 0);
        int lo = 0, hi = ts.Length - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) >> 1;
            if (ts[mid] <= frame) lo = mid; else hi = mid;
        }
        float span = ts[hi] - ts[lo];
        return (lo, hi, span > 0 ? (frame - ts[lo]) / span : 0);
    }
}

/// <summary>Animation of one bone, matched to mesh bones by murmur3 hash of the UTF-16 bone name.</summary>
public sealed class BoneAnim
{
    public uint BoneHash;
    public string? Name;                  // from the mot bone headers, when present
    public KeyTrack<Vector3>? Position;
    public KeyTrack<Quaternion>? Rotation;
    public KeyTrack<Vector3>? Scale;

    public Vector3? SamplePosition(float f)
    {
        if (Position is null) return null;
        var (a, b, t) = Position.Locate(f);
        return Vector3.Lerp(Position.Values[a], Position.Values[b], t);
    }
    public Quaternion? SampleRotation(float f)
    {
        if (Rotation is null) return null;
        var (a, b, t) = Rotation.Locate(f);
        return Quaternion.Normalize(Quaternion.Slerp(Rotation.Values[a], Rotation.Values[b], t));
    }
    public Vector3? SampleScale(float f)
    {
        if (Scale is null) return null;
        var (a, b, t) = Scale.Locate(f);
        return Vector3.Lerp(Scale.Values[a], Scale.Values[b], t);
    }
}

public sealed class MotionClip
{
    public string Name = "";
    public float FrameCount;
    public float FrameRate = 60;
    public int MotionId = -1;
    /// <summary>Number of the clip's motion list in its motion bank (facial clips)</summary>
    public uint Bank;
    public List<BoneAnim> Bones = [];
    /// <summary>
    /// 0 = the clip's own fighter. Above 0: a clip of another fighter played on this one (desktop pet). Only its
    /// rotations are used, so the limbs keep this fighter's lengths; the root and the hip move by this scale
    /// (this fighter's hip height / the other's).
    /// </summary>
    public float RetargetScale;
    public float Duration => FrameRate > 0 ? FrameCount / FrameRate : 0;
}

/// <summary>
/// RE Engine .motlist / .mot (SF6: motlist.653). Ported from alphazolam's fmt_RE_MESH Noesis plugin (motFile / motlistFile).
/// A motlist is a table of pointers to embedded mot files; every offset inside a mot is relative to the mot's start.
/// Only the parts needed for playback are read: bone tracks (translation / rotation / scale) with all key compressions.
/// </summary>
public static class MotlistFile
{
    private const uint MotMagic = 0x20746F6D;    // "mot "
    private const uint MlstMagic = 0x74736C6D;   // "mlst"

    public static uint BoneHash(string name) => Murmur3.Hash32(Encoding.Unicode.GetBytes(name));

    public static List<MotionClip> Read(byte[] data)
    {
        var r = new Reader(data, 0);
        if (r.U32At(4) != MlstMagic) throw new InvalidDataException("Not a motlist (missing 'mlst')");
        r.Pos = 16;
        long pointersOffset = r.I64();
        long motionIdsOffset = r.I64();
        r.Pos = 48;
        int count = (int)r.U32();

        var clips = new List<MotionClip>();
        var seen = new HashSet<long>();
        for (int i = 0; i < count; i++)
        {
            r.Pos = pointersOffset + i * 8L;
            long addr = r.I64();
            if (addr <= 0 || addr + 8 > data.Length || !seen.Add(addr) || r.U32At(addr + 4) != MotMagic) continue;
            try
            {
                var clip = ReadMot(data, (int)addr);
                if (motionIdsOffset > 0 && motionIdsOffset + i * 72L + 10 <= data.Length)
                    clip.MotionId = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)(motionIdsOffset + i * 72L + 8)));
                clips.Add(clip);
            }
            catch (Exception) { /* skip a mot we can't parse; the others still play */ }
        }
        return clips;
    }

    private static MotionClip ReadMot(byte[] data, int start)
    {
        var r = new Reader(data, start);
        int version = (int)r.U32();
        r.Pos = 16;
        long boneHdrPtrOffset = r.I64();
        long boneClipHdrOffset = r.I64();
        r.Pos = 88;
        long nameOffset = r.I64();
        var clip = new MotionClip { Name = r.WString(nameOffset), FrameCount = r.F32() };
        r.Pos = 112;
        int boneCount = r.U16();
        int boneClipCount = r.U16();
        r.Pos = 118;
        int fps = r.U16();
        if (fps > 0) clip.FrameRate = fps;

        // Bone headers (names) are optional; tracks carry the name hash anyway.
        var namesByHash = new Dictionary<uint, string>();
        if (boneHdrPtrOffset > 0)
        {
            r.Pos = boneHdrPtrOffset;
            long hdr = r.I64();
            long n = r.I64();
            if (hdr > 0 && n == boneCount)
                for (int i = 0; i < n; i++)
                {
                    r.Pos = hdr + i * 80L;
                    string name = r.WString(r.I64());
                    r.Pos = hdr + i * 80L + 72;
                    r.U32();
                    namesByHash[r.U32()] = name;
                }
        }

        bool v65 = version == 65, v43 = version == 43;
        int clipHdrSize = v65 ? 24 : v43 ? 16 : 12;
        for (int i = 0; i < boneClipCount; i++)
        {
            r.Pos = boneClipHdrOffset + i * clipHdrSize;
            r.U16();                                  // bone index (into the mot's own bone headers)
            int trackFlags = r.U16();
            uint hash = r.U32();
            long trackOffset;
            if (v65) { r.Skip(8); trackOffset = r.I64(); }
            else if (v43) trackOffset = r.I64();
            else trackOffset = r.U32();

            var anim = new BoneAnim { BoneHash = hash, Name = namesByHash.GetValueOrDefault(hash) };
            long tp = trackOffset;
            for (int t = 0; t < 3; t++)
            {
                if ((trackFlags & (1 << t)) == 0) continue;
                r.Pos = tp;
                uint flags = r.U32();
                int keyCount = (int)r.U32();
                long frameIndOffs, frameDataOffs, unpackOffs;
                if (version >= 78) { frameIndOffs = r.U32(); frameDataOffs = r.U32(); unpackOffs = r.U32(); }
                else { r.U32(); r.F32(); frameIndOffs = r.I64(); frameDataOffs = r.I64(); unpackOffs = r.I64(); }
                tp = r.Pos;
                if (keyCount <= 0) continue;

                var times = new float[keyCount];
                if (frameIndOffs > 0)
                {
                    r.Pos = frameIndOffs;
                    int keyCompression = (int)(flags >> 20);
                    for (int k = 0; k < keyCount; k++)
                        times[k] = keyCompression == 5 ? r.U32() : keyCompression == 2 ? r.U8() : r.U16();
                }
                Vector4 max = default, min = default;
                if (unpackOffs > 0)
                {
                    r.Pos = unpackOffs;
                    max = r.Vec4(); min = r.Vec4();
                }
                r.Pos = frameDataOffs;
                uint compression = flags & 0xFF000;
                switch (t)
                {
                    case 0:
                    {
                        var v = new Vector3[keyCount];
                        for (int k = 0; k < keyCount; k++) v[k] = ReadVector(r, compression, max, min, version);
                        anim.Position = new KeyTrack<Vector3>(times, v);
                        break;
                    }
                    case 1:
                    {
                        var q = new Quaternion[keyCount];
                        for (int k = 0; k < keyCount; k++) q[k] = ReadRotation(r, compression, max, min, version);
                        anim.Rotation = new KeyTrack<Quaternion>(times, q);
                        break;
                    }
                    default:
                    {
                        var v = new Vector3[keyCount];
                        for (int k = 0; k < keyCount; k++) v[k] = ReadVector(r, compression, max, min, version);
                        anim.Scale = new KeyTrack<Vector3>(times, v);
                        break;
                    }
                }
            }
            clip.Bones.Add(anim);
        }
        if (boneClipCount == 0) ReadFrameTable(r, clip);
        return clip;
    }

    /// <summary>
    /// Baked clips without bone clip headers (facial clips such as taunts and the facial pose library FCE_ROM):
    /// mot+0x38 points to { tracks offset, track count, frame count }; each track is { frames offset, bone hash } and
    /// its frames are offsets to (deduplicated) 48-byte samples { flags, position, rotation xyzw, scale, pad }.
    /// </summary>
    private static void ReadFrameTable(Reader r, MotionClip clip)
    {
        r.Pos = 0x38;
        long table = r.I64();
        if (table <= 0) return;
        r.Pos = table;
        long tracks = r.I64();
        int count = (int)r.U32(), frames = (int)r.U32();
        if (tracks <= 0 || count <= 0 || count > 4096 || frames <= 0 || frames > 100000) return;
        var times = new float[frames];
        for (int f = 0; f < frames; f++) times[f] = f;
        for (int k = 0; k < count; k++)
        {
            r.Pos = tracks + k * 8L;
            r.Pos = r.I64();
            long framePtrs = r.I64();
            var anim = new BoneAnim { BoneHash = r.U32() };
            var pos = new Vector3[frames]; var rot = new Quaternion[frames]; var scl = new Vector3[frames];
            uint allFlags = 0;
            for (int f = 0; f < frames; f++)
            {
                r.Pos = framePtrs + f * 8L;
                r.Pos = r.I64();
                allFlags |= r.U32();
                pos[f] = r.Vec3();
                var q = r.Vec4();
                rot[f] = new Quaternion(q.X, q.Y, q.Z, q.W);
                scl[f] = r.Vec3();
            }
            if ((allFlags & 1) != 0) anim.Position = new KeyTrack<Vector3>(times, pos);
            if ((allFlags & 2) != 0) anim.Rotation = new KeyTrack<Quaternion>(times, rot);
            if ((allFlags & 4) != 0) anim.Scale = new KeyTrack<Vector3>(times, scl);
            clip.Bones.Add(anim);
        }
    }

    private static Vector3 Bits3(ulong packed, int bits)
    {
        ulong limit = (1UL << bits) - 1;
        return new Vector3((packed & limit) / (float)limit, ((packed >> bits) & limit) / (float)limit, ((packed >> (bits * 2)) & limit) / (float)limit);
    }

    private static float Bits(uint v, int bits) => v / (float)((1UL << bits) - 1);

    private static Vector3 ReadVector(Reader r, uint c, Vector4 max, Vector4 min, int version)
    {
        bool old = version <= 65;
        Vector3 Mw(Vector3 raw) => new(max.X * raw.X + max.W, max.Y * raw.Y + min.X, max.Z * raw.Z + min.Y);
        Vector3 Mn(Vector3 raw) => new(max.X * raw.X + min.X, max.Y * raw.Y + min.Y, max.Z * raw.Z + min.Z);
        switch (c)
        {
            case 0x00000: return r.Vec3();
            case 0x20000: return old ? Mn(Bits3(r.U16(), 5)) : Mw(Bits3(r.U16(), 5));
            case 0x24000: { float x = max.X * Bits(r.U16(), 16) + min.X; return new Vector3(x); }
            case 0x44000: { float x = max.X * r.F32() + min.X; return new Vector3(x); }
            case 0x40000: return old ? Mn(Bits3(r.U32(), 10)) : Mw(Bits3(r.U32(), 10));
            case 0x30000 when old: return Mn(Bits3(r.U32(), 10));
            case 0x70000: return Mn(Bits3(r.U64(), 21));
            case 0x80000: return Mw(Bits3(r.U64(), 21));
            case 0x31000 when old: case 0x41000 when !old: return new Vector3(r.F32(), max.Y, max.Z);
            case 0x32000 when old: case 0x42000 when !old: return new Vector3(max.X, r.F32(), max.Z);
            case 0x33000 when old: case 0x43000 when !old: return new Vector3(max.X, max.Y, r.F32());
            case 0x21000: return new Vector3(max.X * Bits(r.U16(), 16) + max.Y, max.Z, max.W);
            case 0x22000: return new Vector3(max.Y, max.X * Bits(r.U16(), 16) + max.Z, max.W);
            case 0x23000: return new Vector3(max.Y, max.Z, max.X * Bits(r.U16(), 16) + max.W);
            default: throw new NotSupportedException($"vector compression 0x{c:X}");
        }
    }

    private static Quaternion Q3(Vector3 v)
    {
        float w2 = 1f - (v.X * v.X + v.Y * v.Y + v.Z * v.Z);
        return new Quaternion(v, w2 > 0 ? MathF.Sqrt(w2) : 0);
    }

    private static Quaternion ReadRotation(Reader r, uint c, Vector4 max, Vector4 min, int version)
    {
        Vector3 Mn(Vector3 raw) => new(max.X * raw.X + min.X, max.Y * raw.Y + min.Y, max.Z * raw.Z + min.Z);
        switch (c)
        {
            case 0x00000: return new Quaternion(r.F32(), r.F32(), r.F32(), r.F32());
            case 0xB0000: case 0xC0000: return Q3(r.Vec3());
            case 0x20000: return Q3(Mn(Bits3(r.U16(), 5)));
            case 0x21000: return Q3(new Vector3(max.X * Bits(r.U16(), 16) + max.Y, 0, 0));
            case 0x22000: return Q3(new Vector3(0, max.X * Bits(r.U16(), 16) + max.Y, 0));
            case 0x23000: return Q3(new Vector3(0, 0, max.X * Bits(r.U16(), 16) + max.Y));
            case 0x30000 when version >= 78: return Q3(Mn(new Vector3(r.U8() / 255f, r.U8() / 255f, r.U8() / 255f)));
            case 0x30000: return Q3(Mn(Bits3(r.U32(), 10)));
            case 0x31000: case 0x41000: return Q3(new Vector3(r.F32(), 0, 0));
            case 0x32000: case 0x42000: return Q3(new Vector3(0, r.F32(), 0));
            case 0x33000: case 0x43000: return Q3(new Vector3(0, 0, r.F32()));
            case 0x40000: return Q3(Mn(Bits3(r.U32(), 10)));
            case 0x50000 when version <= 65: return Q3(Mn(new Vector3(Bits(r.U16(), 16), Bits(r.U16(), 16), Bits(r.U16(), 16))));
            case 0x50000: return Q3(Mn(Bits3(r.BigEndian(5), 13)));
            case 0x60000: return Q3(Mn(new Vector3(Bits(r.U16(), 16), Bits(r.U16(), 16), Bits(r.U16(), 16))));
            case 0x70000 when version <= 65: case 0x80000 when version >= 78: return Q3(Mn(Bits3(r.U64(), 21)));
            case 0x70000: return Q3(Mn(Bits3(r.BigEndian(7), 18)));
            default: throw new NotSupportedException($"rotation compression 0x{c:X}");
        }
    }

    /// <summary>Little-endian cursor; positions are relative to <paramref name="baseOffset"/> (the mot's start).</summary>
    private sealed class Reader(byte[] data, int baseOffset)
    {
        public long Pos;
        private ReadOnlySpan<byte> Take(int n)
        {
            long at = baseOffset + Pos;
            if (Pos < 0 || at + n > data.Length) throw new InvalidDataException($"Read past end of motion at 0x{at:X}");
            Pos += n;
            return data.AsSpan((int)at, n);
        }
        public byte U8() => Take(1)[0];
        public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        public ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
        public long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        public float F32() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));
        public Vector3 Vec3() => new(F32(), F32(), F32());
        public Vector4 Vec4() => new(F32(), F32(), F32(), F32());
        public void Skip(int n) => Pos += n;
        public ulong BigEndian(int n)
        {
            var s = Take(n);
            ulong v = 0;
            foreach (var b in s) v = (v << 8) | b;
            return v;
        }
        public uint U32At(long at) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)(baseOffset + at), 4));
        public string WString(long at)
        {
            if (at <= 0) return "";
            int start = (int)(baseOffset + at), end = start;
            while (end + 1 < data.Length && (data[end] | data[end + 1]) != 0) end += 2;
            return Encoding.Unicode.GetString(data, start, end - start);
        }
    }
}
