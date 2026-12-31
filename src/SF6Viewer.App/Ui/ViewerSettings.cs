using System.Text.Json;

namespace SF6Viewer.App.Ui;

public sealed class ViewerSettings
{
    public string GameRoot { get; set; } = "";
    /// <summary>Fluffy Mod Manager's SF6 folder (installed.ini, Mods) for Tools > Mods without Fluffy's pak edits</summary>
    public string FluffyFolder { get; set; } = "";
    /// <summary>Mods without Fluffy's pak edits: installed mods left out, Mods-folder mods put in, and their option folders</summary>
    public List<string> ModPakOff { get; set; } = [];
    public List<string> ModPakOn { get; set; } = [];
    public Dictionary<string, int> ModPakOptions { get; set; } = [];
    /// <summary>"auto", "zh" or "en"</summary>
    public string Language { get; set; } = "auto";
    public string LastTexPath { get; set; } = "";
    public string LastManualMesh { get; set; } = "";
    public int LastCharacter { get; set; } = 1;
    public int LastCostume { get; set; } = 1;
    public int LastColor { get; set; } = 1;   // -1 = no tint
    public float AmbientIntensity { get; set; } = 0.35f;
    public float LightYaw { get; set; } = 0.6f;
    public float LightPitch { get; set; } = 0.8f;
    public bool Wireframe { get; set; }
    public bool NormalMaps { get; set; } = true;
    public int ViewMode { get; set; }
    public int MaxTextureSize { get; set; } = 4096;
    public float Specular { get; set; } = 1f;
    public float RoughnessScale { get; set; } = 1f;
    public float SkinBump { get; set; } = 0.5f;
    public bool Physics { get; set; } = true;
    public bool Shadows { get; set; } = true;
    public bool PostEffects { get; set; } = true;
    public bool AmbientOcclusion { get; set; } = true;
    public float AoStrength { get; set; } = 0.7f;
    public float Bloom { get; set; } = 0.15f;
    public float Exposure { get; set; } = 1f;
    public float Vignette { get; set; } = 0.3f;
    public int Tonemap { get; set; }
    public float PhysicsAmount { get; set; } = 1f;
    public float PhysicsGravityScale { get; set; } = 1f;
    /// <summary>While the Edit tab is open, stand the model in its bind pose (T-pose) instead of playing the motion</summary>
    public bool EditTPose { get; set; }
    /// <summary>Show no model when files have problems that commonly make the game show none (see CpuModel.Errors)</summary>
    public bool StrictMode { get; set; }
    /// <summary>Key-light yaw relative to the camera when the desktop pet was launched, so the pet is lit as the viewer looked</summary>
    public float? PetLightRelYaw { get; set; }
    /// <summary>Look for a newer release on GitHub at startup (see Updater)</summary>
    public bool CheckUpdates { get; set; } = true;
    /// <summary>Interface (text and controls) size, 1 = normal; 0 = automatic (Windows' display scaling, e.g. 150-200 %
    /// on 4K screens). Text is sharp at this size after a restart.</summary>
    public float UiScale { get; set; }
    /// <summary>The size in use: the chosen one, or Windows' display scaling</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public float EffectiveUiScale => UiScale > 0 ? UiScale : Dpi.SystemScale;
    /// <summary>Width of the left panel in pixels (dragged at its right edge); 0 = the default for the interface size</summary>
    public float PanelWidth { get; set; }
    /// <summary>"Skip this version": no reminder for this release tag</summary>
    public string SkippedVersion { get; set; } = "";
    /// <summary>The bubble that points at the Tools tab's mod repair was closed (or the repair section was seen)</summary>
    public bool RepairHintSeen { get; set; }
    /// <summary>Real mode: the game's picture goes into the viewer's 3D view (off: a window of its own)</summary>
    public bool RealModeInside { get; set; } = true;
    /// <summary>Real mode starts by itself with the viewer</summary>
    public bool RealModeAutoStart { get; set; }

    private static string FilePath => Path.Combine(AppContext.BaseDirectory, "viewer_settings.json");

    public static ViewerSettings Load()
    {
        try { return JsonSerializer.Deserialize<ViewerSettings>(File.ReadAllText(FilePath)) ?? new(); }
        catch { return new(); }
    }

    /// <summary>The desktop pet reads the viewer's settings but never writes them.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool ReadOnly { get; set; }

    public void Save()
    {
        if (ReadOnly) return;
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })); }
        catch { /* best effort */ }
    }
}
