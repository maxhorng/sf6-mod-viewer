using System.IO.Compression;
using System.Numerics;
using System.Text;
using SF6Viewer.App.Rendering;
using SF6Viewer.Formats.Mdf;
using SF6Viewer.Formats.Mesh;
using SF6Viewer.Formats.Tex;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App.Editing;

public sealed record ExportRequest(
    GameFileSystem Vfs, int Character, int Costume, string? PresetPath, IReadOnlyDictionary<string, MaterialEdit> Edits,
    string OutputFolder, string ModName, string Author, string Description, byte[]? ScreenshotPng, bool IncludeModFiles, ExportFormat Format = ExportFormat.Auto,
    int? TargetCostume = null, IReadOnlyDictionary<int, Dictionary<string, Vector3>>? PresetColors = null,
    bool HasFusion = false, int? FusionRequiredSlot = null, string? FusionSlotLockError = null, int FusionPartNumber = 1,
    bool HasMeshEdits = false,   // erase mode: Vfs holds meshes with erased triangles (memory files)
    IReadOnlyDictionary<string, PaintLayer>? Paint = null,   // paint mode: "part|material" → its sprayed color
    bool FolderOnly = false);   // real mode: just the files, no zip

/// <summary>Folder = loose files for Fluffy; Pak = one .pak (Fluffy installs it as the newest patch pak, so it wins over
/// pak-installed mods); Auto = a pak when the costume comes from a pak mod, otherwise a folder</summary>
public enum ExportFormat { Auto, Folder, Pak }

public sealed record ExportResult(bool Ok, string? ModFolder, string? ZipPath, List<string> Log);

/// <summary>
/// Turns the Recolor tab's preview edits into a Fluffy Mod Manager mod:
///   1. Each edited material's albedo texture is re-painted where that material sits on it (its UV triangles), with
///      exactly the preview's math: the costume color preset's tint, the material's BaseColor, then the edit.
///   2. The material's color masks (CMASK) are cleared there, so the game doesn't tint the new color a second time.
///   3. The new textures get new paths (a "mvrecolor/&lt;mod&gt;" folder of the costume) so other costumes that share
///      the original texture keep it, and the costume's .mdf2 is patched to use them.
///   4. modinfo.ini, a screenshot and a zip, ready to drop into Fluffy.
/// The game files are only read, never written.
/// </summary>
public static class RecolorExporter
{
    private const string TexVersion = "241101895";
    /// <summary>Marks a folder as one of our exports, the only kind an export may replace</summary>
    private const string ExportMarker = ".sf6modviewer_export";

    /// <param name="Paint">Paint mode's color over the material, laid over the edit</param>
    /// <param name="Coverage">Where the paint is (grown by a few texels), on the paint layer's grid</param>
    /// <param name="LocalOnly">Only painted (no color edit) and the color masks on the same UVs: only the painted texels are
    /// changed, so the rest of the material keeps the game's costume colors</param>
    private sealed record Edited(CpuPart Part, int MatIndex, CpuMaterial Mat, MdfMaterial Mdf, MaterialEdit Edit, string Albedo, string? Cmask1, string? Cmask2,
        PaintLayer? Paint = null, bool[]? Coverage = null, bool LocalOnly = false)
    {
        /// <summary>The color map is repainted (by the edit or the paint)</summary>
        public bool Recolors => Edit.ChangesColor || Paint is not null;
        public bool Covered(float u, float v)
        {
            if (Coverage is null || Paint is null) return true;
            int n = Paint.Size;
            u -= MathF.Floor(u); v -= MathF.Floor(v);
            return Coverage[Math.Min((int)(v * n), n - 1) * n + Math.Min((int)(u * n), n - 1)];
        }
    }
    /// <summary>A material made see-through or hidden: its alpha map (ATOS, alpha in red) is scaled (or created if it used a null placeholder) and alpha test / dither enabled</summary>
    private sealed record SeeThrough(CpuPart Part, int MatIndex, CpuMaterial Mat, MdfMaterial Mdf, float Opacity, string? AtosType, string? Atos,
        MaterialEdit Edit, string? Cmask1, string? Cmask2);
    private static readonly string[] AtosTypes = ["AlphaTranslucentOcclusionSSSMap", "AlphaTranslucentOcclusionCavityMap"];
    private static readonly string[] FallbackAlphaProps = ["EyeTear_Alpha", "Transparent", "Glass_Alpha", "AlphaValue"];
    /// <summary>mdf2 material flags: BaseTwoSideEnable (bit 0), BaseAlphaTestEnable (bit 1), ShadowCastDisable (bit 2)</summary>
    private const uint BaseTwoSideFlag = 1u << 0;
    private const uint AlphaTestFlag = 1u << 1;
    private const uint ShadowCastDisableFlag = 1u << 2;

    /// <summary>
    /// Slot swapping (moving a costume to another slot, e.g. C3 → C1) is only permitted when the costume's body mesh
    /// comes from a third-party mod (imported .zip/folder, Fluffy loose files, or a mod .pak), never from the game's
    /// official .pak archives. Same-slot recolors of official costumes remain allowed (they do not copy any .mesh).
    /// </summary>
    public static bool CanSwapSlot(GameFileSystem vfs, int character, int costume) =>
        vfs.Locate(CostumeScanner.MeshPath(character, costume, 1)) is { } loc && vfs.IsModFile(loc);

    public static ExportResult Run(ExportRequest r, Action<string> progress)
    {
        var log = new List<string>();
        void Log(string s) { lock (log) log.Add(s); progress(s); }
        try
        {
            var vfs = r.Vfs;
            if (r.HasFusion && !string.IsNullOrEmpty(r.FusionSlotLockError))
            {
                Log(Loc(r.FusionSlotLockError));
                return new(false, null, null, log);
            }
            if (r.HasFusion && r.FusionRequiredSlot is int reqSlot)
                r = r with { TargetCostume = reqSlot == r.Costume ? null : reqSlot };
            if (r.TargetCostume == r.Costume) r = r with { TargetCostume = null };
            bool allowedOfficialFusionTarget = r.HasFusion && r.FusionRequiredSlot is int rs && r.TargetCostume == rs;
            if (r.TargetCostume is not null && !allowedOfficialFusionTarget && !CanSwapSlot(vfs, r.Character, r.Costume))
            {
                Log(Loc("Cannot move an official game costume to another slot. Slot swap is only available for third-party mods."));
                return new(false, null, null, log);
            }
            if (r.TargetCostume is not null || r.HasFusion) r = r with { IncludeModFiles = true };   // the new slot / fusion needs every file of the costume
            string slug = Slug(r.ModName);
            string modDir = Path.Combine(r.OutputFolder, SafeFolderName(r.ModName));
            // Replace only our own previous export of the same name (it has the marker file); never a folder the user
            // happens to have there under that name
            if (!Directory.Exists(modDir) && File.Exists(modDir + ".zip"))
                throw new IOException(string.Format(Loc("A file named \"{0}\" already exists there and wasn't made by this program. Choose another mod name or folder."), Path.GetFileName(modDir) + ".zip"));
            if (Directory.Exists(modDir))
            {
                if (!File.Exists(Path.Combine(modDir, ExportMarker)))
                    throw new IOException(string.Format(Loc("A folder named \"{0}\" already exists there and wasn't made by this program. Choose another mod name or folder."), Path.GetFileName(modDir)));
                Directory.Delete(modDir, true);
            }
            Directory.CreateDirectory(modDir);
            File.WriteAllText(Path.Combine(modDir, ExportMarker), "Made by SF6 Mod Viewer's recolor export. This folder is replaced when a mod of the same name is exported again.");

            // An imported (not installed) mod's own files first, so the recolor below overrides them
            if (r.IncludeModFiles && vfs.OverlayDirs.Count > 0)
            {
                Log(Loc("Copying the imported mod's files..."));
                // Not another costume's files the imported mod carries (an earlier slot export, another costume's material or
                // scene): they'd ship again in this export, and two Fluffy mods owning one file break each other
                var otherSlot = new System.Text.RegularExpressions.Regex($@"/esf{r.Character:000}/(\d{{3}})/|esf{r.Character:000}v(\d{{2}})\.scn", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                bool OwnCostume(string rel)
                {
                    var m = otherSlot.Match(rel);
                    if (!m.Success) return true;
                    if (m.Groups[1].Success) { int c = int.Parse(m.Groups[1].Value); return c == r.Costume || c == 0; }
                    return int.Parse(m.Groups[2].Value) == r.Costume - 1;
                }
                foreach (var ov in vfs.OverlayDirs.Reverse())   // the first option wins, as in the viewer
                    CopyTree(ov, modDir, rel => vfs.IsOverlayAllowed(rel) && OwnCostume(rel));
                // (an imported mod's .pak files aren't copied: the files the costume uses from them are, below)
            }

            Log(Loc("Reading the costume..."));
            var parts = CostumeScanner.Resolve(vfs, r.Character, r.Costume);
            var model = ModelLoader.Load(vfs, parts, new HashSet<string>(), r.PresetPath, readTextures: false);

            var mdfs = new Dictionary<CpuPart, List<MdfMaterial>>();
            foreach (var part in model.Parts)
                if (part.MdfPath is not null && vfs.ReadFile(part.MdfPath) is { } b)
                    try { mdfs[part] = Mdf2File.Read(b); } catch (Exception ex) { Log($"{part.Label}: {ex.Message}"); }

            // The installed outfit mod's files this costume uses (mesh, materials, textures, physics, color presets), so
            // the export works on its own: a recolored material file needs the mod's mesh, or the game won't load the
            // costume. Loose files only: that's how Fluffy installs most mods.
            // A costume from a pak mod: loose files can't override that pak, so the export becomes a pak too (Auto)
            bool fromPakMod = parts.SelectMany(p => new[] { p.MeshPath, p.MdfPath }).OfType<string>()
                                   .Any(path => vfs.Locate(path) is { Origin: FileOrigin.Pak } l && vfs.IsModFile(l));
            bool asPak = r.Format == ExportFormat.Pak || (r.Format == ExportFormat.Auto && fromPakMod);
            if (fromPakMod) Log(Loc("This costume comes from a pak mod."));
            var relocated = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (r.IncludeModFiles)
            {
                int copied = CopyUsedModFiles(vfs, r.Character, r.Costume, slug, parts, mdfs.Values, modDir, relocated);
                if (relocated.Count > 0)
                    Log(string.Format(Loc("{0} textures from outside this costume's folder (shared files) were copied into the mod's own folder, so it doesn't clash with other mods"), relocated.Count));
                if (copied > 0) Log(string.Format(Loc("Included {0} files of the installed mods this costume uses, so the export works on its own"), copied));
            }

            var edited = new List<Edited>();
            var seeThrough = new List<SeeThrough>();
            var hairNoted = new HashSet<string>();
            foreach (var part in model.Parts)
                for (int i = 0; i < part.Materials.Count; i++)
                {
                    var mat = part.Materials[i];
                    string matKey = MaterialEditStore.MaterialKey(part.Label, mat.Name);
                    var paint = r.Paint?.GetValueOrDefault(matKey);
                    if (!r.Edits.TryGetValue(matKey, out var e) || !e.Enabled)
                    {
                        if (paint is null) continue;
                        e = new MaterialEdit { Amount = 0 };   // only painted
                    }
                    if (!mdfs.TryGetValue(part, out var mm)) { Log(string.Format(Loc("{0}: skipped, the part has no material file of its own"), mat.Name)); continue; }
                    var m = mm.FirstOrDefault(x => x.Name == mat.Name);
                    if (m is not null && e.ChangesOpacity)
                    {
                        var atosBind = m.Textures.FirstOrDefault(t => AtosTypes.Any(ty => t.Type.Equals(ty, StringComparison.OrdinalIgnoreCase)) && !string.IsNullOrEmpty(t.Path));
                        if (atosBind is not null)
                            seeThrough.Add(new SeeThrough(part, i, mat, m, Math.Clamp(e.Opacity, 0, 1), atosBind.Type, atosBind.Path, e, Tex(m, "CustomizeColor_Mask"), Tex(m, "CustomizeColor_Mask2")));
                        else if (FallbackAlphaProps.Any(p => m.Properties.ContainsKey(p)))
                        {
                            seeThrough.Add(new SeeThrough(part, i, mat, m, Math.Clamp(e.Opacity, 0, 1), null, null, e, null, null));
                            if (e.Regions?.Values.Any(rl => rl.Opacity < 0.999f) == true)
                                Log(string.Format(Loc("{0}: the opacity of its smaller parts needs an alpha map, which this material doesn't have"), mat.Name));
                        }
                        else
                            Log(string.Format(Loc("{0}: can't be made see-through (the material has no alpha map)"), mat.Name));
                    }
                    if (!e.ChangesColor && e.Gloss is null && !e.HasRegionMetal && !e.HasRegionGloss && paint is null) continue;   // only the opacity
                    var albedo = m?.FindTexture(ModelLoader.AlbedoTypes);
                    if (m is null || albedo is null || albedo.StartsWith("systems/", StringComparison.OrdinalIgnoreCase))
                    { Log(string.Format(Loc("{0}: skipped, no color texture"), mat.Name)); continue; }
                    // A loaded export of ours is painted again on top of its exported texture: edits are stored per mod
                    // fingerprint, so these are new edits, not the ones already baked in
                    bool local = paint is not null && !e.ChangesColor && !e.HasRegionMetal && !mat.CmaskUv1;
                    edited.Add(new Edited(part, i, mat, m, e, albedo, Tex(m, "CustomizeColor_Mask"), Tex(m, "CustomizeColor_Mask2"),
                        paint, paint is null ? null : PaintCoverage(paint, 3), local));
                    if (paint is not null) Log(string.Format(Loc("{0}: painted with the airbrush"), mat.Name));
                    if (mat.WholeTint && mat.Tint is { } t && t[0].W > 0 && hairNoted.Add(part.Label))
                        Log(string.Format(Loc("{0}: the color preset tints this hair as a whole; in game it still mixes with the preset color"), part.Label));
                }
            // Skin shine / sweat: the Roughness and Sweat_Rate of every skin material (body and face shaders; not hair)
            var skin = r.Edits.TryGetValue(MaterialEditStore.SkinKey, out var se) && se.Enabled ? se : null;
            List<CpuPart> skinParts = skin is null ? [] : model.Parts.Where(p => mdfs.ContainsKey(p) && p.Materials.Any(m => m.Skin)).ToList();
            if (edited.Count == 0 && skinParts.Count == 0 && seeThrough.Count == 0 && r.TargetCostume is null && !r.HasFusion && !r.HasMeshEdits && (r.PresetColors is null || r.PresetColors.Count == 0)) { Log(Loc("Nothing to export: no recolored material (Recolor tab).")); return new(false, null, null, log); }

            var replace = new Dictionary<string, string>(relocated, StringComparer.OrdinalIgnoreCase);
            string NewPath(string old)
            {
                string name = Path.GetFileNameWithoutExtension(old.Replace('\\', '/'));
                uint hash = 2166136261;   // FNV-1a of the original path: keeps two same-named files apart, same name every export
                foreach (char ch in old.ToLowerInvariant()) hash = (hash ^ ch) * 16777619;
                string tag = hash.ToString("x8")[..4];
                return $"product/model/esf/esf{r.Character:000}/{r.Costume:000}/mvrecolor/{slug}/{name}_{tag}.tex".ToLowerInvariant();
            }
            string NewMaterialPath(string old, string partLabel, string matName)
            {
                string name = Path.GetFileNameWithoutExtension(old.Replace('\\', '/'));
                string key = $"{old}|{partLabel}|{matName}".ToLowerInvariant();
                uint hash = 2166136261;
                foreach (char ch in key) hash = (hash ^ ch) * 16777619;
                string tag = hash.ToString("x8");
                return $"product/model/esf/esf{r.Character:000}/{r.Costume:000}/mvrecolor/{slug}/{name}_{tag}.tex".ToLowerInvariant();
            }
            void WriteTex(string resPath, byte[] data)
            {
                var file = Path.Combine(modDir, "natives", "stm", (resPath + "." + TexVersion).Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, data);
            }

            // Every material of the costume on each texture (also unedited ones: the paint must not spill into them)
            var users = new List<(CpuPart part, int index, MdfMaterial mdf)>();
            foreach (var (part, mm) in mdfs)
                for (int i = 0; i < part.Materials.Count; i++)
                    if (mm.FirstOrDefault(x => x.Name == part.Materials[i].Name) is { } m) users.Add((part, i, m));

            // Color masks for the color regions (read once, then used from many threads)
            var regionMasks = new Dictionary<string, (byte[] px, int w, int h)?>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in edited.Where(e => e.Edit.HasRegions).SelectMany(e => new[] { e.Cmask1, e.Cmask2 })
                         .Concat(seeThrough.Where(x => x.Edit.HasRegions).SelectMany(x => new[] { x.Cmask1, x.Cmask2 })))
            {
                if (path is null || path.StartsWith("systems/", StringComparison.OrdinalIgnoreCase) || regionMasks.ContainsKey(path)) continue;
                var (t, _) = ReadTex(vfs, path);
                regionMasks[path] = t is null ? null : (TexDecoder.DecodeRgba32(t), t.Width, t.Height);
            }
            (byte[] px, int w, int h)? RegionMask(string? path) => path is not null && regionMasks.TryGetValue(path, out var c) ? c : null;

            // 1. Albedo textures (a few at a time: a 4K one takes about 400 MB)
            var few = new ParallelOptions { MaxDegreeOfParallelism = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes > 12L << 30 ? 4 : 1 };
            Parallel.ForEach(edited.Where(e => e.Recolors || e.Edit.HasRegionMetal).GroupBy(e => e.Albedo, StringComparer.OrdinalIgnoreCase), few, group =>
            {
                Log(string.Format(Loc("Painting {0}..."), Path.GetFileName(group.Key)));
                var (tex, raw) = ReadTex(vfs, group.Key);
                if (tex is null) { Log(string.Format(Loc("Texture not found: {0}"), group.Key)); return; }
                int w = tex.Width, h = tex.Height;
                var rgba = TexDecoder.DecodeRgba32(tex);

                var owner = new int[w * h];
                Array.Fill(owner, -1);
                var onTex = users.Where(u => string.Equals(u.mdf.FindTexture(ModelLoader.AlbedoTypes), group.Key, StringComparison.OrdinalIgnoreCase)).ToList();
                var editedHere = group.ToList();
                // Owner ids: 0..n-1 edited materials, n.. the others
                float[]? uv1 = editedHere.Any(e => e.Mat.CmaskUv1) ? new float[w * h * 2] : null;
                for (int k = 0; k < editedHere.Count; k++)
                    Rasterize(editedHere[k].Part.Mesh, editedHere[k].MatIndex, w, h, useUv1: false, owner, k, editedHere[k].Mat.CmaskUv1 ? uv1 : null);
                int other = editedHere.Count;
                foreach (var u in onTex.Where(u => !editedHere.Any(e => e.Part == u.part && e.MatIndex == u.index)))
                    Rasterize(u.part.Mesh, u.index, w, h, useUv1: false, owner, other, null, overwrite: false);
                Dilate(owner, uv1, w, h, 4);

                var cmasks = new Dictionary<string, (byte[] px, int w, int h)?>(StringComparer.OrdinalIgnoreCase);
                (byte[] px, int w, int h)? Mask(string? path)
                {
                    if (path is null || path.StartsWith("systems/", StringComparison.OrdinalIgnoreCase)) return null;
                    if (!cmasks.TryGetValue(path, out var c))
                    {
                        var (t, _) = ReadTex(vfs, path);
                        cmasks[path] = c = t is null ? null : (TexDecoder.DecodeRgba32(t), t.Width, t.Height);
                    }
                    return c;
                }

                // Read every mask now: the loop below runs on many threads and must not fill the cache itself
                foreach (var e in editedHere) { Mask(e.Cmask1); Mask(e.Cmask2); }
                var lut = SrgbToLinearTable();
                // The material's own metal (its Metallic times the color map's "dielectric" alpha), for regions that change it
                var origMetal = editedHere.Select(e => e.Mdf.Properties.TryGetValue("Metallic", out var mp) && mp.Length > 0 ? mp[0] : 0f).ToArray();
                var changed = new bool[w * h];
                Parallel.For(0, h, y =>
                {
                    for (int x = 0; x < w; x++)
                    {
                        int i = y * w + x, o = owner[i];
                        if (o < 0 || o >= editedHere.Count) continue;
                        var e = editedHere[o];
                        float u0 = (x + 0.5f) / w, v0 = (y + 0.5f) / h;
                        if (e.LocalOnly && !e.Covered(u0, v0)) continue;   // unpainted: as it was, the game's colors still apply
                        changed[i] = true;
                        var a = new Vector3(lut[rgba[i * 4]], lut[rgba[i * 4 + 1]], lut[rgba[i * 4 + 2]]);
                        float u = u0, v = v0;
                        if (e.Mat.CmaskUv1 && uv1 is not null) { u = uv1[i * 2]; v = uv1[i * 2 + 1]; }
                        var k1 = Sample(Mask(e.Cmask1), u, v); var k2 = Sample(Mask(e.Cmask2), u, v);
                        if (e.Recolors)
                        {
                            a = Shade(a, e.Mat, e.Edit, k1, k2);
                            // The paint goes over the result as the preview shows it (after BaseColor), which the game multiplies in again
                            if (e.Paint is not null && e.Paint.Sample(u0, v0) is var (pr, pg, pb, pa) && pa > 0)
                            {
                                var bc = e.Mat.BaseColor ?? Vector3.One;
                                var shown = a * bc;
                                var pl = new Vector3(lut[(int)MathF.Round(pr * 255)], lut[(int)MathF.Round(pg * 255)], lut[(int)MathF.Round(pb * 255)]);
                                shown += (pl - shown) * Math.Clamp(pa, 0, 1);
                                a = Vector3.Clamp(shown / Vector3.Max(bc, new Vector3(0.05f)), Vector3.Zero, Vector3.One);
                            }
                            rgba[i * 4] = ToSrgb(a.X); rgba[i * 4 + 1] = ToSrgb(a.Y); rgba[i * 4 + 2] = ToSrgb(a.Z);
                        }
                        // The color map's alpha is "dielectric": white = not metal, dark = metal (zips, buckles)
                        if (e.Edit.Metallic is not null || e.Edit.HasRegionMetal)
                        {
                            float metal = e.Edit.Metallic is float mt ? Math.Clamp(mt, 0, 1) : (1 - rgba[i * 4 + 3] / 255f) * origMetal[o];
                            foreach (var (s, rl) in e.Edit.Regions ?? [])
                                if (rl.Metallic is float rm) metal += (Math.Clamp(rm, 0, 1) - metal) * RegionWeight(k1, k2, s);
                            rgba[i * 4 + 3] = (byte)Math.Clamp(MathF.Round(255 * (1 - metal)), 0, 255);
                        }
                    }
                });

                Log(string.Format(Loc("Encoding {0} ({1}x{2})..."), Path.GetFileName(group.Key), w, h));
                var np = NewPath(group.Key);
                WriteTex(np, TexWriter.WriteBc7Changed(raw!, tex, rgba, w, h, changed) ?? TexWriter.WriteBc7(raw!, rgba, w, h, srgb: true));
                lock (replace) replace[group.Key] = np;
            });

            // 1b. Roughness maps (NRRC red) under the color regions with their own gloss, same formula as the material's
            foreach (var group in edited.Where(e => e.Edit.HasRegionGloss)
                         .Select(e => (e, nrrc: e.Mdf.FindTexture(ModelLoader.NormalTypes)))
                         .Where(x => x.nrrc is not null && !x.nrrc.StartsWith("systems/", StringComparison.OrdinalIgnoreCase))
                         .GroupBy(x => x.nrrc!, StringComparer.OrdinalIgnoreCase))
            {
                var (tex, raw) = ReadTex(vfs, group.Key);
                if (tex is null) { Log(string.Format(Loc("Texture not found: {0}"), group.Key)); continue; }
                Log(string.Format(Loc("Changing the gloss in {0}..."), Path.GetFileName(group.Key)));
                int w = tex.Width, h = tex.Height;
                var px = TexDecoder.DecodeRgba32(tex);
                var here = group.Select(x => x.e).ToList();
                var owner = new int[w * h];
                Array.Fill(owner, -1);
                float[]? uv1 = here.Any(e => e.Mat.CmaskUv1) ? new float[w * h * 2] : null;
                for (int k = 0; k < here.Count; k++)
                    Rasterize(here[k].Part.Mesh, here[k].MatIndex, w, h, useUv1: false, owner, k, here[k].Mat.CmaskUv1 ? uv1 : null);
                Dilate(owner, uv1, w, h, 2);
                var masks = here.Select(e => (RegionMask(e.Cmask1), RegionMask(e.Cmask2))).ToArray();
                Parallel.For(0, h, y =>
                {
                    for (int x = 0; x < w; x++)
                    {
                        int i = y * w + x, o = owner[i];
                        if (o < 0) continue;
                        var e = here[o];
                        float u = (x + 0.5f) / w, v = (y + 0.5f) / h;
                        if (e.Mat.CmaskUv1 && uv1 is not null) { u = uv1[i * 2]; v = uv1[i * 2 + 1]; }
                        var k1 = Sample(masks[o].Item1, u, v); var k2 = Sample(masks[o].Item2, u, v);
                        float f = 1;
                        foreach (var (s, rl) in e.Edit.Regions!)
                            if (rl.Gloss is float g) f *= 1 + (1 - 0.92f * Math.Clamp(g, 0, 1) - 1) * RegionWeight(k1, k2, s);
                        px[i * 4] = (byte)Math.Clamp(MathF.Round(px[i * 4] * f), 0, 255);
                    }
                });
                var np = NewPath(group.Key);
                var changedTx = Array.ConvertAll(owner, o => o >= 0);
                WriteTex(np, TexWriter.WriteBc7Changed(raw!, tex, px, w, h, changedTx) ?? TexWriter.WriteBc7(raw!, px, w, h, srgb: tex.Format.IsSrgb()));
                replace[group.Key] = np;
            }

            // 2. Color masks: cleared under the edited materials, so the preset's colors no longer tint them in game
            var maskUses = edited.Where(e => e.Recolors).SelectMany(e => new[] { (e, path: e.Cmask1), (e, path: e.Cmask2) })
                                 .Where(x => x.path is not null && !x.path.StartsWith("systems/", StringComparison.OrdinalIgnoreCase));
            Parallel.ForEach(maskUses.GroupBy(x => x.path!, StringComparer.OrdinalIgnoreCase), few, group =>
            {
                var (tex, raw) = ReadTex(vfs, group.Key);
                if (tex is null) return;
                Log(string.Format(Loc("Clearing color mask {0}..."), Path.GetFileName(group.Key)));
                int w = tex.Width, h = tex.Height;
                var px = TexDecoder.DecodeRgba32(tex);
                var owner = new int[w * h];
                Array.Fill(owner, -1);
                // Id 0: the whole material is repainted, cleared everywhere; ids 1..: only painted, cleared where the paint is
                var locals = group.Select(x => x.e).Where(e => e.LocalOnly).ToList();
                for (int k = 0; k < locals.Count; k++) Rasterize(locals[k].Part.Mesh, locals[k].MatIndex, w, h, false, owner, k + 1, null);
                foreach (var (e, _) in group.Where(x => !x.e.LocalOnly)) Rasterize(e.Part.Mesh, e.MatIndex, w, h, e.Mat.CmaskUv1, owner, 0, null);
                Dilate(owner, null, w, h, 2);
                var cleared = new bool[w * h];
                for (int i = 0; i < owner.Length; i++)
                {
                    int o = owner[i];
                    if (o < 0 || o > 0 && !locals[o - 1].Covered((i % w + 0.5f) / w, (i / w + 0.5f) / h)) continue;
                    px[i * 4] = px[i * 4 + 1] = px[i * 4 + 2] = px[i * 4 + 3] = 0;
                    cleared[i] = true;
                }
                var np = NewPath(group.Key);
                WriteTex(np, TexWriter.WriteBc7Changed(raw!, tex, px, w, h, cleared) ?? TexWriter.WriteBc7(raw!, px, w, h, srgb: tex.Format.IsSrgb()));
                lock (replace) replace[group.Key] = np;
            });

            // 2b. Alpha maps of see-through / hidden materials:
            //   - Materials that originally bound a placeholder (systems/rendering/NullATOS.tex or NullGray.tex) get a
            //     dedicated 16x16 solid ATOS texture bound only to that material in the .mdf2.
            //   - Materials on a real ATOS whose UVs overlap another material get their own per-material ATOS copy so
            //     neither material bleeds into the other.
            //   - Non-overlapping materials share one modified ATOS texture (fast path).
            //   - Materials with no ATOS slot at all (eyes, decals) are handled via their shader's native alpha floats below.
            var seeDone = new HashSet<SeeThrough>();
            var perMatReplace = new Dictionary<CpuPart, Dictionary<(string material, string type), string>>();
            void BindMaterialTex(CpuPart part, string matName, string texType, string newPath)
            {
                if (!perMatReplace.TryGetValue(part, out var map)) perMatReplace[part] = map = [];
                map[(matName, texType)] = newPath;
            }
            void LogSeeThrough(SeeThrough x)
            {
                Log(string.Format(Loc(x.Opacity <= 0.001f ? "{0}: hidden" : "{0}: see-through, {1:0}% opacity"), x.Mdf.Name, x.Opacity * 100));
                if (x.Atos is not null && x.Edit.Regions?.Count(kv => kv.Value.Opacity < 0.999f) is int nr and > 0)
                    Log(string.Format(Loc("{0}: {1} smaller parts with their own opacity"), x.Mdf.Name, nr));
            }

            byte[]? fallbackTexTemplate = null;
            byte[]? FindTexTemplate()
            {
                if (fallbackTexTemplate is not null) return fallbackTexTemplate;
                var (_, nr) = ReadTex(vfs, "systems/rendering/NullATOS.tex");
                if (nr is not null) return fallbackTexTemplate = nr;
                foreach (var u in users)
                    foreach (var t in u.mdf.Textures)
                    {
                        if (string.IsNullOrEmpty(t.Path)) continue;
                        var (_, tr) = ReadTex(vfs, t.Path);
                        if (tr is not null) return fallbackTexTemplate = tr;
                    }
                return null;
            }

            // Opacity of the color regions: a factor per texel of a material's alpha map (null when no region changes it)
            float[]? RegionAlpha(SeeThrough x, int w, int h)
            {
                if (x.Edit.Regions is not { } regs || !regs.Values.Any(rl => rl.Opacity < 0.999f)) return null;
                var m1 = RegionMask(x.Cmask1); var m2 = RegionMask(x.Cmask2);
                var own = new int[w * h];
                Array.Fill(own, -1);
                float[]? ruv1 = x.Mat.CmaskUv1 ? new float[w * h * 2] : null;
                Rasterize(x.Part.Mesh, x.MatIndex, w, h, useUv1: false, own, 0, ruv1);
                Dilate(own, ruv1, w, h, 4);
                var f = new float[w * h];
                Parallel.For(0, h, y =>
                {
                    for (int xx = 0; xx < w; xx++)
                    {
                        int i = y * w + xx;
                        f[i] = 1;
                        if (own[i] != 0) continue;
                        float u = (xx + 0.5f) / w, v = (y + 0.5f) / h;
                        if (ruv1 is not null) { u = ruv1[i * 2]; v = ruv1[i * 2 + 1]; }
                        var k1 = Sample(m1, u, v); var k2 = Sample(m2, u, v);
                        foreach (var (s, rl) in regs)
                            if (rl.Opacity < 0.999f) f[i] *= 1 + (Math.Clamp(rl.Opacity, 0, 1) - 1) * RegionWeight(k1, k2, s);
                    }
                });
                return f;
            }

            // 2b-i. Placeholder / systems ATOS (NullATOS.tex, NullGray.tex, etc.): generate a dedicated 16x16 BC7 ATOS
            foreach (var x in seeThrough.Where(x => x.Atos is not null && x.Atos.StartsWith("systems/", StringComparison.OrdinalIgnoreCase)))
            {
                var (ptex, praw) = ReadTex(vfs, x.Atos!);
                var tpl = praw ?? FindTexTemplate();
                if (tpl is null) { Log(string.Format(Loc("Texture not found: {0}"), x.Atos!)); continue; }
                byte baseR = 255, baseG = 0, baseB = 255, baseA = 255;
                if (ptex is not null)
                {
                    var ppx = TexDecoder.DecodeRgba32(ptex);
                    if (ppx.Length >= 4) { baseR = ppx[0]; baseG = ppx[1]; baseB = ppx[2]; baseA = ppx[3]; }
                }
                byte outR = (byte)Math.Clamp(MathF.Round((x.Mdf.AlphaTest ? baseR : 255f) * x.Opacity), 0, 255);
                // Smaller parts with their own opacity need a real map (the size of the color mask) instead of one value
                var cm = RegionMask(x.Cmask1) ?? RegionMask(x.Cmask2);
                int sw = 16, sh = 16;
                if (x.Edit.Regions?.Values.Any(rl => rl.Opacity < 0.999f) == true) (sw, sh) = cm is { } cmv ? (Math.Min(cmv.w, 2048), Math.Min(cmv.h, 2048)) : (512, 512);
                var rf = RegionAlpha(x, sw, sh);
                var rgba = new byte[sw * sh * 4];
                for (int i = 0; i < sw * sh; i++)
                {
                    rgba[i * 4] = rf is null ? outR : (byte)Math.Clamp(MathF.Round(outR * rf[i]), 0, 255);
                    rgba[i * 4 + 1] = baseG;
                    rgba[i * 4 + 2] = baseB;
                    rgba[i * 4 + 3] = baseA;
                }
                var np = NewMaterialPath(x.Atos!, x.Part.Label, x.Mdf.Name);
                WriteTex(np, TexWriter.WriteBc7(tpl, rgba, sw, sh, srgb: false));
                BindMaterialTex(x.Part, x.Mdf.Name, x.AtosType!, np);
                seeDone.Add(x);
                LogSeeThrough(x);
            }

            // 2b-ii. Real ATOS textures
            foreach (var group in seeThrough.Where(x => x.Atos is not null && !x.Atos.StartsWith("systems/", StringComparison.OrdinalIgnoreCase))
                                            .GroupBy(x => x.Atos!, StringComparer.OrdinalIgnoreCase))
            {
                var (tex, raw) = ReadTex(vfs, group.Key);
                if (tex is null) { Log(string.Format(Loc("Texture not found: {0}"), group.Key)); continue; }
                Log(string.Format(Loc("Making {0} see-through..."), Path.GetFileName(group.Key)));
                int w = tex.Width, h = tex.Height;
                var origPx = TexDecoder.DecodeRgba32(tex);
                var here = group.ToList();

                // Mark texels used by any unedited material sharing this ATOS
                var uneditedOwner = new int[w * h];
                Array.Fill(uneditedOwner, -1);
                foreach (var u in users.Where(u => string.Equals(u.mdf.FindTexture(AtosTypes), group.Key, StringComparison.OrdinalIgnoreCase)
                                                   && !here.Any(x => x.Part == u.part && x.MatIndex == u.index)))
                    Rasterize(u.part.Mesh, u.index, w, h, useUv1: false, uneditedOwner, 0, null);

                // Separate materials that can safely share one edited ATOS from those whose UVs overlap another
                // material (or have collapsed UVs), which each get their own per-material ATOS copy.
                var sharedOwner = new int[w * h];
                Array.Fill(sharedOwner, -1);
                var shared = new List<SeeThrough>();
                var isolated = new List<(SeeThrough item, int[] mask, int texels)>();
                foreach (var x in here)
                {
                    var myMask = new int[w * h];
                    Array.Fill(myMask, -1);
                    Rasterize(x.Part.Mesh, x.MatIndex, w, h, useUv1: false, myMask, 0, null);
                    int myTexels = 0;
                    bool overlaps = false;
                    for (int i = 0; i < myMask.Length; i++)
                    {
                        if (myMask[i] != 0) continue;
                        myTexels++;
                        if (uneditedOwner[i] >= 0 || sharedOwner[i] >= 0) overlaps = true;
                    }
                    if (myTexels == 0 || overlaps)
                    {
                        isolated.Add((x, myMask, myTexels));
                    }
                    else
                    {
                        int id = shared.Count;
                        for (int i = 0; i < myMask.Length; i++)
                            if (myMask[i] == 0) sharedOwner[i] = id;
                        shared.Add(x);
                    }
                }

                if (shared.Count > 0)
                {
                    var owner = new int[w * h];
                    for (int i = 0; i < owner.Length; i++)
                        owner[i] = sharedOwner[i] >= 0 ? sharedOwner[i] : uneditedOwner[i] >= 0 ? shared.Count : -1;
                    Dilate(owner, null, w, h, 2);
                    var px = (byte[])origPx.Clone();
                    var changed = new bool[w * h];
                    var sharedRf = shared.Select(x => RegionAlpha(x, w, h)).ToArray();
                    for (int i = 0; i < owner.Length; i++)
                    {
                        int o = owner[i];
                        if (o < 0 || o >= shared.Count) continue;
                        float a = shared[o].Mdf.AlphaTest ? px[i * 4] : 255;
                        px[i * 4] = (byte)Math.Clamp(MathF.Round(a * shared[o].Opacity * (sharedRf[o]?[i] ?? 1)), 0, 255);
                        changed[i] = true;
                    }
                    var np = NewPath(group.Key);
                    WriteTex(np, TexWriter.WriteBc7Changed(raw!, tex, px, w, h, changed) ?? TexWriter.WriteBc7(raw!, px, w, h, srgb: tex.Format.IsSrgb()));
                    replace[group.Key] = np;
                    foreach (var x in shared) { seeDone.Add(x); LogSeeThrough(x); }
                }

                foreach (var (x, myMask, myTexels) in isolated)
                {
                    var px = (byte[])origPx.Clone();
                    var changed = new bool[w * h];
                    var isoRf = RegionAlpha(x, w, h);
                    if (myTexels > 0)
                    {
                        Dilate(myMask, null, w, h, 4);
                        for (int i = 0; i < myMask.Length; i++)
                        {
                            if (myMask[i] != 0) continue;
                            float a = x.Mdf.AlphaTest ? px[i * 4] : 255;
                            px[i * 4] = (byte)Math.Clamp(MathF.Round(a * x.Opacity * (isoRf?[i] ?? 1)), 0, 255);
                            changed[i] = true;
                        }
                    }
                    else
                    {
                        for (int i = 0; i < myMask.Length; i++)
                        {
                            float a = x.Mdf.AlphaTest ? px[i * 4] : 255;
                            px[i * 4] = (byte)Math.Clamp(MathF.Round(a * x.Opacity), 0, 255);
                            changed[i] = true;
                        }
                    }
                    var np = NewMaterialPath(group.Key, x.Part.Label, x.Mdf.Name);
                    WriteTex(np, TexWriter.WriteBc7Changed(raw!, tex, px, w, h, changed) ?? TexWriter.WriteBc7(raw!, px, w, h, srgb: tex.Format.IsSrgb()));
                    BindMaterialTex(x.Part, x.Mdf.Name, x.AtosType!, np);
                    seeDone.Add(x);
                    LogSeeThrough(x);
                }
            }

            // 2b-iii. Materials without an ATOS slot (e.g. Eye, EyeTear, EyeTransparent, FakeAODecal): patched by float properties below
            foreach (var x in seeThrough.Where(x => x.Atos is null))
            {
                seeDone.Add(x);
                LogSeeThrough(x);
            }

            // 3. Material files of the parts with edits, pointing at the new textures (and with the skin values)
            // (plus the parts that use a relocated shared texture)
            var usesRelocated = mdfs.Where(kv => kv.Value.Any(m => m.Textures.Any(t => relocated.ContainsKey(t.Path)))).Select(kv => kv.Key);
            foreach (var part in edited.Select(e => e.Part).Concat(seeDone.Select(x => x.Part)).Concat(skinParts).Concat(usesRelocated).Distinct())
            {
                var (data, n) = Mdf2Patcher.ReplaceTextures(vfs.ReadFile(part.MdfPath!)!, replace);
                if (perMatReplace.TryGetValue(part, out var pmap) && pmap.Count > 0)
                {
                    var (pdata, pn) = Mdf2Patcher.ReplaceMaterialTextures(data, pmap);
                    data = pdata;
                    n += pn;
                }
                // See-through and hidden materials: flags + dissolve/alpha properties so standard cloth/body shaders
                // actually dither smoothly in SF6 instead of doing a binary 50% hard cutoff, and 0% hides cleanly.
                foreach (var x in seeDone.Where(s => s.Part == part))
                {
                    bool hidden = x.Opacity <= 0.001f;
                    bool isExTrans = x.Mdf.ShaderType == 14;
                    bool isSeeThrough = x.Mdf.ShaderPath.Contains("SeeThrough", StringComparison.OrdinalIgnoreCase);
                    bool hasDissolve = x.Mdf.Properties.ContainsKey("AlphaTest_DissolveRate");
                    bool hasAlphaRef = x.Mdf.Properties.ContainsKey("AlphaTestRef");

                    uint flagsToSet = hidden
                        ? (AlphaTestFlag | ShadowCastDisableFlag)
                        : isExTrans ? 0u
                        : (AlphaTestFlag | (x.Mat.Skin || x.Mat.Eye ? 0u : BaseTwoSideFlag));
                    if (flagsToSet != 0) (data, _) = Mdf2Patcher.SetFlags(data, name => name == x.Mdf.Name, flagsToSet);

                    (data, _) = Mdf2Patcher.SetFloats(data, name => name == x.Mdf.Name, (prop, old) =>
                    {
                        if (isExTrans)
                        {
                            if (prop.Equals("Glass_Alpha", StringComparison.OrdinalIgnoreCase)
                                || prop.Equals("Glass_EdgeAlpha", StringComparison.OrdinalIgnoreCase))
                                return old * x.Opacity;
                            if (hidden)
                            {
                                if (prop.Equals("AlphaTestRef", StringComparison.OrdinalIgnoreCase)) return 0.5f;
                                if (prop.Equals("AlphaTest_DissolveRate", StringComparison.OrdinalIgnoreCase)) return 0f;
                            }
                            return null;
                        }
                        if (isSeeThrough)
                        {
                            if (prop.Equals("SeeThrough_EdgeAlpha", StringComparison.OrdinalIgnoreCase)) return old * x.Opacity;
                            return null;
                        }
                        if (x.Atos is not null)
                        {
                            if (prop.Equals("Glass_Alpha", StringComparison.OrdinalIgnoreCase)
                                || prop.Equals("Glass_EdgeAlpha", StringComparison.OrdinalIgnoreCase))
                                return old * x.Opacity;
                            if (hidden)
                            {
                                if (prop.Equals("AlphaTestRef", StringComparison.OrdinalIgnoreCase)) return 0.5f;
                                if (prop.Equals("AlphaTest_DissolveRate", StringComparison.OrdinalIgnoreCase)) return 0f;
                            }
                            else if (hasDissolve && hasAlphaRef)
                            {
                                if (prop.Equals("AlphaTestRef", StringComparison.OrdinalIgnoreCase)) return 0.004f;
                                if (prop.Equals("AlphaTest_DissolveRate", StringComparison.OrdinalIgnoreCase)) return 0.996f;
                            }
                            return null;
                        }
                        if (prop.Equals("EyeTear_Alpha", StringComparison.OrdinalIgnoreCase)
                            || prop.Equals("Transparent", StringComparison.OrdinalIgnoreCase)
                            || prop.Equals("AlphaValue", StringComparison.OrdinalIgnoreCase))
                            return old * x.Opacity;
                        if (hidden && prop.Equals("AlphaOffset", StringComparison.OrdinalIgnoreCase)) return 0f;
                        return null;
                    });
                }
                if (skin is not null)
                {
                    var skinNames = part.Materials.Where(m => m.Skin).Select(m => m.Name).ToHashSet();
                    // Roughness and Sweat_Rate as oil-skin mods set them; glossier than vanilla also smooths the detail maps
                    float rough = skin.SkinRoughness, sweat = skin.Sweat;
                    int k = 0;
                    foreach (var name in skinNames)
                    {
                        // The material's Roughness now. An earlier export (or the same edit loaded back) scaled the detail maps
                        // by it already: those are at or below it, while vanilla and oil-skin mods leave them at 1. Undo that
                        // first, so exporting twice doesn't make the skin glossier each time (detail 0.04 x 0.04).
                        float r0 = mdfs[part].FirstOrDefault(x => x.Name == name)?.Properties.GetValueOrDefault("Roughness") is { Length: > 0 } rr ? rr[0] : 1;
                        var (patched, kk) = Mdf2Patcher.SetFloats(data, n => n == name, (prop, old) =>
                            prop.Equals("Roughness", StringComparison.OrdinalIgnoreCase) ? rough
                            : prop.Equals("Sweat_Rate", StringComparison.OrdinalIgnoreCase) ? sweat
                            : prop.Contains("DetailMap", StringComparison.OrdinalIgnoreCase) && prop.EndsWith("_Roughness", StringComparison.OrdinalIgnoreCase)
                                ? (r0 is > 0.001f and < 1 && old <= r0 + 0.001f ? 1 : old) * Math.Min(1, rough)
                            : null);
                        data = patched;
                        k += kk;
                    }
                    if (k > 0) Log(string.Format(Loc("{0}: skin shine set ({1} materials)"), part.Label, skinNames.Count));
                }
                // Metal and gloss: the material's Metallic (scales the metal mask painted above) and Roughness (scales
                // the roughness map, as oil-skin mods use it). Same gloss formula as the preview.
                foreach (var e in edited.Where(e => e.Part == part && (e.Edit.Metallic is not null || e.Edit.Gloss is not null || e.Edit.HasRegionMetal)))
                {
                    var props = new Dictionary<string, float>();
                    if (e.Edit.Metallic is not null || e.Edit.HasRegionMetal) props["Metallic"] = 1;   // the painted alpha holds the metal now
                    if (e.Edit.Gloss is float g)
                    {
                        float orig = e.Mdf.Properties.TryGetValue("Roughness", out var ro) && ro.Length > 0 ? ro[0] : 1;
                        props["Roughness"] = orig * (1 - 0.92f * Math.Clamp(g, 0, 1));
                    }
                    (data, _) = Mdf2Patcher.SetFloats(data, name => name == e.Mat.Name, props);
                }
                var file = Path.Combine(modDir, part.MdfPath!.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, data);
                if (n > 0) Log(string.Format(Loc("{0}: material file updated ({1} textures)"), part.Label, n));
                if (!part.MdfPath!.Contains($"/esf{r.Character:000}/{r.Costume:000}/", StringComparison.OrdinalIgnoreCase))
                    Log(string.Format(Loc(n > 0 ? "Note: {0} is shared with other costumes; they get the new colors too"
                                                : "Note: {0} is shared with other costumes; they get the skin shine too"), Path.GetFileName(part.MdfPath)));
            }
            if (r.PresetPath is not null && edited.Any(e => e.Edit.ChangesColor))
                Log(Loc("The colors are baked from the color preset shown now; in game, every color number shows them on the recolored parts."));

            // 3a. Per color number edits: that color's preset (cmd_NNN.user.2) with the new slot colors
            foreach (var (color, colors) in r.PresetColors ?? new Dictionary<int, Dictionary<string, Vector3>>())
            {
                var path = SF6Viewer.Formats.Rsz.CostumeColorPreset.PresetPath(r.Character, r.Costume, color);
                var file = Path.Combine(modDir, path.Replace('/', Path.DirectorySeparatorChar));
                byte[]? src = File.Exists(file) ? File.ReadAllBytes(file) : vfs.ReadFile(path);
                if (src is null || colors.Count == 0) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, SF6Viewer.Formats.Rsz.CostumeColorPreset.Patch(src, colors));
                Log(string.Format(Loc("Color {0}: {1} color slots changed (only this color number)"), color, colors.Count));
            }

            // 3b. Another costume slot: everything moves to that slot's paths
            if (r.TargetCostume is int target)
                MoveToSlot(vfs, r.Character, r.Costume, target, parts, modDir, Log,
                    fusionKeepTargetSlotMeta: allowedOfficialFusionTarget, fusionPartNumber: r.FusionPartNumber);

            // Every texture the exported materials use must exist (in the export or the game), or the part shows white in game
            if (MissingTextures(vfs, modDir).Count > 0 && Directory.Exists(Path.Combine(modDir, "natives")))
            {
                // the game would wait for such a texture without end
                var own = MissingTextureFix.OwnFiles(Directory.EnumerateFiles(modDir, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(modDir, f)));
                if (MissingTextureFix.Run(modDir, new(vfs, own), Log, Loc) > 0)
                    Log(Loc("If those textures come from another mod, or from an earlier recolor of this costume: install that mod (or turn the recolor off) in Fluffy, press F5 and export again."));
            }
            foreach (var missing in MissingTextures(vfs, modDir))
                Log(string.Format(Loc("Warning: {0} is missing; in game that part shows white. If an earlier recolor of this costume is installed, turn it off in Fluffy, press F5 and export again."), missing));

            // 4. Fluffy files
            if (asPak)
            {
                // Everything under natives/ into one pak; Fluffy installs a mod folder's .pak as the next patch pak
                var nat = Path.Combine(modDir, "natives");
                var files = Directory.Exists(nat)
                    ? Directory.EnumerateFiles(nat, "*", SearchOption.AllDirectories)
                               .Select(f => (path: Path.GetRelativePath(modDir, f).Replace('\\', '/').ToLowerInvariant(), sourceFile: f)).ToList()
                    : [];
                SF6Viewer.Formats.Pak.PakWriter.Write(Path.Combine(modDir, slug + ".pak"), files);
                Directory.Delete(nat, true);
                Log(string.Format(Loc("Packed {0} files into {1}.pak"), files.Count, slug));
            }
            string shot = "";
            if (r.ScreenshotPng is { Length: > 0 }) { shot = "screenshot.png"; File.WriteAllBytes(Path.Combine(modDir, shot), r.ScreenshotPng); }
            var ini = new StringBuilder();
            ini.AppendLine($"name={r.ModName}");
            ini.AppendLine("version=1.0");
            ini.AppendLine($"category=!Characters");
            // Every export credits the tool it was made with
            const string credit = "Made with SF6 Mod Viewer / Editor";
            string desc = r.Description.Length == 0 ? credit
                : r.Description.Contains("SF6 Mod Viewer", StringComparison.OrdinalIgnoreCase) ? r.Description
                : $"{r.Description} ({credit})";
            ini.AppendLine($"description={desc}".ReplaceLineEndings(" "));
            ini.AppendLine($"Author = {r.Author}");
            if (shot.Length > 0) ini.AppendLine($"screenshot={shot}");
            File.WriteAllText(Path.Combine(modDir, "modinfo.ini"), ini.ToString());

            if (r.FolderOnly) return new(true, modDir, null, log);
            var zip = modDir + ".zip";
            if (File.Exists(zip)) File.Delete(zip);
            var marker = File.ReadAllText(Path.Combine(modDir, ExportMarker));
            File.Delete(Path.Combine(modDir, ExportMarker));   // not part of the mod
            ZipFile.CreateFromDirectory(modDir, zip, CompressionLevel.Optimal, includeBaseDirectory: true);
            File.WriteAllText(Path.Combine(modDir, ExportMarker), marker);
            Log(Loc("Done."));
            return new(true, modDir, zip, log);
        }
        catch (Exception ex)
        {
            Log(string.Format(Loc("Export failed: {0}"), ex.Message));
            return new(false, null, null, log);
        }
    }

    private static string Loc(string s) => Ui.Loc.T(s);

    /// <summary>Textures the material files in the export use that neither the export nor the game (with the installed mods) has</summary>
    private static List<string> MissingTextures(GameFileSystem vfs, string modDir)
    {
        var missing = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var nat = Path.Combine(modDir, "natives");
        if (!Directory.Exists(nat)) return [];
        foreach (var f in Directory.EnumerateFiles(nat, "*.mdf2.*", SearchOption.AllDirectories))
        {
            List<MdfMaterial> mats;
            try { mats = Mdf2File.Read(File.ReadAllBytes(f)); } catch { continue; }
            foreach (var t in mats.SelectMany(m => m.Textures))
            {
                if (string.IsNullOrEmpty(t.Path) || t.Path.StartsWith("systems/", StringComparison.OrdinalIgnoreCase)) continue;
                var plain = Sf6Paths.ToNatives(t.Path);
                var streaming = Sf6Paths.Prefix + "streaming/" + plain[Sf6Paths.Prefix.Length..];
                bool inExport = Sf6Paths.TexVersions.Any(v => File.Exists(Path.Combine(modDir, $"{plain}.{v}".Replace('/', Path.DirectorySeparatorChar)))
                                                           || File.Exists(Path.Combine(modDir, $"{streaming}.{v}".Replace('/', Path.DirectorySeparatorChar))));
                if (!inExport && Sf6Paths.ResolveTexture(vfs, t.Path) is null) missing.Add(t.Path);
            }
        }
        return missing.ToList();
    }

    /// <summary>A texture one of our exports wrote (the color or opacity edits are already in it)</summary>
    public static bool Baked(string texturePath) => texturePath.Contains("/mvrecolor/", StringComparison.OrdinalIgnoreCase);

    private static readonly string[] PhysicsExt = [".havokcloth.1.x64", ".jcns.22", ".gpbf.2"];
    private static readonly string[] DrvSuffixes = ["", "_aim", "_bs1", "_bs2", "_bs3", "_point", "_rpy", "_rpy2", "_skin", "_wtm"];

    /// <summary>
    /// The costume's cloth simulation (havokcloth), joint drivers (jcns) and facial blend (gpbf) files in its own folder.
    /// The game's paks can't be listed, so names are generated the way SF6 names them (esfCCC_SSS[_PP][_drv[_kind]],
    /// esfCCC_SSS_PP[_WTM].havokcloth, PP/esfCCC_SSS_PP_FacialBlend_UV.gpbf) and probed; installed mods are listed as well.
    /// </summary>
    public static List<string> PhysicsFiles(GameFileSystem vfs, int ch, int co)
    {
        var found = new List<string>();
        void Try(string p) { if (!found.Contains(p, StringComparer.OrdinalIgnoreCase) && vfs.Exists(p)) found.Add(p); }
        string dir = SlotDir(ch, co), name = $"esf{ch:000}_{co:000}";
        var stems = new List<string> { name };
        for (int p = 0; p <= 40; p++) stems.Add($"{name}_{p:00}");
        foreach (var stem in stems)
        {
            Try($"{dir}{stem}.havokcloth.1.x64");
            Try($"{dir}{stem}_wtm.havokcloth.1.x64");
            foreach (var s in DrvSuffixes) Try($"{dir}{stem}_drv{s}.jcns.22");
        }
        for (int p = 0; p <= CostumeScanner.MaxPart; p++)
        {
            Try($"{dir}{p:00}/{name}_{p:00}_facialblend_uv.gpbf.2");
            Try($"{dir}{p:00}/{name}_{p:00}.havokcloth.1.x64");
        }
        foreach (var d in new[] { dir }.Concat(Enumerable.Range(0, CostumeScanner.MaxPart + 1).Select(p => $"{dir}{p:00}")))
            foreach (var ext in PhysicsExt)
                foreach (var f in vfs.ListModFiles(d, ext)) Try(f);
        return found;
    }

    private static string SlotDir(int ch, int co) => $"natives/stm/product/model/esf/esf{ch:000}/{co:000}/";
    private static string StreamingSlotDir(int ch, int co) => $"natives/stm/streaming/product/model/esf/esf{ch:000}/{co:000}/";

    /// <summary>
    /// Makes the export replace costume slot <paramref name="target"/> instead of <paramref name="source"/>, the way slot-swap
    /// mods do it: every file of the costume goes to the target slot's paths (esfCCC_SSS_ in file names becomes esfCCC_TTT_):
    ///   - what the export wrote under the source slot (recolored textures and materials, the mods' files);
    ///   - the costume's meshes, materials, physics chains and color presets from the game or the installed mods, including
    ///     parts it borrows from another costume (a borrowed head or hair becomes the target slot's own);
    ///   - the materials then point at the moved textures. Textures of the game itself stay where they are.
    /// The source slot is left as it was.
    /// </summary>
    private static void MoveToSlot(GameFileSystem vfs, int ch, int source, int target, List<CostumePart> parts, string modDir, Action<string> log,
        bool fusionKeepTargetSlotMeta = false, int fusionPartNumber = 1)
    {
        log(string.Format(Loc("Moving the costume to slot {0:000}..."), target));
        string from = $"esf{ch:000}_{source:000}_", to = $"esf{ch:000}_{target:000}_";
        string Rename(string rel) => rel.Replace(from, to, StringComparison.OrdinalIgnoreCase);
        string Local(string rel) => Path.Combine(modDir, rel.Replace('/', Path.DirectorySeparatorChar));
        string Rel(string file) => Path.GetRelativePath(modDir, file).Replace('\\', '/');

        // When exporting a fusion into an official target slot (e.g. Mod 1 C1 body + Vanilla C2 dress -> C2),
        // drop source slot's presets and unrelated parts so the target slot keeps its own official scene,
        // Havok cloth physics, head/hair, and Color 1-10 presets.
        if (fusionKeepTargetSlotMeta)
        {
            string keepPartSeg = $"/{fusionPartNumber:00}/";
            string keepChain = $"esf{ch:000}_{source:000}_{fusionPartNumber:00}_chain.chain.52";
            string keepHavok = $"esf{ch:000}_{source:000}_{fusionPartNumber:00}.havokcloth.1.x64";
            string srcSlotDir = Local(SlotDir(ch, source));
            if (Directory.Exists(srcSlotDir))
            {
                foreach (var f in Directory.EnumerateFiles(srcSlotDir, "*", SearchOption.AllDirectories).ToList())
                {
                    var rel = Rel(f);
                    var fname = Path.GetFileName(rel);
                    bool keep = rel.Contains(keepPartSeg, StringComparison.OrdinalIgnoreCase)
                             || rel.Contains("/mvrecolor/", StringComparison.OrdinalIgnoreCase)
                             || rel.Contains("/mvfusion/", StringComparison.OrdinalIgnoreCase)
                             || fname.Equals(keepChain, StringComparison.OrdinalIgnoreCase)
                             || fname.Equals(keepHavok, StringComparison.OrdinalIgnoreCase);
                    if (!keep)
                        try { File.Delete(f); } catch { }
                }
            }
            // Also drop any shared 000/ head or hair files from the source costume so the target slot keeps its own head/hair
            string sharedDir = Local(SlotDir(ch, 0));
            if (Directory.Exists(sharedDir))
            {
                foreach (var f in Directory.EnumerateFiles(sharedDir, "*", SearchOption.AllDirectories).ToList())
                {
                    var rel = Rel(f);
                    if (!rel.Contains(keepPartSeg, StringComparison.OrdinalIgnoreCase))
                        try { File.Delete(f); } catch { }
                }
                if (!Directory.EnumerateFiles(sharedDir, "*", SearchOption.AllDirectories).Any())
                    try { Directory.Delete(sharedDir, true); } catch { }
            }
            // Also drop any source-slot scene (.scn.20) copied from an imported mod so we don't overwrite another costume's scene
            string charParamDir = Local($"natives/stm/product/charparam/esf/esf{ch:000}");
            if (Directory.Exists(charParamDir))
                try { Directory.Delete(charParamDir, true); } catch { }
        }

        // 1. Files already in the export under the source slot → the target slot
        var moved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // old relative path → new
        int renamedTextures = 0;
        foreach (var (src, dst) in new[] { (SlotDir(ch, source), SlotDir(ch, target)), (StreamingSlotDir(ch, source), StreamingSlotDir(ch, target)) })
        {
            var dir = Local(src);
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList())
            {
                var rel = Rel(f);
                var nrel = dst + Rename(rel[src.Length..]);
                // A texture whose new name is one the game (or another mod) already has at the target slot keeps a name
                // of its own: the fused-in pieces of the target costume use that texture under its name (e.g. vanilla
                // C1's dress takes esf004_001_01_ClothA_ALBD), and the moved C2 ClothA would take its place
                if (nrel.Contains(".tex.", StringComparison.OrdinalIgnoreCase) && Sf6Paths.ResolveTexture(vfs, Resource(nrel)) is not null)
                {
                    int t = nrel.IndexOf(".tex.", StringComparison.OrdinalIgnoreCase);
                    nrel = $"{nrel[..t]}_s{source:000}{nrel[t..]}";
                    renamedTextures++;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(Local(nrel))!);
                File.Move(f, Local(nrel), true);
                moved[rel] = nrel;
            }
            Directory.Delete(dir, true);
        }

        if (!fusionKeepTargetSlotMeta)
        {
            // 2. Each part's mesh, material and chain at the target slot's own paths (from the export when it has them)
            void Put(string? fromRel, string toRel, bool removeFrom = false)
            {
                if (fromRel is null) return;
                fromRel = fromRel.Replace('\\', '/');
                if (File.Exists(Local(toRel)))
                {
                    // The target has its own copy already: another costume's file the export picked up still goes
                    if (removeFrom && File.Exists(Local(fromRel))) File.Delete(Local(fromRel));
                    return;
                }
                byte[]? bytes = File.Exists(Local(fromRel)) ? File.ReadAllBytes(Local(fromRel)) : vfs.ReadFile(fromRel);
                if (bytes is null) return;
                Directory.CreateDirectory(Path.GetDirectoryName(Local(toRel))!);
                File.WriteAllBytes(Local(toRel), bytes);
                // A shared material the export patched (e.g. 000's head) would recolor every costume using it: only the target gets it
                if (removeFrom && File.Exists(Local(fromRel))) File.Delete(Local(fromRel));
            }
            foreach (var part in parts)
            {
                int p = int.Parse(part.Label[..2]);
                string mesh = CostumeScanner.MeshPath(ch, target, p);
                Put(moved.ContainsKey(part.MeshPath) ? null : part.MeshPath, mesh);
                string mdf = CostumeScanner.MdfPath(ch, target, p);
                string? srcMdf = part.MdfPath ?? CostumeScanner.MdfPath(ch, source, p);
                Put(moved.ContainsKey(srcMdf) ? null : srcMdf, mdf, removeFrom: !srcMdf.StartsWith(SlotDir(ch, source), StringComparison.OrdinalIgnoreCase));
                // Physics chain next to the mesh or one folder up
                var m = part.MeshPath.Replace('\\', '/');
                string dir = m[..m.LastIndexOf('/')], stem = Path.GetFileName(m)[..Path.GetFileName(m).IndexOf(".mesh", StringComparison.OrdinalIgnoreCase)];
                string tdir = mesh[..mesh.LastIndexOf('/')], tstem = $"esf{ch:000}_{target:000}_{p:00}";
                foreach (var (cand, dest) in new[] { ($"{dir}/{stem}_chain.chain.52", $"{tdir}/{tstem}_chain.chain.52"),
                                                     ($"{dir[..dir.LastIndexOf('/')]}/{stem}_chain.chain.52", $"{tdir[..tdir.LastIndexOf('/')]}/{tstem}_chain.chain.52") })
                    if (!moved.ContainsKey(cand) && vfs.Exists(cand)) Put(cand, dest);
            }
            // 3. Color presets: the target slot's color numbers show this costume's colors
            foreach (var name in Enumerable.Range(0, 31).Select(n => $"cmd_{n:000}")
                         .Concat(Enumerable.Range(1, 10).SelectMany(n => new[] { $"cmd_dx_{n:000}", $"cmd_ex_{n:000}" })))
            {
                string src = $"{SlotDir(ch, source)}esf{ch:000}_{source:000}_{name}.user.2";
                if (!moved.ContainsKey(src) && vfs.Exists(src)) Put(src, $"{SlotDir(ch, target)}esf{ch:000}_{target:000}_{name}.user.2");
            }
        }

        // 4. Materials at the target slot point at the moved textures (resource paths: no natives/stm/, no streaming/, no version)
        static string Resource(string rel)
        {
            var r = rel.Replace('\\', '/');
            if (r.StartsWith("natives/stm/streaming/", StringComparison.OrdinalIgnoreCase)) r = r["natives/stm/streaming/".Length..];
            else if (r.StartsWith("natives/stm/", StringComparison.OrdinalIgnoreCase)) r = r["natives/stm/".Length..];
            int dot = r.LastIndexOf('.');
            return dot > 0 && r[(dot + 1)..].All(char.IsDigit) ? r[..dot] : r;
        }
        if (renamedTextures > 0)
            log(string.Format(Loc("{0} textures got a name of their own at slot {1:000}, so they don't replace the textures the slot's own pieces use"), renamedTextures, target));
        var texMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (o, n) in moved)
            if (o.Contains(".tex.", StringComparison.OrdinalIgnoreCase)) texMap[Resource(o)] = Resource(n);
        int fixedMdf = 0;
        var tdirAll = Local(SlotDir(ch, target));
        if (Directory.Exists(tdirAll))
            foreach (var f in Directory.EnumerateFiles(tdirAll, "*.mdf2.*", SearchOption.AllDirectories))
            {
                var (data, n) = Mdf2Patcher.ReplaceTextures(File.ReadAllBytes(f), texMap);
                if (n > 0) { File.WriteAllBytes(f, data); fixedMdf++; }
            }

        if (fusionKeepTargetSlotMeta)
        {
            log(string.Format(Loc("Slot {0:000}: {1} fused files moved, materials updated: {2} (target slot's official scene, physics and presets preserved)."), target, moved.Count, fixedMdf));
            return;
        }

        // 5. The costume's scene (CharParam/esf/esfCCC/esfCCCvNN.scn): it names the meshes the game loads (own head and
        //    hair or the shared 000 ones) and the costume's physics: cloth simulation, joint drivers, chains, shape data.
        //    The target slot gets the source's scene with its paths moved to the target slot, and every file it names
        //    under the source slot, with their own paths moved as well (a jcs.user names its jcns files, and so on).
        int sceneFiles = MoveScene(vfs, ch, source, target, parts, Local, log);
        if (sceneFiles < 0)
        {
            var missing = Enumerable.Range(0, CostumeScanner.MaxPart + 1)
                .Where(p => p != 10 && vfs.Exists(CostumeScanner.MeshPath(ch, target, p)) && !parts.Any(x => x.Label.StartsWith($"{p:00}")))
                .ToList();
            foreach (int p in missing)
                log(string.Format(Loc("Note: slot {0:000} has a part {1:00} this costume doesn't; it stays in game"), target, p));
            log(Loc("Note: hair and cloth physics the game keeps outside the costume folder stay the target slot's; if hair looks stiff in game, that's why."));
        }
        log(string.Format(Loc("Slot {0:000}: {1} files moved, materials updated: {2}. Slot {3:000} is unchanged."), target, moved.Count + Math.Max(0, sceneFiles), fixedMdf, source));
    }

    private static string ScenePath(int ch, int n) => $"natives/stm/product/charparam/esf/esf{ch:000}/esf{ch:000}v{n:00}.scn.20";

    /// <summary>The scene of costume <paramref name="co"/>: usually v(co-1), else the one whose body mesh is the costume's.</summary>
    internal static string? FindScene(GameFileSystem vfs, int ch, int co)
    {
        string body = $"esf/esf{ch:000}/{co:000}/01/";
        foreach (int n in new[] { co - 1 }.Concat(Enumerable.Range(0, CostumeScanner.MaxCostume + 1)).Where(n => n >= 0).Distinct())
        {
            var path = ScenePath(ch, n);
            if (vfs.ReadFile(path) is { } d && Utf16Strings(d).Any(s => s.Contains(body, StringComparison.OrdinalIgnoreCase))) return path;
        }
        return null;
    }

    /// <summary>Resource extension → the file version SF6 stores it under</summary>
    private static readonly Dictionary<string, string> ResourceVersions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".user"] = "2", [".jcns"] = "22", [".havokcloth"] = "1.x64", [".chain"] = "52", [".gpbf"] = "2", [".rcol"] = "25", [".clsp"] = "3",
    };

    private static readonly Dictionary<string, string> MeshVersions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mesh"] = "230110883", [".mdf2"] = "31",
    };

    /// <returns>Files written, or -1 when the costume has no scene to move</returns>
    private static int MoveScene(GameFileSystem vfs, int ch, int source, int target, List<CostumePart> parts, Func<string, string> local, Action<string> log)
    {
        var srcScene = FindScene(vfs, ch, source);
        var dstScene = FindScene(vfs, ch, target);
        if (srcScene is null || dstScene is null || vfs.ReadFile(srcScene) is not { } scene)
        {
            log(Loc("Note: no costume scene found; the target slot keeps its own physics files."));
            return -1;
        }
        string srcDir = $"esf{ch:000}/{source:000}/", dstDir = $"esf{ch:000}/{target:000}/";
        string srcName = $"esf{ch:000}_{source:000}_", dstName = $"esf{ch:000}_{target:000}_";
        // Files in the costume's folder are copied to the target's, so their paths change. A path outside it that only has
        // the costume in its name (the wind chain "weather/wind/mode/003/esf003_004_02_..._body.chain") is the game's own
        // file made for the source costume's meshes: it stays. Renamed, it pointed at a file the game doesn't have (or at
        // the target costume's, made for other meshes), and the game stopped loading the fighter.
        string Map(string s) =>
            s.Contains('/') && !s.Contains("/" + srcDir, StringComparison.OrdinalIgnoreCase) ? s
                : s.Replace(srcDir, dstDir, StringComparison.OrdinalIgnoreCase).Replace(srcName, dstName, StringComparison.OrdinalIgnoreCase);
        void Retarget(byte[] d) => MapUtf16(d, Map);

        // Parts borrowed from another costume (000's head or hair) were written at the target slot's own paths: the scene
        // loads them from there, so a material the export patched for this costume only is the one used
        foreach (var part in parts)
        {
            var m = System.Text.RegularExpressions.Regex.Match(part.MeshPath.Replace('\\', '/'), @"esf(\d{3})/(\d{3})/(\d{2})/esf\d{3}_\d{3}_\d{2}\.mesh", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success || int.Parse(m.Groups[2].Value) == source) continue;
            string sp = $"esf{ch:000}/{m.Groups[2].Value}/{m.Groups[3].Value}/esf{ch:000}_{m.Groups[2].Value}_{m.Groups[3].Value}";
            string tp = $"esf{ch:000}/{target:000}/{m.Groups[3].Value}/esf{ch:000}_{target:000}_{m.Groups[3].Value}";
            ReplaceUtf16(scene, sp, tp);
        }

        // Every file the scene names under the source slot, and what those name in turn
        var queue = new Queue<string>(Utf16Strings(scene));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int written = 0;
        Retarget(scene);
        while (queue.Count > 0)
        {
            var res = queue.Dequeue().TrimStart('@');
            if (!res.Contains("/" + srcDir, StringComparison.OrdinalIgnoreCase))
            {
                // A file the game doesn't have stops it loading the fighter (an earlier slot export renamed it)
                if (res.Contains('/') && seen.Add(res) && ResourceVersions.TryGetValue(Path.GetExtension(res), out var v0)
                    && !vfs.Exists($"natives/stm/{res}.{v0}".ToLowerInvariant()))
                    log(string.Format(Loc("Warning: the costume uses {0}, which the game doesn't have; the game may not load it"), Path.GetFileName(res)));
                continue;
            }
            if (!seen.Add(res)) continue;
            var ext = Path.GetExtension(res);
            if (MeshVersions.TryGetValue(ext, out var mver))
            {
                // A mesh or material the scene loads from the source slot that isn't one of the costume's parts (C2's own
                // x-ray skeleton, part 10): the scene now names it at the target slot, so it goes there as it is; without
                // it the game couldn't find the file and stopped loading the fighter
                string mto = $"natives/stm/{res.Replace(srcDir, dstDir, StringComparison.OrdinalIgnoreCase).Replace(srcName, dstName, StringComparison.OrdinalIgnoreCase)}.{mver}".ToLowerInvariant();
                if (File.Exists(local(mto))) continue;
                if (vfs.ReadFile($"natives/stm/{res}.{mver}".ToLowerInvariant()) is not { } mb) { log(string.Format(Loc("Note: the costume's {0} wasn't found"), Path.GetFileName(res))); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(local(mto))!);
                File.WriteAllBytes(local(mto), mb);
                written++;
                continue;
            }
            if (!ResourceVersions.TryGetValue(ext, out var ver)) continue;   // textures: steps 2 and 4
            string from = $"natives/stm/{res}.{ver}".ToLowerInvariant();
            string to = $"natives/stm/{res.Replace(srcDir, dstDir, StringComparison.OrdinalIgnoreCase).Replace(srcName, dstName, StringComparison.OrdinalIgnoreCase)}.{ver}".ToLowerInvariant();
            byte[]? bytes = File.Exists(local(to)) ? File.ReadAllBytes(local(to)) : vfs.ReadFile(from);
            if (bytes is null) { log(string.Format(Loc("Note: the costume's {0} wasn't found"), Path.GetFileName(from))); continue; }
            foreach (var s in Utf16Strings(bytes)) queue.Enqueue(s);
            Retarget(bytes);
            Directory.CreateDirectory(Path.GetDirectoryName(local(to))!);
            File.WriteAllBytes(local(to), bytes);
            written++;
        }
        var sceneOut = local(dstScene);
        Directory.CreateDirectory(Path.GetDirectoryName(sceneOut)!);
        File.WriteAllBytes(sceneOut, scene);
        written++;
        // The source costume's own scene (copied from an installed or imported mod) stays out: the export changes only the target
        if (!srcScene.Equals(dstScene, StringComparison.OrdinalIgnoreCase) && File.Exists(local(srcScene))) File.Delete(local(srcScene));
        if (vfs.Locate(dstScene) is { } dl && vfs.IsModFile(dl))
            log(string.Format(Loc("Note: another installed mod also changes {0}; turn it off in Fluffy or the two will conflict."), Path.GetFileName(dstScene)));
        log(string.Format(Loc("Costume scene and physics: {0} files (head, hair, cloth and joint physics of {1:000})."), written, source));
        return written;
    }

    /// <summary>Rewrites each UTF-16 ASCII string of <paramref name="d"/> in place with <paramref name="map"/> (same length only)</summary>
    private static void MapUtf16(byte[] d, Func<string, string> map)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i + 1 < d.Length;)
        {
            int j = i;
            sb.Clear();
            while (j + 1 < d.Length && d[j] >= 0x20 && d[j] < 0x7F && d[j + 1] == 0) { sb.Append((char)d[j]); j += 2; }
            if (sb.Length < 5) { i++; continue; }
            var s = sb.ToString();
            var r = map(s);
            if (r.Length == s.Length && r != s)
                for (int k = 0; k < r.Length; k++) d[i + 2 * k] = (byte)r[k];
            i = j;
        }
    }

    /// <summary>UTF-16 ASCII strings in a binary file (paths in RSZ data)</summary>
    internal static List<string> Utf16Strings(byte[] d)
    {
        var list = new List<string>();
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i + 1 < d.Length;)
        {
            int j = i;
            sb.Clear();
            while (j + 1 < d.Length && d[j] >= 0x20 && d[j] < 0x7F && d[j + 1] == 0) { sb.Append((char)d[j]); j += 2; }
            if (sb.Length >= 5) { list.Add(sb.ToString()); i = j; }
            else i++;
        }
        return list;
    }

    /// <summary>Replaces an ASCII text stored as UTF-16 (case-insensitive, same length) everywhere in <paramref name="d"/></summary>
    internal static int ReplaceUtf16(byte[] d, string from, string to)
    {
        if (from.Length != to.Length) throw new ArgumentException("same length only");
        int n = 0, len = from.Length * 2;
        for (int i = 0; i + len <= d.Length; i++)
        {
            bool hit = true;
            for (int k = 0; k < from.Length && hit; k++)
                hit = d[i + 2 * k + 1] == 0 && char.ToLowerInvariant((char)d[i + 2 * k]) == char.ToLowerInvariant(from[k]);
            if (!hit) continue;
            for (int k = 0; k < to.Length; k++)
            {
                char c = to[k];
                // keep the original's case
                d[i + 2 * k] = (byte)(char.IsUpper((char)d[i + 2 * k]) ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c));
            }
            n++;
            i += len - 1;
        }
        return n;
    }

    /// <summary>
    /// Copies the mod files (loose, imported or from a mod pak) the costume uses into the mod folder; returns how many.
    /// Textures from outside the costume's own folder (shared ones such as cmn015's sweat mask, or another fighter's
    /// texture a mod borrows) go to the export's own folder instead, listed in <paramref name="relocated"/> (old resource
    /// path → new) for the material files: two exports never write the same file, which Fluffy refuses as a conflict.
    /// </summary>
    private static int CopyUsedModFiles(GameFileSystem vfs, int ch, int co, string slug, List<CostumePart> parts, IEnumerable<List<MdfMaterial>> mdfs,
                                        string modDir, Dictionary<string, string> relocated)
    {
        string own = $"natives/stm/product/model/esf/esf{ch:000}/{co:000}/";
        int moved = 0;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in parts)
        {
            used.Add(p.MeshPath);
            used.Add(p.MdfPath ?? Sf6Paths.MdfForMesh(p.MeshPath));
        }
        // An imported mod's files: only this costume's own (its folders and its scene). An imported slot-swap or another
        // costume's material in the zip would otherwise ship again in every export, and two Fluffy mods owning the same
        // file break each other when one is turned off
        string ownScene = $"natives/stm/product/charparam/esf/esf{ch:000}/esf{ch:000}v{co - 1:00}.scn.20";
        foreach (var mp in vfs.MemoryOverlayPaths)
            if (mp.Contains($"/esf{ch:000}/{co:000}/", StringComparison.OrdinalIgnoreCase) || mp.Equals(ownScene, StringComparison.OrdinalIgnoreCase))
                used.Add(mp);
        foreach (var mats in mdfs)
            foreach (var m in mats)
                foreach (var t in m.Textures)
                {
                    if (string.IsNullOrEmpty(t.Path) || t.Path.StartsWith("systems/", StringComparison.OrdinalIgnoreCase)) continue;
                    var plain = Sf6Paths.ToNatives(t.Path);
                    if (Baked(t.Path))
                    {
                        // A texture of an earlier export installed now (its colors are kept, not painted again): the material
                        // files of this export still point at it, so it's copied in, or it would vanish once Fluffy replaces
                        // or removes that export and the part would show white in game
                        if (relocated.ContainsKey(t.Path)) continue;
                        var kloc = Sf6Paths.ResolveTexture(vfs, t.Path) ?? MovedBakedTexture(vfs, ch, t.Path);
                        if (kloc is null || vfs.ReadFile(kloc.Path) is not { Length: > 0x20 } kb) continue;   // reported as missing later
                        kb[0x1C] = (byte)(kb[0x1C] & ~1);
                        string kname = Path.GetFileNameWithoutExtension(t.Path.Replace('\\', '/'));
                        string kres = $"product/model/esf/esf{ch:000}/{co:000}/mvrecolor/{slug}/kept/{kname}.tex".ToLowerInvariant();
                        var kdst = Path.Combine(modDir, "natives", "stm", (kres + "." + TexVersion).Replace('/', Path.DirectorySeparatorChar));
                        Directory.CreateDirectory(Path.GetDirectoryName(kdst)!);
                        File.WriteAllBytes(kdst, kb);
                        relocated[t.Path] = kres;
                        moved++;
                        continue;
                    }
                    if (!plain.StartsWith(own, StringComparison.OrdinalIgnoreCase))
                    {
                        if (relocated.ContainsKey(t.Path)) continue;
                        // A shared texture a mod replaced: a copy under the export's own folder
                        var loc = Sf6Paths.ResolveTexture(vfs, t.Path);
                        if (loc is null || !vfs.IsModFile(loc) || !loc.Path.EndsWith("." + TexVersion, StringComparison.OrdinalIgnoreCase)) continue;
                        if (vfs.ReadFile(loc.Path) is not { Length: > 0x20 } bytes) continue;
                        bytes[0x1C] = (byte)(bytes[0x1C] & ~1);   // a complete texture, no streaming copy
                        string name = Path.GetFileNameWithoutExtension(t.Path.Replace('\\', '/'));
                        uint hash = 2166136261;
                        foreach (char c in t.Path.ToLowerInvariant()) hash = (hash ^ c) * 16777619;
                        string res = $"product/model/esf/esf{ch:000}/{co:000}/mvrecolor/{slug}/shared/{name}_{hash.ToString("x8")[..4]}.tex".ToLowerInvariant();
                        var dst = Path.Combine(modDir, "natives", "stm", (res + "." + TexVersion).Replace('/', Path.DirectorySeparatorChar));
                        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                        File.WriteAllBytes(dst, bytes);
                        relocated[t.Path] = res;
                        moved++;
                        continue;
                    }
                    var streaming = Sf6Paths.Prefix + "streaming/" + plain[Sf6Paths.Prefix.Length..];
                    foreach (var ver in Sf6Paths.TexVersions) { used.Add($"{plain}.{ver}"); used.Add($"{streaming}.{ver}"); }
                }
        // Physics chains next to each mesh or one folder up, and the costume's color presets (also from a pak mod)
        foreach (var p in parts)
        {
            var mesh = p.MeshPath.Replace('\\', '/');
            int slash = mesh.LastIndexOf('/'), dot = mesh.IndexOf(".mesh", StringComparison.OrdinalIgnoreCase);
            if (slash < 0 || dot < slash) continue;
            string dir = mesh[..slash], stem = mesh[(slash + 1)..dot];
            used.Add($"{dir}/{stem}_chain.chain.52");
            if (dir.LastIndexOf('/') is int up and > 0) used.Add($"{dir[..up]}/{stem}_chain.chain.52");
        }
        for (int c = 0; c <= 30; c++) used.Add(SF6Viewer.Formats.Rsz.CostumeColorPreset.PresetPath(ch, co, c));
        // Everything else in the costume's own folders (physics chains, color presets, extra meshes)
        // (shared textures were handled above; only own-folder files are copied at their own paths)
        foreach (var folder in new[] { $"natives/stm/product/model/esf/esf{ch:000}/{co:000}", $"natives/stm/streaming/product/model/esf/esf{ch:000}/{co:000}" })
        {
            var dir = Path.Combine(vfs.GameRoot, folder.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                used.Add(Path.GetRelativePath(vfs.GameRoot, f).Replace('\\', '/'));
        }

        int n = moved;
        foreach (var path in used)
        {
            if (path.Contains("/mvrecolor/", StringComparison.OrdinalIgnoreCase)) continue;   // other recolor exports
            if (vfs.Locate(path) is not { } loc || !vfs.IsModFile(loc)) continue;
            var dest = Path.Combine(modDir, path.Replace('/', Path.DirectorySeparatorChar));
            if (loc.Origin != FileOrigin.Memory && File.Exists(dest)) continue;             // an imported mod's copy is there already (fused memory files always win)
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (loc.Origin == FileOrigin.Loose) File.Copy(loc.Container, dest);
            else if (vfs.ReadFile(path) is { } bytes) File.WriteAllBytes(dest, bytes);
            else continue;
            n++;
        }
        return n;
    }

    /// <summary>
    /// A texture of an earlier export that isn't where a material says: older slot exports moved their files to the target
    /// slot (".../esf016/001/mvrecolor/x/..." became ".../esf016/004/mvrecolor/x/...") but left a material outside that slot
    /// pointing at the old place. The same file under another slot's folder is the one meant.
    /// </summary>
    private static FileLocation? MovedBakedTexture(GameFileSystem vfs, int ch, string texturePath)
    {
        var m = System.Text.RegularExpressions.Regex.Match(texturePath.Replace('\\', '/'), $@"^(.*?/esf{ch:000}/)(\d{{3}})(/mvrecolor/.*)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        for (int c = 0; c <= CostumeScanner.MaxCostume; c++)
        {
            if (c == int.Parse(m.Groups[2].Value)) continue;
            if (Sf6Paths.ResolveTexture(vfs, $"{m.Groups[1].Value}{c:000}{m.Groups[3].Value}") is { } loc) return loc;
        }
        return null;
    }

    private static string? Tex(MdfMaterial m, string type) => m.Textures.FirstOrDefault(t => t.Type.Equals(type, StringComparison.OrdinalIgnoreCase))?.Path is { Length: > 0 } p ? p : null;

    private static (TexFile? tex, byte[]? raw) ReadTex(GameFileSystem vfs, string path)
    {
        var loc = Sf6Paths.ResolveTexture(vfs, path);
        if (loc is null || vfs.ReadFile(loc.Path) is not { } raw) return (null, null);
        try { return (TexFile.Parse(raw), raw); } catch { return (null, null); }
    }

    /// <summary>The preview shader (ModelRenderer applyTint / applyEdit) on the CPU, in linear color</summary>
    private static Vector3 Shade(Vector3 albedo, CpuMaterial mat, MaterialEdit e, Vector4 m1, Vector4 m2)
    {
        var a = albedo;
        if (mat.Tint is { } t)
        {
            static Vector3 Mix(Vector3 x, Vector3 y, float k) => x + (y - x) * k;
            if (mat.WholeTint) a = Mix(a, a * new Vector3(t[0].X, t[0].Y, t[0].Z) * 2, t[0].W);
            else
            {
                var b = a;
                float[] k1 = [m1.X, m1.Y, m1.Z, m1.W], k2 = [m2.X, m2.Y, m2.Z, m2.W];
                for (int i = 0; i < 4; i++) a = Mix(a, (mat.TintLayers ? b : a) * new Vector3(t[i].X, t[i].Y, t[i].Z) * 2, k1[i] * t[i].W);
                for (int i = 0; i < 4; i++) a = Mix(a, (mat.TintLayers ? b : a) * new Vector3(t[i + 4].X, t[i + 4].Y, t[i + 4].Z) * 2, k2[i] * t[i + 4].W);
            }
            a = Vector3.Clamp(a, Vector3.Zero, Vector3.One);
        }
        var bc = mat.BaseColor ?? Vector3.One;
        a *= bc;
        Vector3 c = e.Linear, ed;
        if (e.Mode == EditMode.Tint) ed = a * c * 2;
        else if (e.Mode == EditMode.Hue)
        {
            var g = new Vector3(MathF.Pow(Math.Clamp(a.X, 0, 1), 1 / 2.2f), MathF.Pow(Math.Clamp(a.Y, 0, 1), 1 / 2.2f), MathF.Pow(Math.Clamp(a.Z, 0, 1), 1 / 2.2f));
            var (hh, ss, vv) = ToHsv(g);
            hh = (hh + e.Hue / 360f) % 1f; if (hh < 0) hh += 1;
            var o = FromHsv(hh, Math.Clamp(ss * e.Saturation, 0, 1), vv * e.Brightness);
            o = Vector3.Clamp(o, Vector3.Zero, Vector3.One);
            ed = new Vector3(MathF.Pow(o.X, 2.2f), MathF.Pow(o.Y, 2.2f), MathF.Pow(o.Z, 2.2f));
        }
        else
        {
            float lum = Vector3.Dot(a, new Vector3(0.2126f, 0.7152f, 0.0722f));
            ed = c * Math.Clamp(MathF.Pow(lum / 0.2f, 0.75f), 0, 2.5f) * e.Brightness;
        }
        a = Vector3.Clamp(a + (ed - a) * Math.Clamp(e.Amount, 0, 1), Vector3.Zero, Vector3.One);
        // The game multiplies BaseColor in again
        return Vector3.Clamp(a / Vector3.Max(bc, new Vector3(0.05f)), Vector3.Zero, Vector3.One);
    }

    private static (float h, float s, float v) ToHsv(Vector3 c)
    {
        float max = MathF.Max(c.X, MathF.Max(c.Y, c.Z)), min = MathF.Min(c.X, MathF.Min(c.Y, c.Z)), d = max - min;
        float h = 0;
        if (d > 1e-6f)
        {
            if (max == c.X) h = ((c.Y - c.Z) / d) % 6f;
            else if (max == c.Y) h = (c.Z - c.X) / d + 2;
            else h = (c.X - c.Y) / d + 4;
            h /= 6f; if (h < 0) h += 1;
        }
        return (h, max > 1e-6f ? d / max : 0, max);
    }

    private static Vector3 FromHsv(float h, float s, float v)
    {
        static float F(float n, float h, float s, float v) { float k = (n + h * 6f) % 6f; return v - v * s * Math.Clamp(MathF.Min(k, 4 - k), 0, 1); }
        return new Vector3(F(5, h, s, v), F(3, h, s, v), F(1, h, s, v));
    }

    /// <summary>Where a paint layer has any paint, grown by <paramref name="grow"/> texels (so the color map and the color
    /// masks, at other sizes, agree at the edge)</summary>
    private static bool[] PaintCoverage(PaintLayer l, int grow)
    {
        int n = l.Size;
        var cov = new bool[n * n];
        for (int i = 0; i < cov.Length; i++) cov[i] = l.Rgba[i * 4 + 3] > 0;
        for (int s = 0; s < grow; s++)
        {
            var src = (bool[])cov.Clone();
            Parallel.For(0, n, y =>
            {
                for (int x = 0; x < n; x++)
                {
                    int i = y * n + x;
                    if (src[i]) continue;
                    if (src[y * n + (x + 1) % n] || src[y * n + (x + n - 1) % n] || src[((y + 1) % n) * n + x] || src[((y + n - 1) % n) * n + x]) cov[i] = true;
                }
            });
        }
        return cov;
    }

    /// <summary>How much color region <paramref name="slot"/> covers a texel: its channel in color mask 1 (0-3) or 2 (4-7)</summary>
    private static float RegionWeight(Vector4 m1, Vector4 m2, int slot) => slot switch
    {
        0 => m1.X, 1 => m1.Y, 2 => m1.Z, 3 => m1.W, 4 => m2.X, 5 => m2.Y, 6 => m2.Z, 7 => m2.W, _ => 0,
    };

    private static Vector4 Sample((byte[] px, int w, int h)? tex, float u, float v)
    {
        if (tex is not { } t) return Vector4.Zero;
        u -= MathF.Floor(u); v -= MathF.Floor(v);
        int x = Math.Clamp((int)(u * t.w), 0, t.w - 1), y = Math.Clamp((int)(v * t.h), 0, t.h - 1);
        int i = (y * t.w + x) * 4;
        return new Vector4(t.px[i], t.px[i + 1], t.px[i + 2], t.px[i + 3]) / 255f;
    }

    /// <summary>
    /// Marks the texels a material's triangles cover (its UVs, wrapped) with <paramref name="id"/>; with
    /// <paramref name="uv1Out"/>, also stores the second UV set at each texel (for color masks on the second UVs).
    /// </summary>
    private static void Rasterize(MeshData mesh, int matIndex, int w, int h, bool useUv1, int[] owner, int id, float[]? uv1Out, bool overwrite = true)
    {
        var uv = useUv1 && mesh.Uv1 is not null ? mesh.Uv1 : mesh.Uv0;
        var uvB = mesh.Uv1;
        var pos = mesh.Positions;
        var seen = new HashSet<(Vector2, Vector2, Vector2)>();
        foreach (var sm in mesh.SubMeshes.Where(s => s.MaterialIndex == matIndex))
            for (int t = sm.IndexStart; t + 2 < sm.IndexStart + sm.IndexCount; t += 3)
            {
                int i0 = (int)mesh.Indices[t], i1 = (int)mesh.Indices[t + 1], i2 = (int)mesh.Indices[t + 2];
                var p0 = new Vector2(uv[i0 * 2] * w, uv[i0 * 2 + 1] * h);
                var p1 = new Vector2(uv[i1 * 2] * w, uv[i1 * 2 + 1] * h);
                var p2 = new Vector2(uv[i2 * 2] * w, uv[i2 * 2 + 1] * h);
                float minX = MathF.Min(p0.X, MathF.Min(p1.X, p2.X)), maxX = MathF.Max(p0.X, MathF.Max(p1.X, p2.X));
                float minY = MathF.Min(p0.Y, MathF.Min(p1.Y, p2.Y)), maxY = MathF.Max(p0.Y, MathF.Max(p1.Y, p2.Y));
                if (maxX - minX > w * 2 || maxY - minY > h * 2 || float.IsNaN(minX + minY)) continue;
                float area = (p1.X - p0.X) * (p2.Y - p0.Y) - (p2.X - p0.X) * (p1.Y - p0.Y);
                if (MathF.Abs(area) < 1e-8f) continue;
                // Collapsed triangles (mods hide unwanted geometry by squashing it to a point, often thousands of copies
                // of one big UV triangle) aren't visible: they must not claim texels, and would take minutes to fill
                var q0 = new Vector3(pos[i0 * 3], pos[i0 * 3 + 1], pos[i0 * 3 + 2]);
                var e1 = new Vector3(pos[i1 * 3], pos[i1 * 3 + 1], pos[i1 * 3 + 2]) - q0;
                var e2 = new Vector3(pos[i2 * 3], pos[i2 * 3 + 1], pos[i2 * 3 + 2]) - q0;
                if (Vector3.Cross(e1, e2).LengthSquared() < 1e-20f) continue;
                if (!seen.Add((p0, p1, p2))) continue;
                for (int y = (int)MathF.Floor(minY); y <= (int)MathF.Ceiling(maxY); y++)
                {
                    // Only the span of this row the triangle crosses (a thin diagonal sliver has a huge bounding box)
                    float py = y + 0.5f, xl = float.MaxValue, xr = float.MinValue;
                    Span(p0, p1, py, ref xl, ref xr); Span(p1, p2, py, ref xl, ref xr); Span(p2, p0, py, ref xl, ref xr);
                    if (xl > xr) continue;
                    int x0 = Math.Max((int)MathF.Floor(minX), (int)MathF.Floor(xl - 0.5f) - 1);
                    int x1 = Math.Min((int)MathF.Ceiling(maxX), (int)MathF.Ceiling(xr - 0.5f) + 1);
                    for (int x = x0; x <= x1; x++)
                    {
                        var p = new Vector2(x + 0.5f, y + 0.5f);
                        float b0 = ((p1.X - p.X) * (p2.Y - p.Y) - (p2.X - p.X) * (p1.Y - p.Y)) / area;
                        float b1 = ((p2.X - p.X) * (p0.Y - p.Y) - (p0.X - p.X) * (p2.Y - p.Y)) / area;
                        float b2 = 1 - b0 - b1;
                        if (b0 < -1e-4f || b1 < -1e-4f || b2 < -1e-4f) continue;
                        int wx = ((x % w) + w) % w, wy = ((y % h) + h) % h, i = wy * w + wx;
                        if (!overwrite && owner[i] >= 0) continue;
                        owner[i] = id;
                        if (uv1Out is not null && uvB is not null)
                        {
                            uv1Out[i * 2] = b0 * uvB[i0 * 2] + b1 * uvB[i1 * 2] + b2 * uvB[i2 * 2];
                            uv1Out[i * 2 + 1] = b0 * uvB[i0 * 2 + 1] + b1 * uvB[i1 * 2 + 1] + b2 * uvB[i2 * 2 + 1];
                        }
                    }
                }
            }
    }

    /// <summary>Widens [xl, xr] by where the edge a-b crosses the row at height py</summary>
    private static void Span(Vector2 a, Vector2 b, float py, ref float xl, ref float xr)
    {
        if ((a.Y > py && b.Y > py) || (a.Y < py && b.Y < py)) return;
        if (MathF.Abs(b.Y - a.Y) < 1e-6f) { xl = MathF.Min(xl, MathF.Min(a.X, b.X)); xr = MathF.Max(xr, MathF.Max(a.X, b.X)); return; }
        float x = a.X + (py - a.Y) / (b.Y - a.Y) * (b.X - a.X);
        xl = MathF.Min(xl, x); xr = MathF.Max(xr, x);
    }

    /// <summary>Grows each owner region into empty texels, so filtering and mips at the UV seams keep the new color</summary>
    private static void Dilate(int[] owner, float[]? uv1, int w, int h, int steps)
    {
        for (int s = 0; s < steps; s++)
        {
            var src = (int[])owner.Clone();
            Parallel.For(0, h, y =>
            {
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    if (src[i] >= 0) continue;
                    int n = x > 0 && src[i - 1] >= 0 ? i - 1 : x < w - 1 && src[i + 1] >= 0 ? i + 1
                          : y > 0 && src[i - w] >= 0 ? i - w : y < h - 1 && src[i + w] >= 0 ? i + w : -1;
                    if (n < 0) continue;
                    owner[i] = src[n];
                    if (uv1 is not null) { uv1[i * 2] = uv1[n * 2]; uv1[i * 2 + 1] = uv1[n * 2 + 1]; }
                }
            });
        }
    }

    private static float[] SrgbToLinearTable()
    {
        var t = new float[256];
        for (int i = 0; i < 256; i++) { float v = i / 255f; t[i] = v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f); }
        return t;
    }

    private static byte ToSrgb(float v)
    {
        v = Math.Clamp(v, 0, 1);
        float s = v <= 0.0031308f ? v * 12.92f : 1.055f * MathF.Pow(v, 1 / 2.4f) - 0.055f;
        return (byte)Math.Clamp((int)MathF.Round(s * 255), 0, 255);
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (char c in name.ToLowerInvariant()) sb.Append(c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : '_');
        var s = sb.ToString().Trim('_');
        return s.Length == 0 ? "recolor" : s.Length > 32 ? s[..32] : s;
    }

    private static string SafeFolderName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        // No "." / ".." (they'd name the output folder itself or its parent) and no trailing dots Windows drops
        var s = new string(name.Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim().Trim('.').Trim();
        return s.Length == 0 ? "SF6 Recolor" : s;
    }

    private static void CopyTree(string from, string to, Func<string, bool>? allow = null)
    {
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(from, f);
            if (rel.Equals("modinfo.ini", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".pak", StringComparison.OrdinalIgnoreCase)) continue;
            if (allow is not null && !allow(rel.Replace('\\', '/'))) continue;
            var dst = Path.Combine(to, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(f, dst, true);
        }
    }
}
