using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SF6Viewer.Formats.Hashing;
using SF6Viewer.Formats.Mdf;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App.Rendering;

/// <summary>How a <see cref="MaterialEdit"/> changes a material's color.</summary>
public enum EditMode
{
    /// <summary>Multiplies the color in (like the game's costume colors): dark stays dark</summary>
    Tint = 0,
    /// <summary>Takes only the brightness of the original and paints it the new color: anything can become black or gold</summary>
    Recolor = 1,
    /// <summary>Turns the original colors around the color wheel (and changes saturation): patterns and shading stay</summary>
    Hue = 2,
}

/// <summary>
/// A preview-only color change for one material (the "Recolor" tab). Nothing is written to the game or to mods;
/// edits are kept in color_edits.json next to the program, per costume.
/// </summary>
public sealed class MaterialEdit
{
    public bool Enabled { get; set; } = true;
    /// <summary>sRGB 0..1</summary>
    public float R { get; set; } = 1;
    public float G { get; set; } = 1;
    public float B { get; set; } = 1;
    public EditMode Mode { get; set; } = EditMode.Recolor;
    /// <summary>0..1 how much of the new color is used</summary>
    public float Amount { get; set; } = 1;
    /// <summary>Recolor: brightness of the result (1 = as the original's shading)</summary>
    public float Brightness { get; set; } = 1;
    /// <summary>Metal look 0..1; null keeps the material's own</summary>
    public float? Metallic { get; set; }
    /// <summary>Gloss 0..1 (1 = mirror-like); null keeps the material's own</summary>
    public float? Gloss { get; set; }
    /// <summary>Hue mode: degrees around the color wheel (-180..180)</summary>
    public float Hue { get; set; }
    /// <summary>Hue mode: saturation multiplier (0 = gray, 1 = as is)</summary>
    public float Saturation { get; set; } = 1;

    /// <summary>Skin settings (the <see cref="MaterialEditStore.SkinKey"/> entry): the skin materials' Roughness property
    /// (1 = as vanilla; oil-skin mods use 0.5, "shine" 0.75). Hair is not skin.</summary>
    public float SkinRoughness { get; set; } = 1;
    /// <summary>Skin settings: the skin materials' Sweat_Rate (0..1)</summary>
    public float Sweat { get; set; }

    /// <summary>0 = invisible, 1 = as the material is. Exported as the material's alpha test and its alpha map (ATOS red),
    /// which the game dithers, as it does for hair</summary>
    public float Opacity { get; set; } = 1;

    /// <summary>Whether the color map is painted (a material edit can change only the opacity: strength 0, no metal)</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ChangesColor => Amount > 0.001f || Metallic is not null;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool ChangesOpacity => Opacity < 0.999f || Regions?.Values.Any(r => r.Opacity < 0.999f) == true;

    /// <summary>
    /// Smaller parts of the material: the color regions of its color masks (slot 0-3 = CustomizeColor_Mask R G B A,
    /// 4-7 = CustomizeColor_Mask2), each with its own opacity, metal and gloss on top of the material's
    /// </summary>
    public Dictionary<int, RegionLook>? Regions { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasRegions => Regions?.Values.Any(r => !r.IsDefault) == true;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasRegionMetal => Regions?.Values.Any(r => r.Metallic is not null) == true;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasRegionGloss => Regions?.Values.Any(r => r.Gloss is not null) == true;

    // Not saved: R, G, B are. (Saved, the Vector3 came out as {} and loading it back set the color to black.)
    [System.Text.Json.Serialization.JsonIgnore]
    public Vector3 Srgb { get => new(R, G, B); set { R = value.X; G = value.Y; B = value.Z; } }

    [System.Text.Json.Serialization.JsonIgnore]
    public Vector3 Linear
    {
        get
        {
            static float L(float v) => v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
            return new Vector3(L(R), L(G), L(B));
        }
    }

    public MaterialEdit Clone()
    {
        var c = (MaterialEdit)MemberwiseClone();
        c.Regions = Regions?.ToDictionary(kv => kv.Key, kv => kv.Value.Clone());
        return c;
    }
}

/// <summary>One color region of a material (see <see cref="MaterialEdit.Regions"/>)</summary>
public sealed class RegionLook
{
    /// <summary>0 = invisible, 1 = as the material is</summary>
    public float Opacity { get; set; } = 1;
    /// <summary>Metal look 0..1; null keeps the material's</summary>
    public float? Metallic { get; set; }
    /// <summary>Gloss 0..1; null keeps the material's</summary>
    public float? Gloss { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsDefault => Opacity >= 0.999f && Metallic is null && Gloss is null;

    public RegionLook Clone() => (RegionLook)MemberwiseClone();
}

/// <summary>Material edits for every costume: "esf009_001" → ("00 Head|esf_Hair00" → edit). Saved as color_edits.json.</summary>
public sealed class MaterialEditStore
{
    private static string FilePath => Environment.GetEnvironmentVariable("SF6_EDITS_FILE") ?? Path.Combine(AppContext.BaseDirectory, "color_edits.json");   // env: tests
    private Dictionary<string, Dictionary<string, MaterialEdit>> _all = [];
    private bool _dirty;
    private DateTime _lastSave;
    public bool ReadOnly { get; init; }

    public static MaterialEditStore Load(bool readOnly = false)
    {
        var s = new MaterialEditStore { ReadOnly = readOnly };
        try
        {
            if (File.Exists(FilePath))
                s._all = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, MaterialEdit>>>(File.ReadAllText(FilePath)) ?? [];
        }
        catch { s._all = []; }
        return s;
    }

    /// <summary>
    /// Key for one costume's edits. Vanilla uses "esf009_001"; a costume modified by a mod uses "esf009_001@&lt;hash&gt;"
    /// so each mod keeps its own colors and transparency without leaking into vanilla or another mod when uninstalled.
    /// </summary>
    public static string CostumeKey(int character, int costume, string? modId = null) =>
        string.IsNullOrEmpty(modId) ? $"esf{character:000}_{costume:000}" : $"esf{character:000}_{costume:000}@{modId}";

    public static string MaterialKey(string partLabel, string material) => $"{partLabel}|{material}";

    /// <summary>The edits of one color number of a costume: its color preset's slots ("type|material|slot" → R, G, B),
    /// written into that color's cmd_NNN.user.2 on export. Other color numbers keep their own colors.</summary>
    public static string PresetKey(int character, int costume, int color, string? modId = null) =>
        $"{CostumeKey(character, costume, modId)}_cmd_{color:000}";

    /// <summary>
    /// Stable content fingerprint (8 lowercase hex chars) of the mod files active on this costume's parts, or null when
    /// the costume is completely vanilla. Identical whether the mod is installed loose in Fluffy, packed in a patch .pak,
    /// or imported as a .zip in the editor, and unchanged across reinstalls or app updates.
    /// </summary>
    public static string? ModFingerprint(GameFileSystem vfs, IReadOnlyList<CostumePart> parts)
    {
        var modFiles = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in parts)
        {
            if (vfs.IsModFile(part.Location)) modFiles.Add(PathUtil.Normalize(part.MeshPath));
            var mdfPath = part.MdfPath ?? Sf6Paths.MdfForMesh(part.MeshPath);
            if (vfs.Locate(mdfPath) is { } mdfLoc && vfs.IsModFile(mdfLoc)) modFiles.Add(PathUtil.Normalize(mdfPath));
        }
        // Pure texture-swap mod (no .mesh or .mdf2 replaced): check ALBD textures referenced by the costume's .mdf2 files
        if (modFiles.Count == 0)
        {
            foreach (var part in parts)
            {
                var mdfPath = part.MdfPath ?? Sf6Paths.MdfForMesh(part.MeshPath);
                if (vfs.ReadFile(mdfPath) is not { } mdfBytes) continue;
                try
                {
                    foreach (var mat in Mdf2File.Read(mdfBytes))
                    {
                        var tex = mat.FindTexture(["ALBD", "BaseMetalMap", "BaseDielectricMap"]);
                        if (tex is null || tex.StartsWith("systems/rendering/", StringComparison.OrdinalIgnoreCase)) continue;
                        if (Sf6Paths.ResolveTexture(vfs, tex) is { } tloc && vfs.IsModFile(tloc)) modFiles.Add(PathUtil.Normalize(tloc.Path));
                    }
                }
                catch { }
            }
        }
        if (modFiles.Count == 0) return null;

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var path in modFiles)
        {
            sha.AppendData(Encoding.UTF8.GetBytes(path));
            sha.AppendData([0]);
            if (vfs.ReadFile(path) is { } bytes) sha.AppendData(bytes);
        }
        return Convert.ToHexString(sha.GetHashAndReset(), 0, 4).ToLowerInvariant();
    }

    /// <summary>The new slot colors (sRGB) of one color number, as <see cref="SF6Viewer.Formats.Rsz.CostumeColorPreset.Patch"/> takes them</summary>
    public Dictionary<string, Vector3> PresetColors(int character, int costume, int color, string? modId = null) =>
        _all.TryGetValue(PresetKey(character, costume, color, modId), out var d)
            ? d.Where(kv => kv.Value.Enabled).ToDictionary(kv => kv.Key, kv => kv.Value.Srgb)
            : [];

    /// <summary>Every color number of a costume that has slot edits</summary>
    public Dictionary<int, Dictionary<string, Vector3>> AllPresetColors(int character, int costume, string? modId = null)
    {
        var result = new Dictionary<int, Dictionary<string, Vector3>>();
        string prefix = $"{CostumeKey(character, costume, modId)}_cmd_";
        foreach (var key in _all.Keys)
            if (key.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(key[prefix.Length..], out int n)
                && PresetColors(character, costume, n, modId) is { Count: > 0 } c)
                result[n] = c;
        return result;
    }

    /// <summary>Whether a costume (and optional mod scope) has any saved material or per-color preset edits.</summary>
    public bool HasEdits(int character, int costume, string? modId = null)
    {
        if (_all.TryGetValue(CostumeKey(character, costume, modId), out var d) && d.Count > 0) return true;
        string prefix = $"{CostumeKey(character, costume, modId)}_cmd_";
        return _all.Any(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal) && kv.Value.Count > 0);
    }

    /// <summary>Copies material and per-color preset edits from one scope (e.g. legacy/vanilla) into another (e.g. a mod).</summary>
    public void CopyCostumeEdits(int character, int costume, string? fromModId, string? toModId)
    {
        string srcKey = CostumeKey(character, costume, fromModId);
        string dstKey = CostumeKey(character, costume, toModId);
        if (srcKey == dstKey) return;
        if (_all.TryGetValue(srcKey, out var src) && src.Count > 0)
        {
            var dst = For(dstKey);
            foreach (var (k, v) in src) dst[k] = v.Clone();
        }
        string srcPrefix = $"{srcKey}_cmd_";
        foreach (var key in _all.Keys.Where(k => k.StartsWith(srcPrefix, StringComparison.Ordinal)).ToList())
        {
            if (!int.TryParse(key[srcPrefix.Length..], out int color) || _all[key].Count == 0) continue;
            var dst = For(PresetKey(character, costume, color, toModId));
            foreach (var (k, v) in _all[key]) dst[k] = v.Clone();
        }
        MarkChanged();
    }
    /// <summary>The entry of a costume's edits that holds the skin shine and sweat (not a material)</summary>
    public const string SkinKey = "*skin";

    /// <summary>The edits of one costume (created when missing); changes to it are saved by <see cref="MarkChanged"/>.</summary>
    public Dictionary<string, MaterialEdit> For(string costumeKey)
    {
        if (!_all.TryGetValue(costumeKey, out var d)) _all[costumeKey] = d = [];
        return d;
    }

    public void MarkChanged() { _dirty = true; Revision++; }
    /// <summary>Counts the changes of this run (real mode follows them)</summary>
    public int Revision { get; private set; }

    /// <summary>Called every frame: writes the file at most once a second while something changed.</summary>
    public void SaveIfChanged(bool force = false)
    {
        if (!_dirty || ReadOnly || (!force && (DateTime.UtcNow - _lastSave).TotalSeconds < 1)) return;
        _dirty = false;
        _lastSave = DateTime.UtcNow;
        try
        {
            foreach (var k in _all.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key).ToList()) _all.Remove(k);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_all, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}
