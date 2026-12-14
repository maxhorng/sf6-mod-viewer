using SF6Viewer.Formats.Physics;
using System.Collections.Concurrent;
using System.Numerics;
using SF6Viewer.Formats.Mdf;
using SF6Viewer.Formats.Mesh;
using SF6Viewer.Formats.Rsz;
using SF6Viewer.Formats.Tex;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App.Rendering;

/// <param name="Tint">Costume colors (8 slots): xyz = linear color (0.5 = neutral), w = blend weight (0 = no tint). null = no color preset.</param>
/// <param name="WholeTint">Hair materials with no CMASK: slot 0 tints the whole material</param>
/// <param name="SoftAlpha">Hair: transparency is used as coverage (soft edges) instead of a hard cutoff</param>
public sealed record CpuMaterial(string Name, string? AlbedoKey, string? NormalKey, string? AtosKey, bool TwoSided, bool AlphaTest, float AlphaRef,
    bool Hidden = false, string? CmaskKey = null, string? Cmask2Key = null, Vector4[]? Tint = null, bool WholeTint = false, bool SoftAlpha = false,
    SurfaceKind Surface = SurfaceKind.Opaque, float Metallic = 0, bool Skin = false, float RoughnessMul = 1, bool Eye = false, Vector3? BaseColor = null, float SpecMul = 1, bool CmaskUv1 = false, bool TintLayers = false,
    float? Detail = null, float SkinRoughnessProp = 1, float SkinSweat = 0, bool AlbedoBaked = false, bool AtosBaked = false);

/// <summary>Sheer = see-through cloth (ATOS red is opacity); Glass = mostly clear and glossy.</summary>
public enum SurfaceKind { Opaque = 0, Sheer = 1, Glass = 2 }

/// <summary>Parsed texture. Rgba is set for single-mip textures (decoded up front so the GPU can generate mipmaps).</summary>
public sealed record LoadedTexture(TexFile Tex, byte[]? Rgba);

public sealed class CpuPart
{
    public required string Label { get; init; }
    public required string MeshPath { get; init; }
    public required FileLocation Location { get; init; }
    public required MeshData Mesh { get; init; }
    public required List<CpuMaterial> Materials { get; init; }   // indexed by the mesh's material index
    /// <summary>The game's physics settings for this part (hair / cloth strands, jiggle, collision shapes), if any.</summary>
    public ChainFile? Chain { get; init; }
    public string? ChainPath { get; init; }
    /// <summary>The game's joint drivers for this part (helper joints moved by the joints they sit at)</summary>
    public List<SF6Viewer.Formats.Motion.JointDriver> Drivers { get; init; } = [];
    /// <summary>The material file read for this part (null when it had none and materials were borrowed)</summary>
    public string? MdfPath { get; init; }
}

public sealed class CpuModel
{
    public List<CpuPart> Parts { get; } = [];
    /// <summary>Textures read in this load (key → data). Textures already on the GPU are not read again.</summary>
    public Dictionary<string, LoadedTexture> NewTextures { get; } = [];
    public List<string> Warnings { get; } = [];
    /// <summary>
    /// The warnings that commonly make the game itself show no character (strict mode hides the model for them):
    /// a file that doesn't parse, mesh materials its .mdf2 doesn't define, a missing material file or texture,
    /// a physics file of the wrong version. The viewer otherwise works around them.
    /// </summary>
    public List<string> Errors { get; } = [];

    public void Fatal(string text)
    {
        lock (Warnings) { Warnings.Add(text); Errors.Add(text); }
    }
    public Vector3 BoundsMin = new(float.MaxValue), BoundsMax = new(float.MinValue);
}

/// <summary>
/// Runs on a background thread: reads mesh, mdf2, and tex files and parses them into CPU data.
/// Uploading to the GPU happens on the main thread (ModelRenderer.Apply).
/// </summary>
public static class ModelLoader
{
    public static readonly string[] AlbedoTypes = ["BaseDielectricMap", "BaseAnisoShiftMap", "BaseMetalMap", "BaseAlphaMap", "BaseColorMap"];
    public static readonly string[] NormalTypes = ["NormalRoughnessCavityMap", "NormalRoughnessMap", "NormalRoughnessTranslucentMap"];
    private static readonly string[] AtosTypes = ["AlphaTranslucentOcclusionSSSMap", "AlphaTranslucentOcclusionCavityMap"];

    /// <summary>"esf004_001_02.mesh.230110883" → 2</summary>
    private static int PartNumber(string meshPath)
    {
        var name = Path.GetFileName(meshPath);
        var bits = name[..name.IndexOf('.')].Split('_');
        return bits.Length >= 3 && int.TryParse(bits[2], out int n) ? n : -1;
    }

    /// <summary>The same part's material file from another costume of the character that covers the most of these material names.</summary>
    private static (string path, List<MdfMaterial> mats)? FallbackMdf(GameFileSystem vfs, string mdfPath, IReadOnlyList<string> names)
    {
        var m = System.Text.RegularExpressions.Regex.Match(mdfPath.Replace('\\', '/'), @"esf(\d{3})/(\d{3})/(\d{2})/", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        string ch = m.Groups[1].Value, own = m.Groups[2].Value, part = m.Groups[3].Value;
        (string, List<MdfMaterial>)? best = null;
        int bestHits = 0;
        for (int c = 0; c <= 30; c++)
        {
            string cs = c.ToString("000");
            if (cs == own) continue;
            var path = $"natives/stm/product/model/esf/esf{ch}/{cs}/{part}/esf{ch}_{cs}_{part}_v00.mdf2.{Sf6Paths.Mdf2Version}";
            byte[]? bytes;
            try { bytes = vfs.ReadFile(path); } catch { continue; }
            if (bytes is null) continue;
            List<MdfMaterial> mats;
            try { mats = Mdf2File.Read(bytes); } catch { continue; }
            int hits = names.Count(n => mats.Any(x => x.Name == n));
            if (hits > bestHits) { bestHits = hits; best = (path, mats); }
        }
        return best;
    }

    /// <summary>The material's BaseColor multiplies its albedo (Mai 003's satin robe: 0.65 gray); 1 = none</summary>
    private static Vector3? BaseColorOf(MdfMaterial m)
    {
        if (!m.Properties.TryGetValue("BaseColor", out var c) || c.Length < 3) return null;
        var v = Vector3.Clamp(new Vector3(c[0], c[1], c[2]), new Vector3(0.3f), Vector3.One);
        return v == Vector3.One ? null : v;
    }

    /// <summary>Hair highlight strength from the material's PrimalySpecularColor (0.5 typical; Ryu's dark hair 0.12,
    /// which otherwise reads as gray sheen)</summary>
    private static float HairSpecular(MdfMaterial m)
    {
        if (!m.ShaderPath.Contains("Hair", StringComparison.OrdinalIgnoreCase)
            || !m.Properties.TryGetValue("PrimalySpecularColor", out var c) || c.Length < 3) return 1;
        return Math.Clamp(MathF.Max(c[0], MathF.Max(c[1], c[2])) / 0.5f, 0.2f, 1.2f);
    }

    /// <summary>
    /// Skin gloss. The game layers detail maps whose roughness is a material property (vanilla 0.3; "oil skin" mods set
    /// 0 - 0.1), scales by the skin's Roughness property (vanilla 1; oil-skin mods 0.5, "shine" 0.75) and adds sweat
    /// (Sweat_Rate). Approximated as a multiplier on the NRRC roughness.
    /// </summary>
    public static float SkinRoughnessMul(float? detail, float roughness, float sweat)
    {
        float mul = detail is float d ? 0.5f + Math.Clamp(d, 0, 1) : 1;   // detail 0.3 → 0.8, 0 → 0.5
        mul *= Math.Clamp(roughness, 0.05f, 2f);
        if (sweat > 0) mul /= 1 + Math.Min(sweat, 2) * 0.35f;              // sweaty / oiled skin
        return mul;
    }

    private static (float? detail, float roughness, float sweat) SkinProps(MdfMaterial m, bool skin)
    {
        var detail = m.Properties.Where(p => p.Key.Contains("DetailMap", StringComparison.OrdinalIgnoreCase)
                                             && p.Key.EndsWith("_Roughness", StringComparison.OrdinalIgnoreCase) && p.Value.Length > 0)
                                 .Select(p => p.Value[0]).ToList();
        float rough = skin && m.Properties.TryGetValue("Roughness", out var r) && r.Length > 0 ? r[0] : 1;
        float sweat = m.Properties.TryGetValue("Sweat_Rate", out var sw) && sw.Length > 0 ? sw[0] : 0;
        return (detail.Count > 0 ? detail.Average() : null, rough, sweat);
    }

    /// <summary>Slots with BlendRate 0 count as off, except on hair: Manon 003 color 1's back hair and braid are pink in
    /// game with BlendRate 0, but full weight elsewhere paints the face (Arjun color 1: a red face from slot 7).</summary>
    private static ColorSlot[]? ZeroRateOff(ColorSlot[]? s)
    {
        if (s is null || !s.Any(x => x.ZeroRate)) return s;
        var c = (ColorSlot[])s.Clone();
        for (int i = 0; i < c.Length; i++) if (c[i].ZeroRate) c[i] = c[i] with { Weight = 0, Enabled = false };
        return c;
    }

    internal static Vector3 ToLinear(Vector3 c)
    {
        static float L(float v) => v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
        return new Vector3(L(c.X), L(c.Y), L(c.Z));
    }

    /// <summary>Key for a texture's GPU cache: file location plus timestamp. A changed loose file gets a new key and is reloaded automatically.</summary>
    public static string TextureKey(FileLocation loc) => $"{loc.Container}|{loc.Path}|{loc.TimestampUtc.Ticks}";

    /// <param name="presetPath">Color preset (cmd_NNN.user.2) path, or null for no tint</param>
    /// <param name="readTextures">false: materials and meshes only (the mod exporter reads the textures it needs itself)</param>
    /// <param name="presetColors">New colors for some of the preset's slots (the Recolor tab's per-color edits), or null</param>
    public static CpuModel Load(GameFileSystem vfs, IReadOnlyList<CostumePart> parts, IReadOnlySet<string> gpuTextureKeys, string? presetPath = null, bool readTextures = true,
                                IReadOnlyDictionary<string, Vector3>? presetColors = null)
    {
        var model = new CpuModel();
        var texturesToRead = new ConcurrentDictionary<string, FileLocation>();

        CostumeColorPreset? preset = null, basePreset = null;
        if (presetPath is not null)
        {
            try
            {
                if (vfs.ReadFile(presetPath) is { } bytes)
                    preset = CostumeColorPreset.Read(presetColors is { Count: > 0 } ? CostumeColorPreset.Patch(bytes, presetColors) : bytes);
                else model.Warnings.Add("Color preset not found: " + Path.GetFileName(presetPath));
            }
            catch (Exception ex) { model.Warnings.Add($"Color preset: {ex.Message}"); }

            // Color 1 (cmd_001) on some costumes (A.K.I. 001/004, Jamie 004, Ingrid 002) is only a partial/stale delta on top
            // of the costume's base preset cmd_000; load cmd_000 as the fallback layer beneath cmd_001's enabled slots
            // (only when cmd_001 isn't a mod replacement and cmd_000 actually carries non-neutral colors).
            if (presetPath.EndsWith("_cmd_001.user.2", StringComparison.OrdinalIgnoreCase))
            {
                var pLoc = vfs.Locate(presetPath);
                var basePath = presetPath[..^"_cmd_001.user.2".Length] + "_cmd_000.user.2";
                var bLoc = vfs.Locate(basePath);
                if (bLoc is not null && (pLoc is null || !vfs.IsModFile(pLoc) || vfs.IsModFile(bLoc)))
                {
                    try
                    {
                        if (vfs.ReadFile(basePath) is { } bBytes)
                        {
                            var bp = CostumeColorPreset.Read(bBytes);
                            bool hasAny = bp.Clusters.Any(c => c.Slots.Any(s => s.Weight > 0 && Vector3.Distance(s.Color, new Vector3(0.73f)) > 0.05f));
                            if (hasAny) basePreset = bp;
                        }
                    }
                    catch (Exception) { }
                }
            }
        }

        // Skin color: some bodies leave their skin slot disabled (Dee Jay 002) and take the head's skin color in game
        ColorSlot? headSkin = null;
        var bodySkinFromFace = new List<Vector4[]>();
        if (preset is not null)
        {
            var headSlots = ZeroRateOff(preset.Find(0, "esf_Head00"));
            if ((headSlots is null || !headSlots[0].Enabled) && basePreset is not null)
            {
                var bHead = ZeroRateOff(basePreset.Find(0, "esf_Head00"));
                if (bHead is not null && bHead[0].Enabled) headSlots = bHead;
            }
            if (headSlots is null || !headSlots[0].Enabled)
            {
                var headPart = parts.FirstOrDefault(p => PartNumber(p.MeshPath) == 0 && p.SourcePresetPath is not null);
                try { if (headPart is not null) headSlots = ZeroRateOff(CostumeColorPreset.Read(vfs.ReadFile(headPart.SourcePresetPath!)!).Find(0, "esf_Head00")); } catch (Exception) { }
            }
            if (headSlots is not null && headSlots[0].Enabled) headSkin = headSlots[0];   // a disabled head slot 0 may be unused (A.K.I.: bright red)
        }

        var chainCache = new Dictionary<string, ChainFile>(StringComparer.OrdinalIgnoreCase);   // a mod chain file shared by parts is one object
        foreach (var part in parts)
        {
            try
            {
                var meshBytes = vfs.ReadFile(part.MeshPath) ?? throw new FileNotFoundException(part.MeshPath);
                var mesh = MeshFile.Read(meshBytes);

                List<MdfMaterial> mdf = [];
                var mdfPath = part.MdfPath ?? Sf6Paths.MdfForMesh(part.MeshPath);
                bool hasMdf = false;
                if (vfs.ReadFile(mdfPath) is { } mdfBytes) { mdf = Mdf2File.Read(mdfBytes); hasMdf = true; }
                // No material file (a mod that only ships the mesh, or a broken pak entry), or materials missing from it:
                // borrow from the same part of the character's other costumes, the one that knows most of the names
                var missing = mesh.MaterialNames.Where(n => mdf.All(x => x.Name != n)).ToHashSet();
                if (missing.Count > 0 && FallbackMdf(vfs, mdfPath, mesh.MaterialNames) is { } fb)
                {
                    mdf.AddRange(fb.mats.Where(x => missing.Contains(x.Name)));
                    bool noMdf = mdf.Count == fb.mats.Count(x => missing.Contains(x.Name));
                    // No .mdf2 at all next to the mesh happens in vanilla too (Luke 003's and Manon 002's heads, Lily 005's
                    // hair): the game finds the material elsewhere, so only a mismatch with an existing one counts as broken
                    (noMdf ? (Action<string>)model.Warnings.Add : model.Fatal)(noMdf
                        ? $"{part.Label}: no material file, using {Path.GetFileName(fb.path)}"
                        // The mod's mesh names materials its .mdf2 doesn't define: the mod's own .mdf2 (usually a
                        // required option in Fluffy) isn't installed, so the game can't map them to the mod's textures either
                        : $"{part.Label}: {missing.Count} of {mesh.MaterialNames.Count} mesh materials are not in {Path.GetFileName(mdfPath)}"
                          + $" ({vfs.Locate(mdfPath)?.Origin}). A required mod option (its .mdf2) is probably not installed. Borrowed from {Path.GetFileName(fb.path)}.");
                }
                else if (mdf.Count == 0) model.Fatal($"{part.Label}: no material file ({Path.GetFileName(mdfPath)})");

                int partNumber = PartNumber(part.MeshPath);
                CostumeColorPreset? sourcePreset = null;
                if (presetPath is not null && part.SourcePresetPath is not null)
                    try { sourcePreset = CostumeColorPreset.Read(vfs.ReadFile(part.SourcePresetPath)!); } catch (Exception) { }
                var mats = new List<CpuMaterial>();
                foreach (var matName in mesh.MaterialNames)
                {
                    var m = mdf.FirstOrDefault(x => x.Name == matName);
                    if (m is null) { mats.Add(new CpuMaterial(matName, null, null, null, true, false, 0.5f)); continue; }

                    string? Key(string[] types)
                    {
                        var p = m.FindTexture(types);
                        if (p is null || p.StartsWith("systems/rendering/", StringComparison.OrdinalIgnoreCase)) return null;
                        var loc = Sf6Paths.ResolveTexture(vfs, p);
                        if (loc is null) { model.Fatal($"Texture not found: {p}"); return null; }
                        var key = TextureKey(loc);
                        if (!gpuTextureKeys.Contains(key)) texturesToRead.TryAdd(key, loc);
                        return key;
                    }

                    float? rawAlphaRef = m.Properties.TryGetValue("AlphaTestRef", out var ar) && ar.Length > 0 ? ar[0] : null;
                    float alphaRef = rawAlphaRef is > 0 ? rawAlphaRef.Value : 0.5f;
                    float dissolve = m.Properties.TryGetValue("AlphaTest_DissolveRate", out var dr) && dr.Length > 0 ? dr[0] : 0f;
                    // Transparent overlay materials (eye shadow, tear film) need alpha blending; hidden for now so they don't cover the eyes
                    bool hidden = m.ShaderPath.Contains("EyeTransparent", StringComparison.OrdinalIgnoreCase)
                                  || m.ShaderPath.Contains("EyeTear", StringComparison.OrdinalIgnoreCase);
                    string shader = Path.GetFileName(m.ShaderPath);
                    bool Has(string s) => shader.Contains(s, StringComparison.OrdinalIgnoreCase);
                    bool ditherSheer = m.AlphaTest && dissolve >= 0.8f && (rawAlphaRef ?? 0.5f) <= 0.05f;
                    var surface = Has("SeeThrough") || ditherSheer ? SurfaceKind.Sheer
                                : Has("Glass") || Has("Tranparent") || Has("Transparent") ? SurfaceKind.Glass : SurfaceKind.Opaque;
                    // Holographic / metal shaders: use the material's Metallic value
                    float metallic = (Has("Holo") || Has("Metal") || surface == SurfaceKind.Glass)
                                     && m.Properties.TryGetValue("Metallic", out var mv) && mv.Length > 0 ? Math.Clamp(mv[0], 0, 1) : 0;
                    string? cmask = Key(["CustomizeColor_Mask"]), cmask2 = Key(["CustomizeColor_Mask2"]);
                    // Per slot: an enabled preset color wins; otherwise the material's own CustomizeColor_N default
                    // (e.g. eye color, or a hair color baked into the mdf2). A disabled preset slot does not override.
                    Vector4[]? tint = null;
                    if (presetPath is not null)
                    {
                        var slots = preset?.Find(partNumber, matName);
                        var srcSlots = sourcePreset?.Find(partNumber, matName);
                        var baseSlots = basePreset?.Find(partNumber, matName);
                        bool isHairMat = m.ShaderPath.Contains("Hair", StringComparison.OrdinalIgnoreCase);
                        if (!isHairMat) { slots = ZeroRateOff(slots); srcSlots = ZeroRateOff(srcSlots); baseSlots = ZeroRateOff(baseSlots); }
                        var t = new Vector4[8];
                        bool any = false;
                        bool skinMat = Has("Character_Body") || Has("Character_Face");
                        for (int i = 0; i < 8; i++)
                        {
                            t[i] = new Vector4(0.5f, 0.5f, 0.5f, 0);
                            // If the mdf2 turns this slot off (BlendRate == 0, e.g. Jamie's drink-level-4 face flush on slot 7),
                            // non-hair materials keep it off unless the preset explicitly enabled a positive BlendRate.
                            bool mdfZeroRate = !isHairMat && m.Properties.TryGetValue($"CustomizeColor_{i}_BlendRate", out var mbr) && mbr.Length > 0 && mbr[0] <= 0f;
                            float EffectiveWeight(ColorSlot s) => mdfZeroRate && !s.ExplicitRate ? 0f : s.Weight;

                            // Disabled fallback: when cmd_000 exists for this material beneath cmd_001, cmd_000's value wins
                            // over cmd_001's disabled leftover (fixing A.K.I. 001 grey cloth + bright-red face & Ingrid 002).
                            ColorSlot? off = baseSlots is not null
                                ? (baseSlots[i].Weight > 0 ? baseSlots[i] : (ColorSlot?)null)
                                : (slots is not null && slots[i].Weight > 0 ? slots[i] : srcSlots is not null && srcSlots[i].Weight > 0 ? srcSlots[i] : (ColorSlot?)null);
                            // Mod material files often set every CustomizeColor to pure white: a placeholder, and the preset's own
                            // (disabled) color is what the game shows (Mai 003: lips, brows, eye liner, robe). Skin tone (slot 0
                            // of the face/body) also uses (1,1,1) as a mod placeholder, while disabled bright-red skin leftovers
                            // (A.K.I. C1 cmd_001) must never be applied.
                            bool redSkinLeftover = skinMat && i == 0 && off is { } ro && ro.Color.X > 0.85f && ro.Color.Y < 0.3f && ro.Color.Z < 0.3f;
                            bool whitePlaceholder = (off is not null || (skinMat && i == 0))
                                && m.Properties.TryGetValue($"CustomizeColor_{i}", out var wv) && wv.Length >= 3 && wv[0] > 0.99f && wv[1] > 0.99f && wv[2] > 0.99f;
                            // Preset colors are sRGB bytes; the shader multiplies in linear space (sRGB 0.73 = linear 0.5 = neutral).
                            // mdf2 CustomizeColor_N values are already linear (default 0.5).
                            if (slots is not null && slots[i].Enabled) { float w = EffectiveWeight(slots[i]); t[i] = new Vector4(ToLinear(slots[i].Color), w); any |= w > 0; continue; }
                            if (srcSlots is not null && srcSlots[i].Enabled) { float w = EffectiveWeight(srcSlots[i]); t[i] = new Vector4(ToLinear(srcSlots[i].Color), w); any |= w > 0; continue; }
                            if (baseSlots is not null && baseSlots[i].Enabled) { float w = EffectiveWeight(baseSlots[i]); t[i] = new Vector4(ToLinear(baseSlots[i].Color), w); any |= w > 0; continue; }
                            if (!whitePlaceholder && m.Properties.TryGetValue($"CustomizeColor_{i}", out var v) && v.Length >= 3
                                && Vector3.Distance(new Vector3(v[0], v[1], v[2]), new Vector3(0.5f)) >= 0.02f)
                            {
                                float rate = m.Properties.TryGetValue($"CustomizeColor_{i}_BlendRate", out var br) && br.Length > 0 ? br[0] : 1;
                                t[i] = new Vector4(v[0], v[1], v[2], rate);
                                any |= rate > 0;
                                continue;
                            }
                            // A disabled slot's color still shows in game, below the material's own color
                            if (off is { } o && !redSkinLeftover) { float w = EffectiveWeight(o); t[i] = new Vector4(ToLinear(o.Color), w); any |= w > 0; }
                        }
                        if (Has("Character_Body") && slots?[0].Enabled != true && srcSlots?[0].Enabled != true && baseSlots?[0].Enabled != true)
                        {
                            if (headSkin is { } hs) { t[0] = new Vector4(ToLinear(hs.Color), hs.Weight); any = true; }
                            // No preset skin color for the body: it shows the face's skin tone in game. A mod body mdf2 with
                            // CustomizeColor_0 = 1.0 white next to a vanilla face (0.5) otherwise renders twice as bright
                            // (Juri 003 bunny + skin mods), so the face's final slot 0 is copied over after all parts load.
                            // Only for that white placeholder: a body with its own skin value keeps it (Juri 002, Mai)
                            else if (m.Properties.TryGetValue("CustomizeColor_0", out var bw) && bw.Length >= 3 && bw[0] > 0.99f && bw[1] > 0.99f && bw[2] > 0.99f)
                            { bodySkinFromFace.Add(t); any = true; }
                        }
                        if (any) tint = t;
                    }
                    if (Environment.GetEnvironmentVariable("SF6_DEBUG_TINT") is not null)
                        Console.WriteLine($"tint {part.Label} {matName}: " + (tint is null ? "none" : string.Join(" ", tint.Select(v => $"({v.X:F2},{v.Y:F2},{v.Z:F2})x{v.W:F1}"))) + $" cmask={cmask is not null}");
                    bool wholeTint = tint is not null && cmask is null && m.ShaderPath.Contains("Hair", StringComparison.OrdinalIgnoreCase);
                    bool isSkin = Has("Character_Body") || Has("Character_Face");
                    var (detail, skinRough, sweat) = SkinProps(m, isSkin);
                    mats.Add(new CpuMaterial(matName, Key(AlbedoTypes), Key(NormalTypes), Key(AtosTypes), m.TwoSided, m.AlphaTest, alphaRef, hidden,
                        cmask, cmask2, tint, wholeTint, SoftAlpha: m.ShaderPath.Contains("Hair", StringComparison.OrdinalIgnoreCase),
                        Surface: surface, Metallic: metallic, Skin: isSkin,
                        RoughnessMul: SkinRoughnessMul(detail, skinRough, sweat), Detail: detail, SkinRoughnessProp: skinRough, SkinSweat: sweat, Eye: Has("Character_Eye"), BaseColor: BaseColorOf(m), SpecMul: HairSpecular(m),
                        CmaskUv1: m.Properties.TryGetValue("CustomizeColor_UseSecondaryUV", out var su) && su.Length > 0 && su[0] > 0.5f,
                        TintLayers: m.Properties.TryGetValue("CustomizeColor_BlendSwitch", out var bs) && bs.Length > 0 && bs[0] < 0.5f,
                        // Textures of a loaded export of ours: its color / opacity edits are in them already
                        AlbedoBaked: m.FindTexture(AlbedoTypes) is { } ab && Editing.RecolorExporter.Baked(ab),
                        AtosBaked: m.FindTexture(AtosTypes) is { } at && Editing.RecolorExporter.Baked(at)));
                }

                // Physics: "<mesh name>_chain.chain.52" next to the mesh, or one folder up
                ChainFile? chain = null; string? chainPath = null;
                var meshPath = part.MeshPath.Replace('\\', '/');
                int dot = meshPath.IndexOf(".mesh", StringComparison.OrdinalIgnoreCase);
                if (dot > 0)
                {
                    string stem = meshPath[..dot], dir = Path.GetDirectoryName(stem)!.Replace('\\', '/'), name = Path.GetFileName(stem);
                    string up = Path.GetDirectoryName(dir)!.Replace('\\', '/');
                    foreach (var cand in new[] { $"{dir}/{name}_chain.chain.52", $"{up}/{name}_chain.chain.52" })
                    {
                        if (vfs.ReadFile(cand) is not { } cb) continue;
                        try { chain = ChainFile.Read(cb); chainPath = cand; }
                        catch (Exception ex) { model.Fatal($"{part.Label}: physics file: {ex.Message}"); }
                        break;
                    }
                    // A mod may ship its physics under another name, which the game finds through the mod's .user file
                    // (Ingrid 005 "Adina": adina7_005_01_chain.chain.52). A mod chain file in the same folders that drives
                    // more of this mesh's bones wins.
                    var boneNames = mesh.Bones.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
                    int Covered(ChainFile c) => c.Groups.Count(g => boneNames.Contains(g.TerminateNodeName));
                    int best = chain is null ? 0 : Covered(chain);
                    foreach (var cand in vfs.ListModFiles(dir, ".chain.52").Concat(vfs.ListModFiles(up, ".chain.52")))
                    {
                        if (string.Equals(cand, chainPath, StringComparison.OrdinalIgnoreCase)) continue;
                        try
                        {
                            if (!chainCache.TryGetValue(cand, out var c)) chainCache[cand] = c = ChainFile.Read(vfs.ReadFile(cand)!);
                            int n = Covered(c);
                            if (n > best) { best = n; chain = c; chainPath = cand; }
                        }
                        catch (Exception) { }   // not a readable chain file: keep looking
                    }
                    // Still nothing for a mesh with physics bones (a mod hair rigged like a stock hair of another outfit, whose
                    // .user points at that outfit's chain): the same part's chain from the fighter's other costumes that drives
                    // the most of its bones
                    if (best == 0 && boneNames.Any(b => b.Contains("_CH", StringComparison.Ordinal))
                        && System.Text.RegularExpressions.Regex.Match(name, @"^esf(\d{3})_\d{3}_(\d{2})$") is { Success: true } pm)
                    {
                        string fighter = pm.Groups[1].Value, partNo = pm.Groups[2].Value;
                        for (int co = 0; co < 100; co++)
                        {
                            string baseDir = $"natives/stm/product/model/esf/esf{fighter}/{co:000}";
                            string other = $"esf{fighter}_{co:000}_{partNo}_chain.chain.52";
                            foreach (var cand in new[] { $"{baseDir}/{partNo}/{other}", $"{baseDir}/{other}" })
                            {
                                if (string.Equals(cand, chainPath, StringComparison.OrdinalIgnoreCase) || !vfs.Exists(cand)) continue;
                                try
                                {
                                    if (!chainCache.TryGetValue(cand, out var c)) chainCache[cand] = c = ChainFile.Read(vfs.ReadFile(cand)!);
                                    int n = Covered(c);
                                    if (n > best) { best = n; chain = c; chainPath = cand; }
                                }
                                catch (Exception) { }
                            }
                        }
                        if (chain is not null && best > 0) model.Warnings.Add($"{part.Label}: no physics file of its own; using {Path.GetFileName(chainPath)}");
                    }
                }
                var drivers = new List<SF6Viewer.Formats.Motion.JointDriver>();
                if (dot > 0)
                {
                    // Joint drivers: "<mesh name>_jcs.user.2" one folder up (or next to the mesh) lists the .jcns files
                    string stem = meshPath[..dot], dir = Path.GetDirectoryName(stem)!.Replace('\\', '/'), name = Path.GetFileName(stem);
                    string up = Path.GetDirectoryName(dir)!.Replace('\\', '/');
                    foreach (var cand in new[] { $"{up}/{name}_jcs.user.2", $"{dir}/{name}_jcs.user.2" })
                    {
                        if (vfs.ReadFile(cand) is not { } ub) continue;
                        foreach (var jf in SF6Viewer.Formats.Motion.JointDriverFile.ListedFiles(ub))
                            try
                            {
                                if (vfs.ReadFile("natives/stm/" + jf + ".22") is { } jb) drivers.AddRange(SF6Viewer.Formats.Motion.JointDriverFile.Read(jb));
                            }
                            catch (Exception) { }   // not a driver file we can read: the joints just don't get its help
                        break;
                    }
                }
                model.Parts.Add(new CpuPart { Label = part.Label, MeshPath = part.MeshPath, Location = part.Location, Mesh = mesh, Materials = mats, Chain = chain, ChainPath = chainPath, MdfPath = hasMdf ? mdfPath : null, Drivers = drivers });
                model.BoundsMin = Vector3.Min(model.BoundsMin, mesh.BoundsMin);
                model.BoundsMax = Vector3.Max(model.BoundsMax, mesh.BoundsMax);
            }
            catch (Exception ex)
            {
                model.Fatal($"{part.Label}: {ex.Message}");
            }
        }

        if (bodySkinFromFace.Count > 0
            && model.Parts.SelectMany(p => p.Materials).FirstOrDefault(m => m.Name == "esf_Head00" && m.Skin) is { } face)
        {
            var skin = face.Tint?[0] ?? new Vector4(0.5f, 0.5f, 0.5f, 1);   // untinted face = as painted (neutral 0.5)
            foreach (var t in bodySkinFromFace) t[0] = skin;
        }

        if (!readTextures) return model;
        // Read and parse textures in parallel (pak reads are serialized; decompression and parsing run in parallel)
        var loaded = new ConcurrentDictionary<string, LoadedTexture>();
        Parallel.ForEach(texturesToRead, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2) }, kv =>
        {
            try
            {
                var bytes = vfs.ReadFile(kv.Value.Path);
                if (bytes is null) return;
                var tex = TexFile.Parse(bytes);
                // A single-mip texture (e.g. hair alpha) looks noisy and loses strands at a distance, so decode it to RGBA here and let the GPU build mips
                byte[]? rgba = null;
                if (tex.MipCount == 1 && Math.Max(tex.Width, tex.Height) > 64)
                {
                    try { rgba = TexDecoder.DecodeRgba32(tex); } catch (NotSupportedException) { }
                }
                loaded[kv.Key] = new LoadedTexture(tex, rgba);
            }
            catch (Exception ex)
            {
                model.Fatal($"{Path.GetFileName(kv.Value.Path)}: {ex.Message}");
            }
        });
        foreach (var kv in loaded) model.NewTextures[kv.Key] = kv.Value;
        return model;
    }
}
