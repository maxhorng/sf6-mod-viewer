using System.Buffers.Binary;
using System.Text;

namespace SF6Viewer.Formats.Mdf;

/// <summary>
/// Changes texture paths in an .mdf2 (layout in <see cref="Mdf2File"/>) without rebuilding it: the new path strings
/// are appended at the end of the file and the texture bindings point at them. Everything else, including the
/// original strings and property data, stays byte for byte, and offsets in the file are absolute, so nothing moves.
/// </summary>
public static class Mdf2Patcher
{
    /// <param name="replace">Old texture path → new path (case-insensitive), for every material that uses it</param>
    /// <returns>The patched file and how many bindings changed</returns>
    public static (byte[] data, int changed) ReplaceTextures(byte[] mdf, IReadOnlyDictionary<string, string> replace)
    {
        var s = mdf.AsSpan();
        if (s.Length < 16 || BinaryPrimitives.ReadUInt32LittleEndian(s) != Mdf2File.Magic)
            throw new InvalidDataException("Not a RE Engine .mdf2 file");
        var map = new Dictionary<string, string>(replace, StringComparer.OrdinalIgnoreCase);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(s[6..]);

        // Bindings to change: (offset of the binding's path field, new path)
        var patches = new List<(int field, string path)>();
        for (int m = 0, pos = 16; m < count; m++, pos += 100)
        {
            int texCount = BinaryPrimitives.ReadInt32LittleEndian(s[(pos + 20)..]);
            long texHeaders = BinaryPrimitives.ReadInt64LittleEndian(s[(pos + 60)..]);
            for (int t = 0; t < texCount; t++)
            {
                int field = (int)texHeaders + t * 32 + 16;
                var old = WString(s, BinaryPrimitives.ReadInt64LittleEndian(s[field..]));
                if (map.TryGetValue(old, out var nw)) patches.Add((field, nw));
            }
        }
        return PatchBindings(mdf, patches);
    }

    /// <summary>
    /// Changes specific texture bindings by (material name, texture type) → new path (case-insensitive), without
    /// affecting other materials that originally shared the same texture path (such as NullATOS or a shared atlas).
    /// </summary>
    /// <returns>The patched file and how many bindings changed</returns>
    public static (byte[] data, int changed) ReplaceMaterialTextures(
        byte[] mdf, IReadOnlyDictionary<(string material, string type), string> replace)
    {
        var s = mdf.AsSpan();
        if (s.Length < 16 || BinaryPrimitives.ReadUInt32LittleEndian(s) != Mdf2File.Magic)
            throw new InvalidDataException("Not a RE Engine .mdf2 file");
        var map = new Dictionary<(string material, string type), string>(replace.Count, new MaterialTextureKeyComparer());
        foreach (var (k, v) in replace) map[k] = v;
        int count = BinaryPrimitives.ReadUInt16LittleEndian(s[6..]);

        var patches = new List<(int field, string path)>();
        for (int m = 0, pos = 16; m < count; m++, pos += 100)
        {
            var matName = WString(s, BinaryPrimitives.ReadInt64LittleEndian(s[pos..]));
            int texCount = BinaryPrimitives.ReadInt32LittleEndian(s[(pos + 20)..]);
            long texHeaders = BinaryPrimitives.ReadInt64LittleEndian(s[(pos + 60)..]);
            for (int t = 0; t < texCount; t++)
            {
                int entry = (int)texHeaders + t * 32;
                var texType = WString(s, BinaryPrimitives.ReadInt64LittleEndian(s[entry..]));
                if (map.TryGetValue((matName, texType), out var nw)) patches.Add((entry + 16, nw));
            }
        }
        return PatchBindings(mdf, patches);
    }

    private static (byte[] data, int changed) PatchBindings(byte[] mdf, List<(int field, string path)> patches)
    {
        if (patches.Count == 0) return (mdf, 0);

        // Append each distinct new string once, 16-byte aligned
        using var ms = new MemoryStream();
        ms.Write(mdf);
        var at = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in patches.Select(p => p.path).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            while (ms.Length % 16 != 0) ms.WriteByte(0);
            at[p] = ms.Length;
            ms.Write(Encoding.Unicode.GetBytes(p));
            ms.Write([0, 0]);
        }
        while (ms.Length % 16 != 0) ms.WriteByte(0);
        var result = ms.ToArray();
        foreach (var (field, path) in patches)
            BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(field), at[path]);
        return (result, patches.Count);
    }

    private sealed class MaterialTextureKeyComparer : IEqualityComparer<(string material, string type)>
    {
        public bool Equals((string material, string type) x, (string material, string type) y) =>
            string.Equals(x.material, y.material, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.type, y.type, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string material, string type) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.material),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.type));
    }

    /// <summary>Overwrites float properties in place (the first value of each) on the materials <paramref name="which"/> picks</summary>
    /// <param name="values">Property name → new value (case-insensitive); properties a material lacks are skipped</param>
    /// <returns>A patched copy and how many values changed</returns>
    public static (byte[] data, int changed) SetFloats(byte[] mdf, Func<string, bool> which, IReadOnlyDictionary<string, float> values)
    {
        var map = new Dictionary<string, float>(values, StringComparer.OrdinalIgnoreCase);
        return SetFloats(mdf, which, (name, _) => map.TryGetValue(name, out float v) ? v : null);
    }

    /// <summary>Like the other overload, with the new value computed from the property name and its current value (null: keep)</summary>
    public static (byte[] data, int changed) SetFloats(byte[] mdf, Func<string, bool> which, Func<string, float, float?> change)
    {
        var result = (byte[])mdf.Clone();
        var s = result.AsSpan();
        if (s.Length < 16 || BinaryPrimitives.ReadUInt32LittleEndian(s) != Mdf2File.Magic)
            throw new InvalidDataException("Not a RE Engine .mdf2 file");
        int count = BinaryPrimitives.ReadUInt16LittleEndian(s[6..]), changed = 0;
        for (int m = 0, pos = 16; m < count; m++, pos += 100)
        {
            if (!which(WString(s, BinaryPrimitives.ReadInt64LittleEndian(s[pos..])))) continue;
            int propCount = BinaryPrimitives.ReadInt32LittleEndian(s[(pos + 16)..]);
            long propHeaders = BinaryPrimitives.ReadInt64LittleEndian(s[(pos + 52)..]);
            long propData = BinaryPrimitives.ReadInt64LittleEndian(s[(pos + 76)..]);
            for (int p = 0; p < propCount; p++)
            {
                var pe = s.Slice((int)propHeaders + p * 24, 24);
                int dataOff = BinaryPrimitives.ReadInt32LittleEndian(pe[16..]);
                if (BinaryPrimitives.ReadUInt16LittleEndian(pe[20..]) < 1) continue;
                var at = s[(int)(propData + dataOff)..];
                if (change(WString(s, BinaryPrimitives.ReadInt64LittleEndian(pe)), BinaryPrimitives.ReadSingleLittleEndian(at)) is not float v) continue;
                BinaryPrimitives.WriteSingleLittleEndian(at, v);
                changed++;
            }
        }
        return (result, changed);
    }

    /// <summary>Sets (and optionally clears) flag bits (the material entry's first flags word) on the materials <paramref name="which"/> picks</summary>
    /// <returns>A patched copy and how many materials changed</returns>
    public static (byte[] data, int changed) SetFlags(byte[] mdf, Func<string, bool> which, uint set, uint clear = 0)
    {
        var result = (byte[])mdf.Clone();
        var s = result.AsSpan();
        if (s.Length < 16 || BinaryPrimitives.ReadUInt32LittleEndian(s) != Mdf2File.Magic)
            throw new InvalidDataException("Not a RE Engine .mdf2 file");
        int count = BinaryPrimitives.ReadUInt16LittleEndian(s[6..]), changed = 0;
        for (int m = 0, pos = 16; m < count; m++, pos += 100)
        {
            if (!which(WString(s, BinaryPrimitives.ReadInt64LittleEndian(s[pos..])))) continue;
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(s[(pos + 40)..]);
            uint next = (flags & ~clear) | set;
            if (next == flags) continue;
            BinaryPrimitives.WriteUInt32LittleEndian(s[(pos + 40)..], next);
            changed++;
        }
        return (result, changed);
    }

    private static string WString(ReadOnlySpan<byte> s, long offset)
    {
        if (offset <= 0 || offset >= s.Length) return "";
        int start = (int)offset, end = start;
        while (end + 1 < s.Length && (s[end] | s[end + 1]) != 0) end += 2;
        return Encoding.Unicode.GetString(s[start..end]);
    }
}
