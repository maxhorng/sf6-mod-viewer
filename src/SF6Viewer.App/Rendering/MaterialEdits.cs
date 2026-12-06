using System.Numerics;
using System.Text.Json;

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
    public bool ChangesOpacity => Opacity < 0.999f;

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

    public MaterialEdit Clone() => (MaterialEdit)MemberwiseClone();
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

    public static string CostumeKey(int character, int costume) => $"esf{character:000}_{costume:000}";
    public static string MaterialKey(string partLabel, string material) => $"{partLabel}|{material}";
    /// <summary>The edits of one color number of a costume: its color preset's slots ("type|material|slot" → R, G, B),
    /// written into that color's cmd_NNN.user.2 on export. Other color numbers keep their own colors.</summary>
    public static string PresetKey(int character, int costume, int color) => $"esf{character:000}_{costume:000}_cmd_{color:000}";

    /// <summary>The new slot colors (sRGB) of one color number, as <see cref="SF6Viewer.Formats.Rsz.CostumeColorPreset.Patch"/> takes them</summary>
    public Dictionary<string, Vector3> PresetColors(int character, int costume, int color) =>
        _all.TryGetValue(PresetKey(character, costume, color), out var d)
            ? d.Where(kv => kv.Value.Enabled).ToDictionary(kv => kv.Key, kv => kv.Value.Srgb)
            : [];

    /// <summary>Every color number of a costume that has slot edits</summary>
    public Dictionary<int, Dictionary<string, Vector3>> AllPresetColors(int character, int costume)
    {
        var result = new Dictionary<int, Dictionary<string, Vector3>>();
        string prefix = $"esf{character:000}_{costume:000}_cmd_";
        foreach (var key in _all.Keys)
            if (key.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(key[prefix.Length..], out int n)
                && PresetColors(character, costume, n) is { Count: > 0 } c)
                result[n] = c;
        return result;
    }
    /// <summary>The entry of a costume's edits that holds the skin shine and sweat (not a material)</summary>
    public const string SkinKey = "*skin";

    /// <summary>The edits of one costume (created when missing); changes to it are saved by <see cref="MarkChanged"/>.</summary>
    public Dictionary<string, MaterialEdit> For(string costumeKey)
    {
        if (!_all.TryGetValue(costumeKey, out var d)) _all[costumeKey] = d = [];
        return d;
    }

    public void MarkChanged() => _dirty = true;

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
