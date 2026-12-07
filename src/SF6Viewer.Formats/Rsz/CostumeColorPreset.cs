using System.Numerics;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.Formats.Rsz;

/// <param name="Color">sRGB 0..1</param>
/// <param name="Weight">0 = no color (the 0.5 gray placeholder), otherwise Option.BlendRate (default 1)</param>
/// <param name="Enabled">The slot's Enable flag. The game still shows a disabled slot's color (C. Viper's eyebrows and hairline,
/// Terry's cap), but with lower priority: the material's own color wins over it, and a disabled body skin takes the head's.</param>
/// <param name="ZeroRate">The slot's BlendRate is 0 (full weight on hair, off elsewhere: see ModelLoader.ZeroRateOff)</param>
/// <param name="ExplicitRate">Option.BlendRate was enabled with a positive value (overrides the mdf2's own BlendRate)</param>
public readonly record struct ColorSlot(Vector3 Color, float Weight, bool Enabled = true, bool ZeroRate = false, bool ExplicitRate = false);

/// <summary>
/// SF6 costume color preset (the in-game Color 1-10): esf{CCC}/{SSS}/esf{CCC}_{SSS}_cmd_{NNN}.user.2
/// Structure: app.CostumeMaterialData.Parts[] (MaterialData: Type = part kind) → Clusters[] (ClusterData: Name = material name)
///   → CustomizeColors[8] (Enable, Color, Option.BlendRate), mapped to the mdf2's CustomizeColor_0..7.
/// MaterialData.Type: 0 = body (part 01), 1 = head (part 00), 2 = hair (part 02).
/// </summary>
public sealed class CostumeColorPreset
{
    public const int SlotCount = 8;
    private static readonly Lazy<Dictionary<uint, RszType>> Schema = new(() =>
    {
        using var stream = typeof(CostumeColorPreset).Assembly.GetManifestResourceStream("rsz_sf6_costume.json")
            ?? throw new InvalidOperationException("Embedded RSZ schema not found");
        return RszFile.LoadSchema(stream);
    });

    private readonly Dictionary<(int partType, string material), ColorSlot[]> _byPart = [];

    /// <summary>A material the preset colors: its part kind (MaterialData.Type), name and 8 color slots, in file order</summary>
    public sealed record Cluster(int PartType, string Material, ColorSlot[] Slots);
    public List<Cluster> Clusters { get; } = [];

    /// <summary>Key of one color slot of a material, as <see cref="Patch"/> takes them</summary>
    public static string SlotKey(int partType, string material, int slot) => $"{partType}|{material}|{slot}";
    private readonly Dictionary<string, ColorSlot[]> _byName = new(StringComparer.Ordinal);

    public static string PresetPath(int character, int costume, int preset) =>
        $"natives/stm/product/model/esf/esf{character:000}/{costume:000}/esf{character:000}_{costume:000}_cmd_{preset:000}.user.2";

    /// <summary>Lists the color numbers a costume has (usually 1-10; some also have 000).</summary>
    public static List<int> Available(GameFileSystem vfs, int character, int costume) =>
        Enumerable.Range(0, 31).Where(n => vfs.Exists(PresetPath(character, costume, n))).ToList();

    public static CostumeColorPreset Read(byte[] data)
    {
        var rsz = RszFile.ReadUser(data, Schema.Value);
        var preset = new CostumeColorPreset();
        var root = rsz[rsz.Roots[0]];
        foreach (int partIdx in root.Get<List<object?>>("Parts").Cast<int>())
        {
            var part = rsz[partIdx];
            int type = part.Get<int>("Type");
            foreach (int clusterIdx in part.Get<List<object?>>("Clusters").Cast<int>())
            {
                var cluster = rsz[clusterIdx];
                var name = cluster.Get<string>("Name");
                var slots = new ColorSlot[SlotCount];
                var colors = cluster.Get<List<object?>>("CustomizeColors").Cast<int>().ToList();
                for (int i = 0; i < SlotCount; i++)
                {
                    if (i >= colors.Count || colors[i] == 0) { slots[i] = new ColorSlot(Vector3.One * 0.5f, 0); continue; }
                    var cc = rsz[colors[i]];
                    var c = cc.Get<RszColor>("Color");
                    var color = new Vector3(c.R, c.G, c.B) / 255f;
                    bool enabled = cc.Get<bool>("Enable");
                    // An unused slot is the 0.5 gray placeholder, or, disabled, pure black (the field's default: Manon's
                    // eye slots 1-3); neither is a color
                    bool unused = Vector3.Distance(color, new Vector3(0.5f)) <= 0.02f || (!enabled && color == Vector3.Zero);
                    float weight = enabled || !unused ? 1 : 0;
                    int option = cc.Get<int>("Option");
                    // BlendRate 0 does not mean "no color": Manon 003 color 1's back hair and braid are enabled pink slots
                    // with BlendRate 0 and show pink in game. Kept at full weight and flagged; non-hair materials turn it off.
                    bool zeroRate = false, explicitRate = false;
                    if (weight > 0 && option > 0 && rsz[option].Get<int>("BlendRate") is int br && br > 0 && rsz[br].Get<bool>("Enable"))
                    {
                        float rate = rsz[br].Get<float>("_Value");
                        if (rate > 0) { weight = rate; explicitRate = true; } else zeroRate = true;
                    }
                    slots[i] = new ColorSlot(color, weight, enabled && weight > 0, zeroRate, explicitRate);
                }
                preset._byPart[(type, name)] = slots;
                preset.Clusters.Add(new Cluster(type, name, slots));
                preset._byName.TryAdd(name, slots);
            }
        }
        return preset;
    }

    /// <summary>
    /// The preset file with new colors (sRGB 0..1) for some slots (keys from <see cref="SlotKey"/>). Each changed slot is also
    /// enabled: a disabled slot's color only shows where the material has no color of its own. Everything else stays byte for byte.
    /// </summary>
    public static byte[] Patch(byte[] data, IReadOnlyDictionary<string, Vector3> colors)
    {
        var outData = (byte[])data.Clone();
        if (colors.Count == 0) return outData;
        var rsz = RszFile.ReadUser(data, Schema.Value);
        var root = rsz[rsz.Roots[0]];
        foreach (int partIdx in root.Get<List<object?>>("Parts").Cast<int>())
        {
            var part = rsz[partIdx];
            int type = part.Get<int>("Type");
            foreach (int clusterIdx in part.Get<List<object?>>("Clusters").Cast<int>())
            {
                var cluster = rsz[clusterIdx];
                var name = cluster.Get<string>("Name");
                var list = cluster.Get<List<object?>>("CustomizeColors").Cast<int>().ToList();
                for (int i = 0; i < Math.Min(SlotCount, list.Count); i++)
                {
                    if (list[i] == 0 || !colors.TryGetValue(SlotKey(type, name, i), out var c)) continue;
                    var cc = rsz[list[i]];
                    if (!cc.Offsets.TryGetValue("Color", out int at)) continue;
                    outData[at] = ToByte(c.X); outData[at + 1] = ToByte(c.Y); outData[at + 2] = ToByte(c.Z);
                    if (cc.Offsets.TryGetValue("Enable", out int en)) outData[en] = 1;
                }
            }
        }
        return outData;
    }

    private static byte ToByte(float v) => (byte)Math.Clamp(MathF.Round(v * 255), 0, 255);

    /// <summary>Material (cluster) names the preset colors for a part number; empty when it has none for that part.</summary>
    public IReadOnlyCollection<string> MaterialsFor(int partNumber)
    {
        int type = PartTypeFor(partNumber);
        return _byPart.Keys.Where(k => k.partType == type).Select(k => k.material).ToHashSet();
    }

    /// <summary>Part number (00/01/02) → MaterialData.Type.</summary>
    public static int PartTypeFor(int partNumber) => partNumber switch { 0 => 1, 1 => 0, 2 => 2, _ => -1 };

    public ColorSlot[]? Find(int partNumber, string materialName)
    {
        if (_byPart.TryGetValue((PartTypeFor(partNumber), materialName), out var s) || _byName.TryGetValue(materialName, out s)) return s;
        // Render variants of a listed material ("esf_Hair_Base_NonPDO", "esf_ClothA_Jeans_ALP") take its colors
        foreach (var suffix in new[] { "_NonPDO", "_ALP", "_Alpha", "_PDO" })
            if (materialName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && materialName.Length > suffix.Length)
                return Find(partNumber, materialName[..^suffix.Length]);
        return null;
    }
}
