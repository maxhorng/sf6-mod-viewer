using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace SF6Viewer.Formats.Rsz;

public sealed record RszField(string Name, string Type, int Size, int Align, bool Array);
public sealed record RszType(string Name, RszField[] Fields);

/// <summary>One deserialized RSZ instance. Object references are kept as instance indices (int).</summary>
public sealed class RszInstance(RszType type)
{
    public RszType Type { get; } = type;
    public Dictionary<string, object?> Values { get; } = [];
    /// <summary>Byte offset in the file of each single (non-array, non-string) field, for patching values in place</summary>
    public Dictionary<string, int> Offsets { get; } = [];
    public T Get<T>(string field) => (T)Values[field]!;
}

/// <summary>
/// Generic reader for RE Engine RSZ data (the serialization .user / .pfb / .scn files use).
/// RSZ only stores type hashes, so it needs a type schema (from alphazolam/RE_RSZ) to know field layouts.
///   USR header: u32 'USR\0', i32 resourceCount, i32 userDataCount, i32 infoCount, u64 resourceOffset, u64 userDataOffset, u64 rszOffset
///   RSZ header: u32 'RSZ\0', u32 version, i32 objectCount, i32 instanceCount, i32 userDataCount, i32 reserved,
///               u64 instanceInfoOffset, u64 dataOffset, u64 userDataOffset, then i32 objectTable[objectCount]
///   instance info: u32 typeHash, u32 crc. Instance data follows in index order (index 0 is null).
///   Field rules: aligned to field.Align; arrays = (align 4) i32 count + elements; strings = (align 4) i32 charCount + UTF-16.
/// </summary>
public sealed class RszFile
{
    public List<RszInstance?> Instances { get; } = [];
    public int[] Roots { get; private init; } = [];

    public RszInstance this[int index] => Instances[index] ?? throw new InvalidDataException($"RSZ instance {index} is null");

    public static RszFile ReadUser(byte[] data, IReadOnlyDictionary<uint, RszType> schema)
    {
        var s = data.AsSpan();
        if (BinaryPrimitives.ReadUInt32LittleEndian(s) != 0x00525355) throw new InvalidDataException("Not a .user file");
        long rsz = BinaryPrimitives.ReadInt64LittleEndian(s[32..]);
        return Read(data, (int)rsz, schema);
    }

    public static RszFile Read(byte[] data, int rsz, IReadOnlyDictionary<uint, RszType> schema)
    {
        var s = data.AsSpan();
        if (BinaryPrimitives.ReadUInt32LittleEndian(s[rsz..]) != 0x005A5352) throw new InvalidDataException("RSZ block not found");
        int objectCount = BinaryPrimitives.ReadInt32LittleEndian(s[(rsz + 8)..]);
        int instanceCount = BinaryPrimitives.ReadInt32LittleEndian(s[(rsz + 12)..]);
        long infoOffset = BinaryPrimitives.ReadInt64LittleEndian(s[(rsz + 24)..]);
        long dataOffset = BinaryPrimitives.ReadInt64LittleEndian(s[(rsz + 32)..]);

        var roots = new int[objectCount];
        for (int i = 0; i < objectCount; i++) roots[i] = BinaryPrimitives.ReadInt32LittleEndian(s[(rsz + 48 + i * 4)..]);

        var file = new RszFile { Roots = roots };
        file.Instances.Add(null);
        int pos = rsz + (int)dataOffset;
        for (int i = 1; i < instanceCount; i++)
        {
            uint hash = BinaryPrimitives.ReadUInt32LittleEndian(s[(rsz + (int)infoOffset + i * 8)..]);
            if (!schema.TryGetValue(hash, out var type))
                throw new NotSupportedException($"RSZ type 0x{hash:x8} is not in the schema");

            var inst = new RszInstance(type);
            foreach (var f in type.Fields)
            {
                if (f.Array)
                {
                    pos = Align(pos, 4);
                    int n = BinaryPrimitives.ReadInt32LittleEndian(s[pos..]);
                    pos += 4;
                    var list = new List<object?>(n);
                    for (int k = 0; k < n; k++) list.Add(ReadValue(s, ref pos, f, out _));
                    inst.Values[f.Name] = list;
                }
                else
                {
                    inst.Values[f.Name] = ReadValue(s, ref pos, f, out int at);
                    if (at >= 0) inst.Offsets[f.Name] = at;
                }
            }
            file.Instances.Add(inst);
        }
        return file;
    }

    private static object? ReadValue(ReadOnlySpan<byte> s, ref int pos, RszField f, out int at)
    {
        at = -1;
        if (f.Type is "String" or "Resource")
        {
            pos = Align(pos, 4);
            int chars = BinaryPrimitives.ReadInt32LittleEndian(s[pos..]);
            var str = Encoding.Unicode.GetString(s.Slice(pos + 4, chars * 2)).TrimEnd('\0');
            pos += 4 + chars * 2;
            return str;
        }

        pos = Align(pos, Math.Max(1, f.Align));
        at = pos;
        var raw = s.Slice(pos, f.Size);
        pos += f.Size;
        return f.Type switch
        {
            "Object" or "UserData" or "S32" => BinaryPrimitives.ReadInt32LittleEndian(raw),
            "U32" => BinaryPrimitives.ReadUInt32LittleEndian(raw),
            "Bool" => raw[0] != 0,
            "F32" => BinaryPrimitives.ReadSingleLittleEndian(raw),
            "Color" => new RszColor(raw[0], raw[1], raw[2], raw[3]),
            _ => raw.ToArray(),
        };
    }

    private static int Align(int p, int a) => (p + a - 1) / a * a;

    /// <summary>Loads a schema in RE_RSZ JSON format (key = type hash as hex).</summary>
    public static Dictionary<uint, RszType> LoadSchema(Stream json)
    {
        using var doc = JsonDocument.Parse(json);
        var result = new Dictionary<uint, RszType>();
        foreach (var t in doc.RootElement.EnumerateObject())
        {
            var fields = t.Value.GetProperty("fields").EnumerateArray().Select(f => new RszField(
                f.GetProperty("name").GetString()!, f.GetProperty("type").GetString()!,
                f.GetProperty("size").GetInt32(), f.GetProperty("align").GetInt32(), f.GetProperty("array").GetBoolean())).ToArray();
            result[Convert.ToUInt32(t.Name, 16)] = new RszType(t.Value.GetProperty("name").GetString()!, fields);
        }
        return result;
    }
}

/// <summary>via.Color: four bytes in RGBA order, in sRGB.</summary>
public readonly record struct RszColor(byte R, byte G, byte B, byte A);
