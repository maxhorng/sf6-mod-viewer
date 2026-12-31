using System.Buffers.Binary;
using System.Numerics;
using System.Text.RegularExpressions;
using SF6Viewer.App.Rendering;
using SF6Viewer.Formats.Mdf;
using SF6Viewer.Formats.Mesh;
using SF6Viewer.Formats.Physics;
using SF6Viewer.Formats.Rsz;
using SF6Viewer.Formats.Vfs;
using SF6Viewer.Formats.Tex;

namespace SF6Viewer.App.Editing;

public enum FusionPhysicsMode
{
    AutoFollowClothes = 0,
    UseSourceB = 1,
    KeepSourceA = 2,
}

/// <summary>One material group inside a source part (01 Body or 02 Hair) available for Outfit Fusion.</summary>
public sealed class FusionMaterialInfo
{
    public required int MaterialIndex { get; init; }
    public required string Name { get; init; }
    public required int TriangleCount { get; init; }
    public required bool IsSkin { get; init; }
    public required bool IsHair { get; init; }
    public required List<int> SubMeshIndices { get; init; }
}

/// <summary>Loaded source part (mesh + raw mdf2 materials) from either Source A (current costume) or Source B (vanilla / 2nd mod).</summary>
public sealed class FusionSourcePart
{
    public required int Character { get; init; }
    public required int Costume { get; init; }
    public required int PartNumber { get; init; }
    public required string MeshPath { get; init; }
    public required string MdfPath { get; init; }
    public required MeshData Mesh { get; init; }
    public required List<MdfRawMaterial> RawMaterials { get; init; }
    public required bool IsOfficialMesh { get; init; }
    public required List<FusionMaterialInfo> Materials { get; init; }
}

/// <summary>User's selection and deformation state for one material in Outfit Fusion.</summary>
public sealed class FusionEntry
{
    public required bool IsSecondary { get; init; }
    public required int MaterialIndex { get; init; }
    public required string SourceName { get; init; }
    public string OutputName { get; set; } = "";
    public required int TriangleCount { get; init; }
    public required bool IsSkin { get; init; }
    public required bool IsHair { get; init; }
    public bool Included { get; set; }
    /// <summary>Marks this included material as part of the body surface that cloth Auto Anti-Clipping pushes away from.</summary>
    public bool IsBodyCollider { get; set; }
    /// <summary>Source B only: a piece the current costume doesn't have (a material missing there, or with far more
    /// triangles than there, like a beard or pubic hair a mod puts in an empty slot of the same costume).</summary>
    public bool IsNewPiece { get; init; }
    public PieceDeformSettings Deform { get; } = new();
    public int LastPushedVertices { get; set; }
}

public sealed record FusionBuildResult(
    bool Ok,
    Dictionary<string, byte[]> MemoryFiles,
    int? RequiredExportSlot,
    string? SlotLockError,
    int TotalPushedVertices,
    bool UsedSecondaryPhysics,
    List<string> Warnings);

/// <summary>
/// Outfit Fusion (Stage 1): merges selected submeshes and materials from Source A (current costume / Mod 1)
/// and Source B (vanilla costume or a second imported mod) into a single valid SF6 .mesh.230110883 + .mdf2.31,
/// transferring Source B's color preset values into .mdf2 CustomizeColor_0..7, copying cloth/ribbon .chain.52 physics,
/// applying seam-safe inflation and auto anti-clipping push-out, and isolating conflicting textures.
/// </summary>
public static class OutfitFusion
{
    private static readonly Regex SkinNameRegex = new(
        @"body|skin|flesh|nipple|areola|genital|nail|arm|leg|hand|foot|torso|chest|butt",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HairNameRegex = new(
        @"hair|bangs|ponytail|braid|wig|eyebrow|eyelash",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Loads one part (e.g. 1 = Body, 2 = Hair) from a VFS view for fusion.</summary>
    public static FusionSourcePart? LoadPart(GameFileSystem vfs, int character, int costume, int partNumber, out string? error,
        string? meshPathOverride = null, string? mdfPathOverride = null)
    {
        error = null;
        string meshPath = meshPathOverride ?? CostumeScanner.MeshPath(character, costume, partNumber);
        var meshLoc = vfs.Locate(meshPath);
        // A part the costume borrows (000's shared hair, or another costume's head): the one its scene loads
        if (meshLoc is null && meshPathOverride is null && costume != 0
            && CostumeScanner.Resolve(vfs, character, costume).FirstOrDefault(cp => cp.Label.StartsWith($"{partNumber:00} ")) is { } borrowed
            && !borrowed.MeshPath.Equals(meshPath, StringComparison.OrdinalIgnoreCase))
            return LoadPart(vfs, character, costume, partNumber, out error, borrowed.MeshPath, borrowed.MdfPath ?? Sf6Paths.MdfForMesh(borrowed.MeshPath));
        if (meshLoc is null)
        {
            error = $"Missing mesh: {Path.GetFileName(meshPath)}";
            return null;
        }
        var meshBytes = vfs.ReadFile(meshPath);
        if (meshBytes is null)
        {
            error = $"Could not read mesh: {Path.GetFileName(meshPath)}";
            return null;
        }

        string mdfPath = mdfPathOverride ?? CostumeScanner.MdfPath(character, costume, partNumber);
        byte[]? mdfBytes = vfs.ReadFile(mdfPath);
        if (mdfBytes is null)
        {
            mdfPath = Sf6Paths.MdfForMesh(meshPath);
            mdfBytes = vfs.ReadFile(mdfPath);
        }
        if (mdfBytes is null)
        {
            error = $"Missing material file: {Path.GetFileName(mdfPath)}";
            return null;
        }

        MeshData mesh;
        List<MdfRawMaterial> rawMats;
        try
        {
            mesh = MeshFile.Read(meshBytes);
            rawMats = Mdf2Writer.ReadRaw(mdfBytes);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }

        var rawByName = new Dictionary<string, MdfRawMaterial>(StringComparer.OrdinalIgnoreCase);
        foreach (var rm in rawMats) rawByName.TryAdd(rm.Name, rm);

        var items = new List<FusionMaterialInfo>();
        for (int mi = 0; mi < mesh.MaterialNames.Count; mi++)
        {
            var subIndices = new List<int>();
            int tris = 0;
            for (int si = 0; si < mesh.SubMeshes.Count; si++)
            {
                if (mesh.SubMeshes[si].MaterialIndex != mi) continue;
                subIndices.Add(si);
                tris += mesh.SubMeshes[si].IndexCount / 3;
            }
            if (subIndices.Count == 0 || tris == 0) continue;

            string matName = mesh.MaterialNames[mi];
            var mdfMat = rawByName.GetValueOrDefault(matName);
            bool isHair = DetectHair(matName, mdfMat);
            bool isSkin = !isHair && DetectSkin(matName, mdfMat);
            items.Add(new FusionMaterialInfo
            {
                MaterialIndex = mi,
                Name = matName,
                TriangleCount = tris,
                IsSkin = isSkin,
                IsHair = isHair,
                SubMeshIndices = subIndices,
            });
        }

        return new FusionSourcePart
        {
            Character = character,
            Costume = costume,
            PartNumber = partNumber,
            MeshPath = meshPath,
            MdfPath = mdfPath,
            Mesh = mesh,
            RawMaterials = rawMats,
            IsOfficialMesh = !vfs.IsModFile(meshLoc),
            Materials = items,
        };
    }

    public static bool DetectHair(string matName, MdfRawMaterial? mdf)
    {
        if (mdf is not null && mdf.ShaderPath.Contains("Hair", StringComparison.OrdinalIgnoreCase))
            return true;
        return HairNameRegex.IsMatch(matName);
    }

    public static bool DetectSkin(string matName, MdfRawMaterial? mdf)
    {
        if (mdf is not null)
        {
            string sh = mdf.ShaderPath;
            if (sh.Contains("Body", StringComparison.OrdinalIgnoreCase)
                || sh.Contains("Skin", StringComparison.OrdinalIgnoreCase)
                || sh.Contains("Face", StringComparison.OrdinalIgnoreCase))
                return true;
            if (sh.Contains("Cloth", StringComparison.OrdinalIgnoreCase)
                || sh.Contains("Hair", StringComparison.OrdinalIgnoreCase)
                || sh.Contains("Glass", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return SkinNameRegex.IsMatch(matName);
    }

    /// <summary>Creates initial fusion entries with the default preset: Source A body/skin + Source B clothes (excluding hair).</summary>
    public static List<FusionEntry> CreateDefaultEntries(FusionSourcePart sourceA, FusionSourcePart sourceB)
    {
        var entries = new List<FusionEntry>();
        foreach (var m in sourceA.Materials)
        {
            entries.Add(new FusionEntry
            {
                IsSecondary = false,
                MaterialIndex = m.MaterialIndex,
                SourceName = m.Name,
                TriangleCount = m.TriangleCount,
                IsSkin = m.IsSkin,
                IsHair = m.IsHair,
                Included = m.IsSkin,
                IsBodyCollider = m.IsSkin,
            });
        }
        var aTris = sourceA.Materials.GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Max(m => m.TriangleCount), StringComparer.OrdinalIgnoreCase);
        foreach (var m in sourceB.Materials)
        {
            bool isNew = m.TriangleCount >= 16
                && (!aTris.TryGetValue(m.Name, out int at) || Math.Abs(m.TriangleCount - at) > Math.Max(16, at / 5));
            bool autoInclude = sourceB.PartNumber == 2 ? true : (!m.IsSkin && !m.IsHair);
            entries.Add(new FusionEntry
            {
                IsSecondary = true,
                MaterialIndex = m.MaterialIndex,
                SourceName = m.Name,
                TriangleCount = m.TriangleCount,
                IsSkin = m.IsSkin,
                IsHair = m.IsHair,
                Included = autoInclude,
                IsBodyCollider = false,
                IsNewPiece = isNew,
            });
        }
        AssignOutputNames(entries);
        return entries;
    }

    public static void ApplyPresetBaseBodySecondaryClothes(List<FusionEntry> entries, int partNumber = 1)
    {
        foreach (var e in entries)
        {
            e.Included = e.IsSecondary ? (partNumber == 2 || (!e.IsSkin && !e.IsHair)) : e.IsSkin;
            e.IsBodyCollider = !e.IsSecondary && e.IsSkin;
        }
        AssignOutputNames(entries);
    }

    /// <summary>Keep the whole current costume and add only Source B's new pieces (a beard, pubic hair...).</summary>
    public static void ApplyPresetAddPieces(List<FusionEntry> entries)
    {
        foreach (var e in entries)
        {
            e.Included = e.IsSecondary ? e.IsNewPiece : true;
            e.IsBodyCollider = !e.IsSecondary && e.IsSkin;
        }
        AssignOutputNames(entries);
    }

    public static void ApplyPresetSecondaryBodyBaseClothes(List<FusionEntry> entries, int partNumber = 1)
    {
        foreach (var e in entries)
        {
            e.Included = e.IsSecondary ? e.IsSkin : (partNumber == 2 || (!e.IsSkin && !e.IsHair));
            e.IsBodyCollider = e.IsSecondary && e.IsSkin;
        }
        AssignOutputNames(entries);
    }

    public static void AssignOutputNames(List<FusionEntry> entries, HashSet<string>? reservedPresetNamesForCrossCostumeB = null)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Source A keeps original names first so color presets and saved edits continue matching
        foreach (var e in entries.Where(x => !x.IsSecondary))
        {
            e.OutputName = MakeUnique(e.SourceName, used, "");
            if (e.Included) used.Add(e.OutputName);
        }
        foreach (var e in entries.Where(x => x.IsSecondary))
        {
            bool clashesPreset = reservedPresetNamesForCrossCostumeB is not null && reservedPresetNamesForCrossCostumeB.Contains(e.SourceName);
            string desired = clashesPreset ? e.SourceName + "_B" : e.SourceName;
            string name = e.Included
                ? MakeUnique(desired, used, "_B")
                : (used.Contains(desired) ? desired + "_B" : desired);
            e.OutputName = name;
            if (e.Included) used.Add(name);
        }
    }

    /// <summary>Builds the merged .mesh.230110883, .mdf2.31, physics .chain.52, and relocated Source B textures in memory.</summary>
    public static FusionBuildResult Build(
        GameFileSystem baseVfs,
        GameFileSystem sourceBVfs,
        int character,
        int costume,
        FusionSourcePart sourceA,
        FusionSourcePart sourceB,
        List<FusionEntry> entries,
        int sourceBColor = 1,
        FusionPhysicsMode physicsMode = FusionPhysicsMode.AutoFollowClothes,
        IReadOnlyDictionary<string, BoneFit>? boneFits = null,
        bool followBodyWeights = true,
        bool matchSkinTone = true)
    {
        var warnings = new List<string>();
        bool crossCharacter = sourceB.Character != character;

        var memoryFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var included = entries.Where(e => e.Included).ToList();
        if (included.Count == 0)
        {
            warnings.Add("No materials selected for fusion.");
            return new(false, memoryFiles, null, null, 0, false, warnings);
        }

        // Determine official-slot lock early so we know which costume slot this fusion will export to.
        var officialCostumes = new HashSet<int>();
        foreach (var entry in included)
        {
            var srcPart = entry.IsSecondary ? sourceB : sourceA;
            if (srcPart.IsOfficialMesh && srcPart.Character == character) officialCostumes.Add(srcPart.Costume);
        }
        bool officialFromOtherFighter = crossCharacter && sourceB.IsOfficialMesh && included.Any(e => e.IsSecondary);
        int? requiredExportSlot = null;
        string? slotLockError = null;
        if (officialCostumes.Count == 1)
        {
            requiredExportSlot = officialCostumes.First();
        }
        else if (officialCostumes.Count > 1)
        {
            var dlcSlots = officialCostumes.Where(c => c > 1).OrderBy(c => c).ToList();
            if (dlcSlots.Count == 1)
                requiredExportSlot = dlcSlots[0];
            else if (dlcSlots.Count == 0)
                requiredExportSlot = officialCostumes.Max();
            else
            {
                // Two official DLC costumes: the export goes to the costume being edited (Source A's) when it is one of
                // them, else the first. The other costume's textures are copied into the export (mvfusion), so the
                // pieces keep their look; its own cloth simulation stays with its own slot
                requiredExportSlot = dlcSlots.Contains(sourceA.Costume) ? sourceA.Costume : dlcSlots[0];
                warnings.Add("Combines two official DLC costumes: the export goes to the slot shown below. Both DLC costumes must be owned for it to show in game.");
            }
        }
        // Another fighter's official clothes: retargeted onto this skeleton, their textures read from the game
        // (mvfusion), so they export like a mod's. Only their own cloth simulation stays behind (see the Havok note below)
        if (officialFromOtherFighter)
            warnings.Add("Uses another fighter's official costume: the export uses that costume's textures from the game, so it must be owned for it to show in game.");
        // Hair or head only: the rest of the costume (its body and its scene) is the edited one's, so the export stays in
        // its slot even when every hair piece comes from another costume (that costume's own slot already has that hair)
        if (sourceA.PartNumber != 1 && !crossCharacter && requiredExportSlot is int lockedTo && lockedTo != costume)
        {
            requiredExportSlot = sourceA.IsOfficialMesh || officialCostumes.Count > 0 ? costume : null;
            slotLockError = null;
        }
        int effectiveExportSlot = requiredExportSlot ?? costume;

        // Source A's part borrowed from another costume (000's shared hair): the result is written at this costume's own
        // paths and its scene is pointed there, so the shared part (and every other costume using it) stays as it is
        string? borrowedPrefix = null;
        {
            var bm = Regex.Match(sourceA.MeshPath.Replace('\\', '/'), @"esf(\d{3})/(\d{3})/(\d{2})/esf\d{3}_\d{3}_\d{2}\.mesh", RegexOptions.IgnoreCase);
            if (bm.Success && int.Parse(bm.Groups[1].Value) == character && int.Parse(bm.Groups[2].Value) != costume)
            {
                borrowedPrefix = $"esf{character:000}/{bm.Groups[2].Value}/{bm.Groups[3].Value}/esf{character:000}_{bm.Groups[2].Value}_{bm.Groups[3].Value}";
                sourceA = new FusionSourcePart
                {
                    Character = sourceA.Character, Costume = costume, PartNumber = sourceA.PartNumber,
                    MeshPath = CostumeScanner.MeshPath(character, costume, sourceA.PartNumber),
                    MdfPath = CostumeScanner.MdfPath(character, costume, sourceA.PartNumber),
                    Mesh = sourceA.Mesh, RawMaterials = sourceA.RawMaterials, IsOfficialMesh = sourceA.IsOfficialMesh, Materials = sourceA.Materials,
                };
            }
        }

        // Load Source A & Source B color presets so cross-costume / renamed Source B clothes keep their full colors
        bool crossCostumePreview = crossCharacter || sourceB.Costume != costume;
        bool crossCostumeExport = crossCharacter || sourceB.Costume != effectiveExportSlot;
        var aPreset = TryReadPreset(baseVfs, character, costume, 1);
        var bPreset = TryReadPreset(sourceBVfs, sourceB.Character, sourceB.Costume, sourceBColor);
        var bBasePreset = sourceBColor == 1 ? TryReadPreset(sourceBVfs, sourceB.Character, sourceB.Costume, 0) : null;

        // Only reserve Source A's preset material names against Source B when Source B will NOT be exported
        // onto Source B's own costume slot (otherwise keep Source B's native names so in-game Color 1..10 work).
        HashSet<string>? reservedA = crossCostumeExport && aPreset is not null
            ? aPreset.MaterialsFor(sourceA.PartNumber).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        AssignOutputNames(entries, reservedA);

        // Physics (.chain.52 & .havokcloth.1.x64): ribbons, sleeves, tassels, and skirts from Source B need Source B's
        // physics & skeleton order so Havok cloth sleeves/skirts and chains work properly in-game.
        bool useBPhysics = physicsMode switch
        {
            FusionPhysicsMode.UseSourceB => true,
            FusionPhysicsMode.KeepSourceA => false,
            _ => included.Count(e => e.IsSecondary && !e.IsBodyCollider) > included.Count(e => !e.IsSecondary && !e.IsBodyCollider),
        };

        // One skeleton leads the merged mesh (the slot's official costume, or the physics owner); the other source's
        // pieces are moved onto its bind pose first, so they don't shift in game when the two costumes were bound in
        // different poses (e.g. Juri C3's wide-legged pajamas vs C1). Another fighter's skeleton never leads: this
        // fighter's animations drive the bones by name and bind pose.
        bool baseIsB = !crossCharacter && (requiredExportSlot == sourceB.Costume || useBPhysics);
        static FusionSourcePart WithMesh(FusionSourcePart p, MeshData m) => new()
        {
            Character = p.Character, Costume = p.Costume, PartNumber = p.PartNumber, MeshPath = p.MeshPath, MdfPath = p.MdfPath,
            Mesh = m, RawMaterials = p.RawMaterials, IsOfficialMesh = p.IsOfficialMesh, Materials = p.Materials,
        };
        if (crossCharacter)
            // Clothes from another fighter: also fitted to this fighter's body width and skin weights
            sourceB = WithMesh(sourceB, FusionRetarget.Retarget(sourceB.Mesh, sourceA.Mesh, boneFits,
                sourceB.Materials.Where(m => m.IsSkin).SelectMany(m => m.SubMeshIndices).ToList(),
                sourceA.Materials.Where(m => m.IsSkin).SelectMany(m => m.SubMeshIndices).ToList(), followBodyWeights,
                ChainBoneNames(sourceBVfs, sourceB)).Mesh);
        else if (baseIsB)
            sourceA = WithMesh(sourceA, FusionRetarget.Retarget(sourceA.Mesh, sourceB.Mesh, followBodyWeights: false).Mesh);
        else
            sourceB = WithMesh(sourceB, FusionRetarget.Retarget(sourceB.Mesh, sourceA.Mesh, followBodyWeights: false).Mesh);
        // Same fighter: clothes lying on the skin still take the (modded) body's skin weights, so a body mod's extra
        // shape (buttock / chest helper bones) bends the clothes with it instead of poking through
        if (!crossCharacter && followBodyWeights)
            sourceB = WithMesh(sourceB, FusionRetarget.Retarget(sourceB.Mesh, sourceA.Mesh, null, null,
                sourceA.Materials.Where(m => m.IsSkin).SelectMany(m => m.SubMeshIndices).ToList(), true,
                ChainBoneNames(sourceBVfs, sourceB)).Mesh);
        var skelBase = baseIsB ? sourceB.Mesh : sourceA.Mesh;

        var infoA = sourceA.Materials.ToDictionary(m => m.MaterialIndex);
        var infoB = sourceB.Materials.ToDictionary(m => m.MaterialIndex);
        var rawA = new Dictionary<string, MdfRawMaterial>(StringComparer.OrdinalIgnoreCase);
        foreach (var rm in sourceA.RawMaterials) rawA.TryAdd(rm.Name, rm);
        var rawB = new Dictionary<string, MdfRawMaterial>(StringComparer.OrdinalIgnoreCase);
        foreach (var rm in sourceB.RawMaterials) rawB.TryAdd(rm.Name, rm);

        // Build body collider once if any included piece enables AutoAntiClip
        MeshDeformer.BodyCollider? collider = null;
        if (included.Any(e => e.Deform.AutoAntiClip))
        {
            var bodyPieces = new List<(MeshData mesh, int smIdx)>();
            foreach (var b in included.Where(e => e.IsBodyCollider))
            {
                var part = b.IsSecondary ? sourceB : sourceA;
                var dict = b.IsSecondary ? infoB : infoA;
                if (dict.TryGetValue(b.MaterialIndex, out var mi))
                    foreach (int si in mi.SubMeshIndices)
                        bodyPieces.Add((part.Mesh, si));
            }
            if (bodyPieces.Count > 0)
                collider = new MeshDeformer.BodyCollider(bodyPieces);
            else
                warnings.Add("Auto anti-clipping is enabled, but no body collider material is marked.");
        }

        var mergePieces = new List<MeshMergePiece>();
        var mergedMdfMats = new List<MdfRawMaterial>();
        var relocatedB = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int totalPushed = 0;

        // Another fighter's body: its skin color maps are shifted to this fighter's skin tone (per color channel, measured
        // over each one's skin), so the new body matches the head in game as well as in the preview
        Vector3? skinGain = null;
        if (matchSkinTone && crossCharacter && included.Any(e => e.IsSecondary && e.IsSkin))
        {
            var toneA = SkinTone(baseVfs, sourceA, infoA, sourceA.Materials.Where(m => m.IsSkin).Select(m => m.Name), rawA);
            var toneB = SkinTone(sourceBVfs, sourceB, infoB, included.Where(e => e.IsSecondary && e.IsSkin).Select(e => e.SourceName), rawB);
            if (toneA is { } ta && toneB is { } tb && tb.X > 1e-4f && tb.Y > 1e-4f && tb.Z > 1e-4f)
                skinGain = Vector3.Clamp(ta / tb, new Vector3(0.25f), new Vector3(4f));
        }
        // The skin tone itself is mostly the skin color of the color preset (slot 0 of the body and face, e.g. Elena's
        // dark brown, Chun-Li's neutral): Source B's skin takes this fighter's
        (Vector3 color, float rate)? skinTint = matchSkinTone && crossCharacter ? SkinTint(aPreset, sourceA, rawA) : null;

        foreach (var entry in included)
        {
            var srcPart = entry.IsSecondary ? sourceB : sourceA;
            var infoDict = entry.IsSecondary ? infoB : infoA;
            var rawDict = entry.IsSecondary ? rawB : rawA;
            if (!infoDict.TryGetValue(entry.MaterialIndex, out var matInfo)) continue;

            float[]? posOverride = null;
            float[]? normOverride = null;
            entry.LastPushedVertices = 0;
            if (entry.Deform.HasAnyEffect)
            {
                var col = entry.IsBodyCollider ? null : collider;
                var (pOut, nOut, pushed) = MeshDeformer.DeformSubMeshes(srcPart.Mesh, matInfo.SubMeshIndices, entry.Deform, col);
                posOverride = pOut;
                normOverride = nOut;
                entry.LastPushedVertices = pushed;
                totalPushed += pushed;
            }

            foreach (int si in matInfo.SubMeshIndices)
            {
                mergePieces.Add(new MeshMergePiece
                {
                    Source = srcPart.Mesh,
                    SubMeshIndex = si,
                    MaterialName = entry.OutputName,
                    PositionsOverride = posOverride,
                    NormalsOverride = normOverride,
                });
            }

            if (!rawDict.TryGetValue(entry.SourceName, out var origMat))
            {
                warnings.Add($"Material '{entry.SourceName}' not found in .mdf2.");
                continue;
            }

            var cloned = CloneRawMaterial(origMat, entry.OutputName);

            // Transfer Source B's costume color preset into the merged .mdf2's CustomizeColor_0..7 so fused clothes
            // keep their original colors both in preview and in-game (instead of turning raw gray).
            if (entry.IsSecondary && (bPreset is not null || bBasePreset is not null))
            {
                bool targetPresetCoversIt = !crossCostumePreview
                    && entry.OutputName.Equals(entry.SourceName, StringComparison.OrdinalIgnoreCase)
                    && aPreset?.Find(sourceA.PartNumber, entry.OutputName) is not null;
                if (!targetPresetCoversIt)
                    BakePresetColorsIntoMdf(cloned, entry.SourceName, sourceB.PartNumber, bPreset, bBasePreset);
            }
            if (entry.IsSecondary && entry.IsSkin && skinTint is { } st)
                WriteSkinSlot(cloned, st.color, st.rate);

            // Isolate any Source B texture that differs from Source A
            if (entry.IsSecondary)
            {
                foreach (var tex in cloned.Textures)
                {
                    if (string.IsNullOrEmpty(tex.Path) || tex.Path.StartsWith("systems/", StringComparison.OrdinalIgnoreCase))
                        continue;

                    bool toneThis = skinGain is not null && entry.IsSkin && ModelLoader.AlbedoTypes.Contains(tex.Type, StringComparer.OrdinalIgnoreCase);
                    string cacheKey = toneThis ? tex.Path + "|skintone" : tex.Path;
                    if (relocatedB.TryGetValue(cacheKey, out var existingPath))
                    {
                        tex.Path = existingPath;
                        continue;
                    }

                    var locB = Sf6Paths.ResolveTexture(sourceBVfs, tex.Path);
                    if (locB is null) continue;
                    var locA = Sf6Paths.ResolveTexture(baseVfs, tex.Path);

                    bool needsIsolate = locA is null
                        || sourceBVfs.IsModFile(locB)
                        || baseVfs.IsModFile(locA)
                        || !string.Equals(locA.Container, locB.Container, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(locA.Path, locB.Path, StringComparison.OrdinalIgnoreCase);

                    if (!needsIsolate && !toneThis) continue;

                    var texBytes = sourceBVfs.ReadFile(locB.Path);
                    if (texBytes is null) continue;
                    texBytes = (byte[])texBytes.Clone();
                    if (texBytes.Length > 0x1C)
                        texBytes[0x1C] = (byte)(texBytes[0x1C] & ~1); // standalone full-res texture, no streaming lookup

                    string ver = Sf6Paths.TexVersions.FirstOrDefault(v => locB.Path.EndsWith("." + v, StringComparison.OrdinalIgnoreCase))
                                 ?? Sf6Paths.TexVersions[0];
                    if (toneThis && ShiftTone(texBytes, skinGain!.Value) is { } toned) texBytes = toned;
                    string stem = Path.GetFileNameWithoutExtension(tex.Path.Replace('\\', '/')) + (toneThis ? "_tone" : "");
                    uint hash = Fnv1a(cacheKey.ToLowerInvariant());
                    string newRes = $"product/model/esf/esf{character:000}/{costume:000}/mvfusion/{stem}_{hash:x8}.tex".ToLowerInvariant();
                    string newVPath = $"natives/stm/{newRes}.{ver}";

                    memoryFiles[newVPath] = texBytes;
                    relocatedB[cacheKey] = newRes;
                    tex.Path = newRes;
                }
            }

            mergedMdfMats.Add(cloned);
        }

        if (mergePieces.Count == 0 || mergedMdfMats.Count == 0)
        {
            warnings.Add("Nothing to merge.");
            return new(false, memoryFiles, requiredExportSlot, slotLockError, totalPushed, false, warnings);
        }




        var mergedMesh = MeshWriter.Merge(mergePieces, baseSkeletonSource: skelBase);
        DisableHavokCloth(baseVfs, sourceBVfs, character, costume, sourceA, sourceB, mergedMesh, memoryFiles, warnings);
        memoryFiles[sourceA.MeshPath] = MeshWriter.Write(mergedMesh);
        memoryFiles[sourceA.MdfPath] = Mdf2Writer.Write(mergedMdfMats);
        AddSourceBToPresets(baseVfs, sourceBVfs, character, costume, effectiveExportSlot, sourceA, sourceB, sourceBColor, included, aPreset, bPreset, memoryFiles);
        if (borrowedPrefix is not null)
        {
            string ownPrefix = $"esf{character:000}/{costume:000}/{sourceA.PartNumber:00}/esf{character:000}_{costume:000}_{sourceA.PartNumber:00}";
            string? scenePath = RecolorExporter.FindScene(baseVfs, character, costume);
            byte[]? scene = scenePath is not null && baseVfs.ReadFile(scenePath) is { } sb ? (byte[])sb.Clone() : null;
            if (scene is not null && RecolorExporter.ReplaceUtf16(scene, borrowedPrefix, ownPrefix) > 0)
                memoryFiles[scenePath!] = scene;
            else
                warnings.Add("This costume shares this part with other costumes and its scene file could not be pointed at its own copy, so in game it may keep showing the shared one.");
        }

        bool usedSecondaryPhysics = false;
        if (useBPhysics && FindChainBytes(sourceBVfs, sourceB.MeshPath, sourceB.Mesh) is { } bChainBytes)
        {
            string targetChainPath = TargetChainPath(baseVfs, sourceA.MeshPath);
            memoryFiles[targetChainPath] = bChainBytes;
            usedSecondaryPhysics = true;
        }
        if (useBPhysics && crossCharacter && FindHavokClothBytes(sourceBVfs, sourceB.Character, sourceB.Costume, sourceB.PartNumber) is not null)
            warnings.Add("Source B's Havok cloth was made for another fighter's body and isn't copied; those cloth bones follow the body instead.");
        else if (useBPhysics && FindHavokClothBytes(sourceBVfs, sourceB.Character, sourceB.Costume, sourceB.PartNumber) is { } bHavokBytes)
        {
            string targetHavokPath = $"natives/stm/product/model/esf/esf{character:000}/{costume:000}/esf{character:000}_{costume:000}_{sourceA.PartNumber:00}.havokcloth.1.x64";
            memoryFiles[targetHavokPath] = bHavokBytes;
            usedSecondaryPhysics = true;
        }

        return new(true, memoryFiles, requiredExportSlot, slotLockError, totalPushed, usedSecondaryPhysics, warnings);
    }

    /// <summary>
    /// Writes Source B's resolved linear CustomizeColor_0..7 and BlendRate floats directly into the material's
    /// .mdf2 property buffer so the material renders with its authentic colors even when moved to another costume slot.
    /// </summary>
    private static void BakePresetColorsIntoMdf(
        MdfRawMaterial mat, string sourceMatName, int partNumber, CostumeColorPreset? preset, CostumeColorPreset? basePreset)
    {
        var slots = preset?.Find(partNumber, sourceMatName);
        var baseSlots = basePreset?.Find(partNumber, sourceMatName);
        if (slots is null && baseSlots is null) return;

        bool isHair = mat.ShaderPath.Contains("Hair", StringComparison.OrdinalIgnoreCase);
        bool isSkin = mat.ShaderPath.Contains("Character_Body", StringComparison.OrdinalIgnoreCase)
                   || mat.ShaderPath.Contains("Character_Face", StringComparison.OrdinalIgnoreCase);

        static ColorSlot[]? ZeroOff(ColorSlot[]? s)
        {
            if (s is null || !s.Any(x => x.ZeroRate)) return s;
            var c = (ColorSlot[])s.Clone();
            for (int i = 0; i < c.Length; i++) if (c[i].ZeroRate) c[i] = c[i] with { Weight = 0, Enabled = false };
            return c;
        }
        if (!isHair) { slots = ZeroOff(slots); baseSlots = ZeroOff(baseSlots); }

        var propsByName = new Dictionary<string, MdfRawProperty>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in mat.Properties) propsByName.TryAdd(p.Name, p);

        for (int i = 0; i < CostumeColorPreset.SlotCount; i++)
        {
            if (!propsByName.TryGetValue($"CustomizeColor_{i}", out var colProp) || colProp.ParamCount < 3) continue;
            if (colProp.DataOffset < 0 || colProp.DataOffset + 12 > mat.PropertyBuffer.Length) continue;

            propsByName.TryGetValue($"CustomizeColor_{i}_BlendRate", out var rateProp);
            float curRate = 1f;
            bool hasRate = rateProp is not null && rateProp.ParamCount >= 1 && rateProp.DataOffset >= 0 && rateProp.DataOffset + 4 <= mat.PropertyBuffer.Length;
            if (hasRate) curRate = BinaryPrimitives.ReadSingleLittleEndian(mat.PropertyBuffer.AsSpan(rateProp!.DataOffset));
            bool mdfZeroRate = !isHair && hasRate && curRate <= 0f;

            float EffWeight(ColorSlot s) => mdfZeroRate && !s.ExplicitRate ? 0f : s.Weight;

            ColorSlot? chosen = null;
            if (slots is not null && slots[i].Enabled) chosen = slots[i];
            else if (baseSlots is not null && baseSlots[i].Enabled) chosen = baseSlots[i];
            else
            {
                ColorSlot? off = baseSlots is not null
                    ? (baseSlots[i].Weight > 0 ? baseSlots[i] : (ColorSlot?)null)
                    : (slots is not null && slots[i].Weight > 0 ? slots[i] : (ColorSlot?)null);
                if (off is { } o && !(isSkin && i == 0 && o.Color.X > 0.85f && o.Color.Y < 0.3f && o.Color.Z < 0.3f))
                    chosen = o;
            }
            if (chosen is not { } sl) continue;

            float weight = EffWeight(sl);
            if (weight <= 0f) continue;

            var lin = ModelLoader.ToLinear(sl.Color);
            // If the target color is very close to neutral 0.5, keep 0.50196 so it stays neutral; otherwise write exact linear color
            var span = mat.PropertyBuffer.AsSpan(colProp.DataOffset);
            BinaryPrimitives.WriteSingleLittleEndian(span[0..], lin.X);
            BinaryPrimitives.WriteSingleLittleEndian(span[4..], lin.Y);
            BinaryPrimitives.WriteSingleLittleEndian(span[8..], lin.Z);
            if (hasRate)
                BinaryPrimitives.WriteSingleLittleEndian(mat.PropertyBuffer.AsSpan(rateProp!.DataOffset), weight);
        }
    }

    /// <summary>Average linear color of the named skin materials as drawn (color map times BaseColor), weighted by the
    /// UV area of their triangles: the color map is read at each triangle's center</summary>
    private static Vector3? SkinTone(GameFileSystem vfs, FusionSourcePart part, Dictionary<int, FusionMaterialInfo> info,
        IEnumerable<string> materialNames, Dictionary<string, MdfRawMaterial> raw)
    {
        var names = new HashSet<string>(materialNames, StringComparer.OrdinalIgnoreCase);
        var sum = Vector3.Zero;
        double weight = 0;
        var texCache = new Dictionary<string, (byte[] px, int w, int h)?>(StringComparer.OrdinalIgnoreCase);
        var mesh = part.Mesh;
        foreach (var mi in info.Values.Where(m => names.Contains(m.Name)))
        {
            if (!raw.TryGetValue(mi.Name, out var rm)) continue;
            var albedo = rm.Textures.FirstOrDefault(x => ModelLoader.AlbedoTypes.Contains(x.Type, StringComparer.OrdinalIgnoreCase))?.Path;
            if (string.IsNullOrEmpty(albedo) || albedo.StartsWith("systems/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!texCache.TryGetValue(albedo, out var tex))
            {
                tex = null;
                if (Sf6Paths.ResolveTexture(vfs, albedo) is { } loc && vfs.ReadFile(loc.Path) is { } bytes)
                    try { var tf = TexFile.Parse(bytes); tex = (TexDecoder.DecodeRgba32(tf), tf.Width, tf.Height); } catch { }
                texCache[albedo] = tex;
            }
            if (tex is not { } tx) continue;
            var bc = RawVec3(rm, "BaseColor") ?? Vector3.One;
            foreach (int si in mi.SubMeshIndices)
            {
                var sm = mesh.SubMeshes[si];
                for (int i = sm.IndexStart; i + 2 < sm.IndexStart + sm.IndexCount; i += 3)
                {
                    int a = (int)mesh.Indices[i], b = (int)mesh.Indices[i + 1], c = (int)mesh.Indices[i + 2];
                    float ua = mesh.Uv0[a * 2], va = mesh.Uv0[a * 2 + 1], ub = mesh.Uv0[b * 2], vb = mesh.Uv0[b * 2 + 1], uc = mesh.Uv0[c * 2], vc = mesh.Uv0[c * 2 + 1];
                    float area = MathF.Abs((ub - ua) * (vc - va) - (uc - ua) * (vb - va)) * 0.5f;
                    if (area <= 0) continue;
                    float u = (ua + ub + uc) / 3f, v = (va + vb + vc) / 3f;
                    u -= MathF.Floor(u); v -= MathF.Floor(v);
                    int x = Math.Min((int)(u * tx.w), tx.w - 1), y = Math.Min((int)(v * tx.h), tx.h - 1), p = (y * tx.w + x) * 4;
                    var lin = new Vector3(SrgbToLinear(tx.px[p]), SrgbToLinear(tx.px[p + 1]), SrgbToLinear(tx.px[p + 2]));
                    sum += lin * bc * area;
                    weight += area;
                }
            }
        }
        return weight > 0 ? sum / (float)weight : null;
    }

    /// <summary>This fighter's skin color as the game shows it on the body: the preset's body skin slot, else the face's,
    /// else the body material's own CustomizeColor_0 (pure white is a mod placeholder: neutral)</summary>
    private static (Vector3 color, float rate) SkinTint(CostumeColorPreset? preset, FusionSourcePart sourceA, Dictionary<string, MdfRawMaterial> rawA)
    {
        foreach (var name in sourceA.Materials.Where(m => m.IsSkin).Select(m => m.Name))
            if (preset?.Find(sourceA.PartNumber, name) is { } s && s[0].Enabled && s[0].Weight > 0)
                return (ModelLoader.ToLinear(s[0].Color), s[0].Weight);
        if (preset?.Find(0, "esf_Head00") is { } h && h[0].Enabled && h[0].Weight > 0)
            return (ModelLoader.ToLinear(h[0].Color), h[0].Weight);
        foreach (var name in sourceA.Materials.Where(m => m.IsSkin).Select(m => m.Name))
            if (rawA.TryGetValue(name, out var rm) && RawVec3(rm, "CustomizeColor_0") is { } c && !(c.X > 0.99f && c.Y > 0.99f && c.Z > 0.99f))
                return (c, RawFloat(rm, "CustomizeColor_0_BlendRate") ?? 1f);
        return (new Vector3(0.5f), 1f);
    }

    private static void WriteSkinSlot(MdfRawMaterial m, Vector3 color, float rate)
    {
        var p = m.Properties.FirstOrDefault(x => x.Name.Equals("CustomizeColor_0", StringComparison.OrdinalIgnoreCase));
        if (p is null || p.ParamCount < 3 || p.DataOffset < 0 || p.DataOffset + 12 > m.PropertyBuffer.Length) return;
        var s = m.PropertyBuffer.AsSpan(p.DataOffset);
        BinaryPrimitives.WriteSingleLittleEndian(s, color.X);
        BinaryPrimitives.WriteSingleLittleEndian(s[4..], color.Y);
        BinaryPrimitives.WriteSingleLittleEndian(s[8..], color.Z);
        var r = m.Properties.FirstOrDefault(x => x.Name.Equals("CustomizeColor_0_BlendRate", StringComparison.OrdinalIgnoreCase));
        if (r is not null && r.ParamCount >= 1 && r.DataOffset >= 0 && r.DataOffset + 4 <= m.PropertyBuffer.Length)
            BinaryPrimitives.WriteSingleLittleEndian(m.PropertyBuffer.AsSpan(r.DataOffset), rate);
    }

    private static float? RawFloat(MdfRawMaterial m, string name)
    {
        var p = m.Properties.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return p is null || p.ParamCount < 1 || p.DataOffset < 0 || p.DataOffset + 4 > m.PropertyBuffer.Length ? null
            : BinaryPrimitives.ReadSingleLittleEndian(m.PropertyBuffer.AsSpan(p.DataOffset));
    }

    private static Vector3? RawVec3(MdfRawMaterial m, string name)
    {
        var p = m.Properties.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (p is null || p.ParamCount < 3 || p.DataOffset < 0 || p.DataOffset + 12 > m.PropertyBuffer.Length) return null;
        var s = m.PropertyBuffer.AsSpan(p.DataOffset);
        return new Vector3(BinaryPrimitives.ReadSingleLittleEndian(s), BinaryPrimitives.ReadSingleLittleEndian(s[4..]), BinaryPrimitives.ReadSingleLittleEndian(s[8..]));
    }

    private static float SrgbToLinear(byte c)
    {
        float s = c / 255f;
        return s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
    }

    private static byte LinearToSrgb(float l)
    {
        l = Math.Clamp(l, 0f, 1f);
        float s = l <= 0.0031308f ? l * 12.92f : 1.055f * MathF.Pow(l, 1f / 2.4f) - 0.055f;
        return (byte)Math.Clamp((int)MathF.Round(s * 255f), 0, 255);
    }

    /// <summary>The color map with each color channel scaled (in linear color) by <paramref name="gain"/>; alpha (the
    /// "dielectric" metal mask) as it was. Null when the texture can't be read.</summary>
    private static byte[]? ShiftTone(byte[] texBytes, Vector3 gain)
    {
        try
        {
            var tf = TexFile.Parse(texBytes);
            var px = TexDecoder.DecodeRgba32(tf);
            var lut = new byte[3][];
            for (int ch = 0; ch < 3; ch++)
            {
                float g = ch == 0 ? gain.X : ch == 1 ? gain.Y : gain.Z;
                lut[ch] = new byte[256];
                for (int i = 0; i < 256; i++) lut[ch][i] = LinearToSrgb(SrgbToLinear((byte)i) * g);
            }
            for (int i = 0; i < px.Length; i += 4) { px[i] = lut[0][px[i]]; px[i + 1] = lut[1][px[i + 1]]; px[i + 2] = lut[2][px[i + 2]]; }
            return TexWriter.WriteBc7(texBytes, px, tf.Width, tf.Height, srgb: true);
        }
        catch { return null; }
    }

    private static CostumeColorPreset? TryReadPreset(GameFileSystem vfs, int ch, int co, int color)
    {
        var path = CostumeColorPreset.PresetPath(ch, co, color);
        if (vfs.ReadFile(path) is not { } bytes) return null;
        try { return CostumeColorPreset.Read(bytes); }
        catch { return null; }
    }

    private static byte[]? FindChainBytes(GameFileSystem vfs, string meshPath, MeshData mesh)
    {
        var p = meshPath.Replace('\\', '/');
        int dot = p.IndexOf(".mesh", StringComparison.OrdinalIgnoreCase);
        if (dot <= 0) return null;
        string stem = p[..dot], dir = Path.GetDirectoryName(stem)!.Replace('\\', '/'), name = Path.GetFileName(stem);
        string up = Path.GetDirectoryName(dir)!.Replace('\\', '/');

        byte[]? bestBytes = null;
        int bestCov = -1;
        var boneNames = mesh.Bones.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);

        void Consider(string cand)
        {
            if (vfs.ReadFile(cand) is not { } cb) return;
            try
            {
                var c = ChainFile.Read(cb);
                int cov = c.Groups.Count(g => boneNames.Contains(g.TerminateNodeName));
                if (cov > bestCov) { bestCov = cov; bestBytes = cb; }
            }
            catch { }
        }

        Consider($"{dir}/{name}_chain.chain.52");
        Consider($"{up}/{name}_chain.chain.52");
        foreach (var cand in vfs.ListModFiles(dir, ".chain.52").Concat(vfs.ListModFiles(up, ".chain.52")))
            Consider(cand);

        return bestBytes;
    }

    /// <summary>Every bone a part's chain physics moves (each group's terminate bone and its node-count parents).</summary>
    public static HashSet<string> ChainBoneNames(GameFileSystem vfs, FusionSourcePart part)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (FindChainBytes(vfs, part.MeshPath, part.Mesh) is not { } bytes) return names;
        ChainFile chain;
        try { chain = ChainFile.Read(bytes); } catch { return names; }
        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < part.Mesh.Bones.Count; i++) byName.TryAdd(part.Mesh.Bones[i].Name, i);
        foreach (var g in chain.Groups)
        {
            if (!byName.TryGetValue(g.TerminateNodeName, out int b)) continue;
            for (int k = 0; k < g.Nodes.Count && b >= 0 && b < part.Mesh.Bones.Count; k++)
            {
                names.Add(part.Mesh.Bones[b].Name);
                b = part.Mesh.Bones[b].Parent;
            }
        }
        return names;
    }

    /// <summary>
    /// The rebuilt mesh no longer matches the slot's Havok cloth (made for the original mesh's vertices), so the cloth
    /// is switched off in the part's havok.user (the cloth file it names is shipped too, so the reference still
    /// resolves) and the pieces only the cloth moved follow the body next to them (see <see cref="HavokClothFix"/>).
    /// </summary>
    /// <summary>
    /// Pieces from Source B get their own entries in this costume's color presets (cmd_NNN), copied from Source B's preset of
    /// the same color number, so each color number colors them as Source B's costume does and "Color N only" can edit them.
    /// Without this only Source A's materials are in the presets, and B's pieces keep one baked color in every color number.
    /// Only when the export stays in this costume's slot (a slot-locked export keeps the target slot's own presets).
    /// </summary>
    private static void AddSourceBToPresets(GameFileSystem baseVfs, GameFileSystem sourceBVfs, int character, int costume, int exportSlot,
        FusionSourcePart sourceA, FusionSourcePart sourceB, int sourceBColor, List<FusionEntry> included,
        CostumeColorPreset? aPreset, CostumeColorPreset? bPreset, Dictionary<string, byte[]> memoryFiles)
    {
        if (exportSlot != costume || bPreset is null) return;
        int partType = CostumeColorPreset.PartTypeFor(sourceA.PartNumber);
        if (partType < 0) return;
        // The cluster Source B's preset colors each piece with (a render variant "_NonPDO" takes its base material's)
        string? ClusterOf(string name)
        {
            foreach (var n in new[] { name }.Concat(new[] { "_NonPDO", "_ALP", "_Alpha", "_PDO" }
                         .Where(sfx => name.EndsWith(sfx, StringComparison.OrdinalIgnoreCase) && name.Length > sfx.Length).Select(sfx => name[..^sfx.Length])))
                if (bPreset.Clusters.Any(c => c.Material.Equals(n, StringComparison.OrdinalIgnoreCase))) return n;
            return null;
        }
        var wanted = new List<(string Out, string Src)>();
        foreach (var e in included.Where(x => x.IsSecondary))
        {
            if (aPreset?.Clusters.Any(c => c.PartType == partType && c.Material.Equals(e.OutputName, StringComparison.OrdinalIgnoreCase)) == true) continue;
            if (ClusterOf(e.SourceName) is { } src) wanted.Add((e.OutputName, src));
        }
        if (wanted.Count == 0) return;
        byte[]? fallback = sourceBVfs.ReadFile(CostumeColorPreset.PresetPath(sourceB.Character, sourceB.Costume, sourceBColor))
                           ?? sourceBVfs.ReadFile(CostumeColorPreset.PresetPath(sourceB.Character, sourceB.Costume, 1));
        foreach (int n in CostumeColorPreset.Available(baseVfs, character, costume))
        {
            string path = CostumeColorPreset.PresetPath(character, costume, n);
            if (baseVfs.ReadFile(path) is not { } target) continue;
            var source = sourceBVfs.ReadFile(CostumeColorPreset.PresetPath(sourceB.Character, sourceB.Costume, n)) ?? fallback;
            if (source is null) continue;
            if (CostumeColorPreset.AddClusters(target, wanted.Select(w => new CostumeColorPreset.ClusterCopy(partType, w.Out, source, w.Src)).ToList()) is { } patched)
                memoryFiles[path] = patched;
        }
    }

    private static void DisableHavokCloth(GameFileSystem baseVfs, GameFileSystem sourceBVfs, int character, int costume,
        FusionSourcePart sourceA, FusionSourcePart sourceB, MeshData merged, Dictionary<string, byte[]> memoryFiles, List<string> warnings)
    {
        var clothNames = new HashSet<string>(StringComparer.Ordinal);
        bool any = false;
        foreach (var (vfs, p) in new[] { (baseVfs, sourceA), (sourceBVfs, sourceB) })
            if (FindHavokClothBytes(vfs, p.Character, p.Costume, p.PartNumber) is { } hb) { clothNames.UnionWith(HavokClothFix.Names(hb)); any = true; }

        int disabled = 0;
        var aUsers = HavokClothFix.UserPaths(character, costume, sourceA.PartNumber).ToList();
        var bUsers = HavokClothFix.UserPaths(sourceB.Character, sourceB.Costume, sourceB.PartNumber).ToList();
        for (int i = 0; i < aUsers.Count; i++)
        {
            byte[]? user = baseVfs.ReadFile(aUsers[i]);
            if (user is null && sourceB.Character == character && sourceBVfs.ReadFile(bUsers[i]) is { } bu)
                user = HavokClothFix.Retarget(bu, character, sourceB.Costume, costume);
            if (user is null) continue;
            any = true;
            if (HavokClothFix.Disabled(user) is not { } off) { warnings.Add("This part's Havok cloth file has an unknown layout and wasn't switched off; its cloth may look wrong in game."); continue; }
            memoryFiles[aUsers[i]] = off;
            disabled++;
            if (HavokClothFix.ClothPath(off) is { } cloth && !memoryFiles.ContainsKey(cloth) && baseVfs.ReadFile(cloth) is { } cb)
                memoryFiles[cloth] = cb;
        }
        if (!any) return;

        // Bones only the cloth moved: named by the cloth, not in the fighter's skeleton, not moved by chains or joint drivers
        var alive = HavokClothFix.FighterJoints(baseVfs, character);
        if (alive.Count == 0) return;   // without the skeleton every costume bone would look dead
        alive.UnionWith(ChainBoneNames(baseVfs, sourceA));
        alive.UnionWith(ChainBoneNames(sourceBVfs, sourceB));
        alive.UnionWith(HavokClothFix.DriverTargets(baseVfs, sourceA.MeshPath));
        alive.UnionWith(HavokClothFix.DriverTargets(sourceBVfs, sourceB.MeshPath));
        var dead = HavokClothFix.ClothParticles(merged, clothNames, alive);
        int moved = HavokClothFix.FollowNearest(merged, dead);
        if (Environment.GetEnvironmentVariable("SF6_HAVOKFIX_LOG") is not null)
            Console.WriteLine($"[havokfix] disabled {disabled} havok.user, {dead.Count} cloth-only bones, {moved} vertices re-skinned: {string.Join(",", dead.Order())}");
        if (disabled > 0)
            warnings.Add("Havok cloth is switched off for this part, because it only fits the original model. Pieces only the cloth moved now follow the body.");
    }

    private static byte[]? FindHavokClothBytes(GameFileSystem vfs, int ch, int co, int part)
    {
        string p1 = $"natives/stm/product/model/esf/esf{ch:000}/{co:000}/esf{ch:000}_{co:000}_{part:00}.havokcloth.1.x64";
        if (vfs.ReadFile(p1) is { } b1) return b1;
        string p2 = $"natives/stm/product/model/esf/esf{ch:000}/{co:000}/{part:00}/esf{ch:000}_{co:000}_{part:00}.havokcloth.1.x64";
        return vfs.ReadFile(p2);
    }

    private static string TargetChainPath(GameFileSystem baseVfs, string meshPath)
    {
        var p = meshPath.Replace('\\', '/');
        int dot = p.IndexOf(".mesh", StringComparison.OrdinalIgnoreCase);
        string stem = p[..dot], dir = Path.GetDirectoryName(stem)!.Replace('\\', '/'), name = Path.GetFileName(stem);
        string up = Path.GetDirectoryName(dir)!.Replace('\\', '/');
        string inDir = $"{dir}/{name}_chain.chain.52";
        string inUp = $"{up}/{name}_chain.chain.52";
        return baseVfs.Exists(inDir) ? inDir : inUp;
    }

    private static MdfRawMaterial CloneRawMaterial(MdfRawMaterial src, string newName) => new()
    {
        Name = newName,
        ShaderPath = src.ShaderPath,
        ShaderType = src.ShaderType,
        Flags = src.Flags,
        Textures = src.Textures.Select(t => new MdfRawTexture { Type = t.Type, Path = t.Path, Pad = t.Pad }).ToList(),
        Properties = src.Properties.Select(p => new MdfRawProperty { Name = p.Name, DataOffset = p.DataOffset, ParamCount = p.ParamCount, Gap = p.Gap }).ToList(),
        PropertyBuffer = (byte[])src.PropertyBuffer.Clone(),
        GpbfPairs = [.. src.GpbfPairs],
    };

    private static string MakeUnique(string baseName, HashSet<string> used, string suffix)
    {
        if (!used.Contains(baseName)) return baseName;
        string candidate = string.IsNullOrEmpty(suffix) ? baseName + "_2" : baseName + suffix;
        int n = 2;
        while (used.Contains(candidate))
            candidate = $"{baseName}{(string.IsNullOrEmpty(suffix) ? "" : suffix)}_{n++}";
        return candidate;
    }

    private static uint Fnv1a(string s)
    {
        uint h = 2166136261;
        foreach (char c in s) h = (h ^ c) * 16777619;
        return h;
    }
}
