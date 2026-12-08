using System.Buffers.Binary;
using System.Text;
using SF6Viewer.Formats.Hashing;

namespace SF6Viewer.Formats.Mdf;

/// <summary>
/// Lossless material record extracted from an SF6 .mdf2.31 file, suitable for merging materials
/// from multiple .mdf2 files and serializing a valid new .mdf2.31.
/// </summary>
public sealed class MdfRawMaterial
{
    public required string Name { get; set; }
    public required string ShaderPath { get; set; }
    public int ShaderType { get; set; }
    public uint Flags { get; set; }
    public required List<MdfRawTexture> Textures { get; init; }
    public required List<MdfRawProperty> Properties { get; init; }
    public required byte[] PropertyBuffer { get; set; }
    public required List<(string Name, string Value)> GpbfPairs { get; init; }
}

public sealed class MdfRawTexture
{
    public required string Type { get; set; }
    public required string Path { get; set; }
    public ulong Pad { get; set; }
}

public sealed class MdfRawProperty
{
    public required string Name { get; set; }
    public int DataOffset { get; set; }
    public ushort ParamCount { get; set; }
    public ushort Gap { get; set; }
}

/// <summary>
/// Extracts raw materials from SF6 .mdf2.31 files and writes merged .mdf2.31 binaries.
/// Binary layout matches SF6 / RE-MDF-Editor (.mdf2.31):
///   - Header (16 bytes): "MDF\0", u16 version=1, u16 matCount, u64 flags=0
///   - Material entries (100 bytes each)
///   - Texture bindings (32 bytes each)
///   - Property headers (24 bytes each)
///   - GPBF entries (16 bytes each, if any)
///   - UTF-16LE null-terminated string table
///   - Property float buffers (16-byte aligned per material)
/// </summary>
public static class Mdf2Writer
{
    public static List<MdfRawMaterial> ReadRaw(byte[] data)
    {
        var s = data.AsSpan();
        if (s.Length < 16 || BinaryPrimitives.ReadUInt32LittleEndian(s) != Mdf2File.Magic)
            throw new InvalidDataException("Not a RE Engine .mdf2 file");

        int count = BinaryPrimitives.ReadUInt16LittleEndian(s[6..]);
        var list = new List<MdfRawMaterial>(count);
        for (int m = 0, pos = 16; m < count; m++, pos += 100)
        {
            var e = s.Slice(pos, 100);
            string name = WString(s, I64(e, 0));
            int propBufSize = I32(e, 12);
            int propCount = I32(e, 16);
            int texCount = I32(e, 20);
            int gpbfNameCount = I32(e, 24);
            int gpbfDataCount = I32(e, 28);
            int shaderType = I32(e, 36);
            uint flags = (uint)I32(e, 40);
            long propHeaders = I64(e, 52);
            long texHeaders = I64(e, 60);
            long gpbfHeaders = I64(e, 68);
            long propData = I64(e, 76);
            string mmtrPath = WString(s, I64(e, 84));

            var textures = new List<MdfRawTexture>(texCount);
            for (int t = 0; t < texCount; t++)
            {
                var te = s.Slice((int)texHeaders + t * 32, 32);
                textures.Add(new MdfRawTexture
                {
                    Type = WString(s, I64(te, 0)),
                    Path = WString(s, I64(te, 16)),
                    Pad = BinaryPrimitives.ReadUInt64LittleEndian(te[24..]),
                });
            }

            var props = new List<MdfRawProperty>(propCount);
            for (int p = 0; p < propCount; p++)
            {
                var pe = s.Slice((int)propHeaders + p * 24, 24);
                props.Add(new MdfRawProperty
                {
                    Name = WString(s, I64(pe, 0)),
                    DataOffset = I32(pe, 16),
                    ParamCount = BinaryPrimitives.ReadUInt16LittleEndian(pe[20..]),
                    Gap = BinaryPrimitives.ReadUInt16LittleEndian(pe[22..]),
                });
            }

            var gpbf = new List<(string, string)>();
            int gpbfPairs = Math.Min(gpbfNameCount, gpbfDataCount);
            if (gpbfPairs > 0 && gpbfHeaders > 0 && gpbfHeaders + gpbfPairs * 32 <= s.Length)
            {
                for (int g = 0; g < gpbfPairs; g++)
                {
                    long gPos = gpbfHeaders + g * 32;
                    string gName = WString(s, I64(s[(int)gPos..], 0));
                    string gVal = WString(s, I64(s[(int)(gPos + 16)..], 0));
                    gpbf.Add((gName, gVal));
                }
            }

            byte[] buf = propBufSize > 0 && propData >= 0 && propData + propBufSize <= s.Length
                ? s.Slice((int)propData, propBufSize).ToArray()
                : [];

            list.Add(new MdfRawMaterial
            {
                Name = name,
                ShaderPath = mmtrPath,
                ShaderType = shaderType,
                Flags = flags,
                Textures = textures,
                Properties = props,
                PropertyBuffer = buf,
                GpbfPairs = gpbf,
            });
        }
        return list;
    }

    public static byte[] Write(IReadOnlyList<MdfRawMaterial> materials)
    {
        if (materials.Count == 0)
            throw new ArgumentException("At least one material is required to write an .mdf2 file.", nameof(materials));

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        // 1. File header (16 bytes)
        bw.Write(Mdf2File.Magic);
        bw.Write((ushort)1);
        bw.Write((ushort)materials.Count);
        bw.Write(0UL);

        // 2. Placeholder material entries (100 bytes each)
        long matTableStart = ms.Position;
        bw.Write(new byte[materials.Count * 100]);
        Align(ms, 16);

        // 3. Placeholder texture bindings (32 bytes each)
        var texHeaderOffsets = new long[materials.Count];
        for (int m = 0; m < materials.Count; m++)
        {
            texHeaderOffsets[m] = ms.Position;
            bw.Write(new byte[materials[m].Textures.Count * 32]);
        }
        Align(ms, 16);

        // 4. Placeholder property headers (24 bytes each)
        var propHeaderOffsets = new long[materials.Count];
        for (int m = 0; m < materials.Count; m++)
        {
            propHeaderOffsets[m] = ms.Position;
            bw.Write(new byte[materials[m].Properties.Count * 24]);
        }
        Align(ms, 16);

        // 5. Placeholder GPBF entries (32 bytes per name+data pair)
        var gpbfHeaderOffsets = new long[materials.Count];
        for (int m = 0; m < materials.Count; m++)
        {
            gpbfHeaderOffsets[m] = ms.Position;
            if (materials[m].GpbfPairs.Count > 0)
                bw.Write(new byte[materials[m].GpbfPairs.Count * 32]);
        }
        Align(ms, 16);

        // 6. Deduplicated UTF-16LE string table
        var stringOffsets = new Dictionary<string, long>(StringComparer.Ordinal);
        long WriteWString(string text)
        {
            if (stringOffsets.TryGetValue(text, out long existing)) return existing;
            long off = ms.Position;
            bw.Write(Encoding.Unicode.GetBytes(text));
            bw.Write((ushort)0);
            stringOffsets[text] = off;
            return off;
        }

        // Pre-populate strings in clean order (names, mmtrs, texture types/paths, prop names, gpbf)
        var matNameOffs = new long[materials.Count];
        var mmtrOffs = new long[materials.Count];
        for (int m = 0; m < materials.Count; m++)
        {
            matNameOffs[m] = WriteWString(materials[m].Name);
            mmtrOffs[m] = WriteWString(materials[m].ShaderPath);
        }
        var texOffs = new (long typeOff, long pathOff)[materials.Count][];
        for (int m = 0; m < materials.Count; m++)
        {
            var texs = materials[m].Textures;
            texOffs[m] = new (long, long)[texs.Count];
            for (int t = 0; t < texs.Count; t++)
                texOffs[m][t] = (WriteWString(texs[t].Type), WriteWString(texs[t].Path));
        }
        var propNameOffs = new long[materials.Count][];
        for (int m = 0; m < materials.Count; m++)
        {
            var props = materials[m].Properties;
            propNameOffs[m] = new long[props.Count];
            for (int p = 0; p < props.Count; p++)
                propNameOffs[m][p] = WriteWString(props[p].Name);
        }
        var gpbfStrOffs = new (long nameOff, long valOff)[materials.Count][];
        for (int m = 0; m < materials.Count; m++)
        {
            var pairs = materials[m].GpbfPairs;
            gpbfStrOffs[m] = new (long, long)[pairs.Count];
            for (int g = 0; g < pairs.Count; g++)
                gpbfStrOffs[m][g] = (WriteWString(pairs[g].Name), WriteWString(pairs[g].Value));
        }
        Align(ms, 16);

        // 7. Property float data buffers (16-byte aligned per material)
        var propDataOffsets = new long[materials.Count];
        for (int m = 0; m < materials.Count; m++)
        {
            Align(ms, 16);
            propDataOffsets[m] = ms.Position;
            if (materials[m].PropertyBuffer.Length > 0)
                bw.Write(materials[m].PropertyBuffer);
        }
        Align(ms, 16);

        // 8. Patch material entries, texture bindings, property headers, GPBF headers
        byte[] result = ms.ToArray();
        var span = result.AsSpan();

        for (int m = 0; m < materials.Count; m++)
        {
            var mat = materials[m];
            var e = span.Slice((int)matTableStart + m * 100, 100);
            BinaryPrimitives.WriteInt64LittleEndian(e[0..], matNameOffs[m]);
            BinaryPrimitives.WriteUInt32LittleEndian(e[8..], HashUtf16(mat.Name));
            BinaryPrimitives.WriteInt32LittleEndian(e[12..], mat.PropertyBuffer.Length);
            BinaryPrimitives.WriteInt32LittleEndian(e[16..], mat.Properties.Count);
            BinaryPrimitives.WriteInt32LittleEndian(e[20..], mat.Textures.Count);
            BinaryPrimitives.WriteInt32LittleEndian(e[24..], mat.GpbfPairs.Count);
            BinaryPrimitives.WriteInt32LittleEndian(e[28..], mat.GpbfPairs.Count);
            BinaryPrimitives.WriteInt32LittleEndian(e[32..], 0);
            BinaryPrimitives.WriteInt32LittleEndian(e[36..], mat.ShaderType);
            BinaryPrimitives.WriteUInt32LittleEndian(e[40..], mat.Flags);
            BinaryPrimitives.WriteUInt32LittleEndian(e[44..], 0); // ShaderLOD count = 0 (like RE-MDF-Editor)
            BinaryPrimitives.WriteUInt32LittleEndian(e[48..], 0); // ShaderLOD entry count = 0
            BinaryPrimitives.WriteInt64LittleEndian(e[52..], propHeaderOffsets[m]);
            BinaryPrimitives.WriteInt64LittleEndian(e[60..], texHeaderOffsets[m]);
            BinaryPrimitives.WriteInt64LittleEndian(e[68..], gpbfHeaderOffsets[m]);
            BinaryPrimitives.WriteInt64LittleEndian(e[76..], propDataOffsets[m]);
            BinaryPrimitives.WriteInt64LittleEndian(e[84..], mmtrOffs[m]);
            BinaryPrimitives.WriteInt64LittleEndian(e[92..], 0); // ShaderLOD offset = 0

            for (int t = 0; t < mat.Textures.Count; t++)
            {
                var tex = mat.Textures[t];
                var te = span.Slice((int)texHeaderOffsets[m] + t * 32, 32);
                BinaryPrimitives.WriteInt64LittleEndian(te[0..], texOffs[m][t].typeOff);
                BinaryPrimitives.WriteUInt32LittleEndian(te[8..], HashUtf16(tex.Type));
                BinaryPrimitives.WriteUInt32LittleEndian(te[12..], HashUtf8(tex.Type));
                BinaryPrimitives.WriteInt64LittleEndian(te[16..], texOffs[m][t].pathOff);
                BinaryPrimitives.WriteUInt64LittleEndian(te[24..], tex.Pad);
            }

            for (int p = 0; p < mat.Properties.Count; p++)
            {
                var prop = mat.Properties[p];
                var pe = span.Slice((int)propHeaderOffsets[m] + p * 24, 24);
                BinaryPrimitives.WriteInt64LittleEndian(pe[0..], propNameOffs[m][p]);
                BinaryPrimitives.WriteUInt32LittleEndian(pe[8..], HashUtf16(prop.Name));
                BinaryPrimitives.WriteUInt32LittleEndian(pe[12..], HashUtf8(prop.Name));
                BinaryPrimitives.WriteInt32LittleEndian(pe[16..], prop.DataOffset);
                BinaryPrimitives.WriteUInt16LittleEndian(pe[20..], prop.ParamCount);
                BinaryPrimitives.WriteUInt16LittleEndian(pe[22..], prop.Gap);
            }

            for (int g = 0; g < mat.GpbfPairs.Count; g++)
            {
                var ge = span.Slice((int)gpbfHeaderOffsets[m] + g * 32, 32);
                var (gn, gv) = mat.GpbfPairs[g];
                BinaryPrimitives.WriteInt64LittleEndian(ge[0..], gpbfStrOffs[m][g].nameOff);
                BinaryPrimitives.WriteUInt32LittleEndian(ge[8..], HashUtf16(gn));
                BinaryPrimitives.WriteUInt32LittleEndian(ge[12..], HashUtf8(gn));
                BinaryPrimitives.WriteInt64LittleEndian(ge[16..], gpbfStrOffs[m][g].valOff);
                BinaryPrimitives.WriteUInt32LittleEndian(ge[24..], HashUtf16(gv));
                BinaryPrimitives.WriteUInt32LittleEndian(ge[28..], HashUtf8(gv));
            }
        }

        return result;
    }

    private static uint HashUtf16(string s) => Murmur3.Hash32(Encoding.Unicode.GetBytes(s));
    private static uint HashUtf8(string s) => Murmur3.Hash32(Encoding.UTF8.GetBytes(s));

    private static void Align(MemoryStream ms, int alignment)
    {
        long rem = ms.Position % alignment;
        if (rem != 0) ms.Write(new byte[alignment - rem]);
    }

    private static long I64(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadInt64LittleEndian(s[o..]);
    private static int I32(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadInt32LittleEndian(s[o..]);

    private static string WString(ReadOnlySpan<byte> s, long offset)
    {
        if (offset <= 0 || offset >= s.Length) return "";
        int start = (int)offset, end = start;
        while (end + 1 < s.Length && (s[end] | s[end + 1]) != 0) end += 2;
        return Encoding.Unicode.GetString(s[start..end]);
    }
}
