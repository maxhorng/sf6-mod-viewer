using System.IO.Compression;
using System.Numerics;
using ImGuiNET;
using SF6Viewer.App.Editing;
using SF6Viewer.App.Rendering;
using SF6Viewer.App.Ui;
using SF6Viewer.Formats.Rsz;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App;

/// <summary>
/// Outfit Fusion (Stage 1) tab inside the Mod Editor window:
/// combine body / clothing submeshes from Source A (current costume / Mod 1) and Source B (vanilla costume or a 2nd mod),
/// apply seam-safe inflation and automatic anti-clipping push-out, preview live in 3D, then recolor / make transparent in Edit
/// and export in Mod.
/// </summary>
public sealed partial class ViewerApp
{
    private enum FusionSourceBKind { None, Vanilla, SecondMod }

    // Fusion state (bound to one character + costume + part)
    private int _fusionForKey = -1;            // character * 1000 + costume
    private int _fusionPartNumber = 1;         // 0 = 00 Head, 1 = 01 Body, 2 = 02 Hair
    private bool _fusionAddPieces;             // "add pieces": keep the whole costume, add only Source B's new pieces
    private FusionSourceBKind _fusionBKind = FusionSourceBKind.None;
    private string _fusionBLabel = "";
    private int _fusionBCostume = -1;          // costume number inside Source B (defaults to same costume)
    private int _fusionBCharacter = -1;        // fighter Source B's clothes come from (defaults to the current fighter)
    private Dictionary<string, BoneFit> _fusionBoneFits = new(StringComparer.OrdinalIgnoreCase);
    private string? _fusionFitBone;
    private bool _fusionMatchSkin = true;      // cross-fighter: Source B's skin takes this fighter's skin tone
    private bool _fusionFollowBody = true;     // cross-fighter: clothes on the skin take the new body's skin weights
    private int _fusionBColor = 1;             // color preset number to read Source B clothes' colors from
    private List<int> _fusionBColors = [];
    private FusionPhysicsMode _fusionPhysicsMode = FusionPhysicsMode.AutoFollowClothes;
    private string _fusionBImportRoot = "";
    private List<string> _fusionBOptions = [];
    private List<bool> _fusionBOn = [];
    private Task<string?>? _fusionBPick;

    private GameFileSystem? _fusionBVfs;
    private FusionSourcePart? _fusionPartA;
    private FusionSourcePart? _fusionPartB;
    private List<FusionEntry> _fusionEntries = [];
    private string? _fusionError;
    private string? _fusionInfo;
    private int _fusionLastPushed;
    private int? _fusionRequiredSlot;
    private string? _fusionSlotLockError;

    private GameFileSystem? _fusedVfs;
    private Dictionary<string, byte[]>? _fusionMemory;   // the fused files of _fusedVfs (the export adds erased meshes to them)
    private Task<FusionBuildResult>? _fusionBuildTask;
    private bool _fusionRebuildQueued;
    private string? _pendingTab;

    private bool HasActiveFusion => _fusedVfs is not null;
    private bool FusionBusy => _fusionBuildTask is { IsCompleted: false };
    private GameFileSystem? ActiveVfs => _fusedVfs ?? _vfs;

    private void ClearFusion(bool reload = true)
    {
        _fusionForKey = -1;
        _fusionBKind = FusionSourceBKind.None;
        _fusionBLabel = "";
        _fusionBCostume = -1;
        _fusionBCharacter = -1;
        _fusionBoneFits = new(StringComparer.OrdinalIgnoreCase);
        _fusionFitBone = null;
        _fusionBColor = 1;
        _fusionBColors = [];
        _fusionPhysicsMode = FusionPhysicsMode.AutoFollowClothes;
        _fusionBImportRoot = "";
        _fusionBOptions = [];
        _fusionBOn = [];
        _fusionPartA = null;
        _fusionPartB = null;
        _fusionEntries = [];
        _fusionError = null;
        _fusionInfo = null;
        _fusionLastPushed = 0;
        _fusionRequiredSlot = null;
        _fusionSlotLockError = null;
        _fusionRebuildQueued = false;

        _fusionBVfs?.Dispose();
        _fusionBVfs = null;
        _fusedVfs?.Dispose();
        _fusedVfs = null;
        _fusionMemory = null;

        if (reload && _vfs is not null && _source == Source.Costume)
            LoadCostume(_settings.LastCharacter, _settings.LastCostume, frame: false);
    }

    /// <summary>
    /// A fit setting: a slider over the usual range, and a box beside it to type any value up to the hard limits (past the
    /// slider's end). True when a change is finished (slider let go, or Enter / leaving the box).
    /// </summary>
    private static bool FitSlider(string id, ref float v, float sliderMin, float sliderMax, string format, float hardMin, float hardMax)
    {
        bool done = false;
        float boxW = 72f;
        ImGui.SetNextItemWidth(MathF.Max(40, ImGui.GetContentRegionAvail().X - boxW - ImGui.GetStyle().ItemSpacing.X));
        float s = Math.Clamp(v, sliderMin, sliderMax);
        // Past the slider's range: the slider shows its end, the box the real value
        if (ImGui.SliderFloat("##" + id, ref s, sliderMin, sliderMax, v < sliderMin || v > sliderMax ? "" : format)) v = s;
        if (ImGui.IsItemDeactivatedAfterEdit()) done = true;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        float typed = v;
        if (ImGui.InputFloat("##" + id + "in", ref typed, 0, 0, "%.1f")) v = Math.Clamp(typed, hardMin, hardMax);
        if (ImGui.IsItemDeactivatedAfterEdit()) done = true;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(Loc.F("Type any value from {0} to {1} mm (beyond the slider)", hardMin, hardMax));
        return done;
    }

    private void PollFusion()
    {
        if (_fusionBPick is { IsCompleted: true } pick)
        {
            _fusionBPick = null;
            if (pick.IsCompletedSuccessfully && pick.Result is { } path)
                LoadFusionSecondMod(path);
        }

        if (_fusionBuildTask is { IsCompleted: true } task)
        {
            _fusionBuildTask = null;
            if (task.IsCompletedSuccessfully)
            {
                var res = task.Result;
                if (res.Ok && _vfs is not null)
                {
                    _fusedVfs?.Dispose();
                    _fusedVfs = _vfs.CreateMemoryView(res.MemoryFiles);
                    _fusionMemory = res.MemoryFiles;
                    _fusionRequiredSlot = res.RequiredExportSlot;
                    _fusionSlotLockError = res.SlotLockError;
                    _fusionLastPushed = res.TotalPushedVertices;
                    _fusionError = (res.SlotLockError is { } sle ? Loc.T(sle) : null) ?? (res.Warnings.Count > 0 ? string.Join(" ", res.Warnings.Select(Loc.T)) : null);
                    int kept = _fusionEntries.Count(e => e.Included);
                    string physNote = res.UsedSecondaryPhysics ? " " + Loc.T("(Source B physics)") : "";
                    _fusionInfo = (res.TotalPushedVertices > 0
                        ? Loc.F("Fusion active: {0} materials, {1} clipping vertices pushed out", kept, res.TotalPushedVertices.ToString("N0"))
                        : Loc.F("Fusion active: {0} materials", kept)) + physNote;
                    // Each rebuild changes the fused files, so the costume's fingerprint (where its edits are kept) changes
                    // too: the edits made on the previous build come along, or opacity and colors would reset every time
                    LoadCostume(_settings.LastCharacter, _settings.LastCostume, frame: false, carryEditsFrom: _activeModId);
                }
                else
                {
                    _fusionError = res.Warnings.Count > 0 ? string.Join(" ", res.Warnings.Select(Loc.T)) : Loc.T("Fusion build failed");
                }
            }
            else
            {
                _fusionError = task.Exception?.GetBaseException().Message ?? Loc.T("Fusion build failed");
            }

            if (_fusionRebuildQueued)
            {
                _fusionRebuildQueued = false;
                TriggerFusionRebuild();
            }
        }
    }

    private void LoadFusionVanilla(int? sourceCostume = null, int? sourceCharacter = null)
    {
        if (_vfs is null || _source != Source.Costume) return;
        int ch = _settings.LastCharacter, co = _settings.LastCostume;
        int bCo = sourceCostume ?? co;
        int bCh = sourceCharacter ?? (_fusionBCharacter >= 0 ? _fusionBCharacter : ch);
        if (bCh != _fusionBCharacter) { _fusionBoneFits = new(StringComparer.OrdinalIgnoreCase); _fusionFitBone = null; }
        _fusionBCharacter = bCh;

        _fusionBVfs?.Dispose();
        _fusionBVfs = _vfs.CreateVanillaView();
        _fusionBKind = FusionSourceBKind.Vanilla;
        _fusionBCostume = bCo;
        _fusionBOptions = [];
        _fusionBOn = [];
        _fusionBLabel = FusionVanillaLabel(bCh, bCo);
        PrepareFusionParts(ch, co, bCo);
    }

    private void LoadFusionSecondMod(string path)
    {
        if (_vfs is null || _source != Source.Costume) return;
        try
        {
            string root = path;
            if (File.Exists(path))
            {
                if (!ModArchive.IsArchive(path))
                {
                    _fusionError = Loc.T("Only .zip, .rar or .7z mods (or an unpacked folder) can be imported");
                    return;
                }
                root = Path.Combine(AppContext.BaseDirectory, "imported_fusion", SafeName(Path.GetFileNameWithoutExtension(path)));
                if (Directory.Exists(root)) Directory.Delete(root, true);
                ModArchive.Extract(path, root);
            }
            var options = Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).Prepend(root)
                .Where(d => !Path.GetFileName(d).Equals("natives", StringComparison.OrdinalIgnoreCase)
                            && (Directory.Exists(Path.Combine(d, "natives")) || Directory.EnumerateFiles(d, "*.pak").Any()))
                .ToList();
            if (options.Count == 0)
            {
                _fusionError = Loc.T("No natives folder or .pak file in this mod");
                return;
            }
            _fusionBImportRoot = root;
            _fusionBOptions = options;
            _fusionBOn = options.Select((o, i) => i == 0 || Path.GetFileName(o).StartsWith('!')).ToList();
            _fusionBKind = FusionSourceBKind.SecondMod;
            _fusionBLabel = Path.GetFileName(path.TrimEnd('\\', '/'));
            ApplyFusionSecondModOptions();
        }
        catch (Exception ex)
        {
            _fusionError = Loc.F("Import failed: {0}", ex.Message);
        }
    }

    private void ApplyFusionSecondModOptions()
    {
        if (_vfs is null || _source != Source.Costume || _fusionBOptions.Count == 0) return;
        int ch = _settings.LastCharacter, co = _settings.LastCostume;
        var dirs = _fusionBOptions.Where((_, i) => _fusionBOn[i]).ToList();

        _fusionBVfs?.Dispose();
        // An add-on (a beard, pubic hair) often ships only its mesh and needs the outfit mod it was made for: in "add
        // pieces" mode the mod goes over the game as installed, like Fluffy stacks it
        _fusionBVfs = _vfs.CreateOverlayView(dirs, vanillaBase: !_fusionAddPieces);

        // Auto-detect which fighter and costume slot the 2nd mod edits: this fighter first, else the fighter it has the
        // most files for (clothes from another fighter); fallback to the current costume
        var found = dirs.SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
            .Select(f => EsfFolder().Match(f.Replace('\\', '/')))
            .Where(m => m.Success)
            .Select(m => (Ch: int.Parse(m.Groups[1].Value), Co: int.Parse(m.Groups[2].Value)))
            .ToList();
        int bCh = found.Any(f => f.Ch == ch) ? ch
                : found.GroupBy(f => f.Ch).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault(ch);
        int detectedCo = found.Where(f => f.Ch == bCh)
            .GroupBy(f => f.Co)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefault(co);
        if (bCh != _fusionBCharacter) { _fusionBoneFits = new(StringComparer.OrdinalIgnoreCase); _fusionFitBone = null; }
        _fusionBCharacter = bCh;
        _fusionBCostume = detectedCo;
        if (_fusionAddPieces)
        {
            // The part the mod's meshes are for (a beard is on the head, pubic hair on the body)
            var meshParts = dirs.SelectMany(d => Directory.EnumerateFiles(d, "*.mesh.*", SearchOption.AllDirectories))
                .Select(f => EsfPartFolder().Match(f.Replace('\\', '/')))
                .Where(m => m.Success && int.Parse(m.Groups[1].Value) <= 2)
                .GroupBy(m => int.Parse(m.Groups[1].Value)).OrderByDescending(g => g.Count()).Select(g => g.Key).ToList();
            if (meshParts.Count == 0)
            {
                _fusionError = Loc.T("This mod has no mesh pieces, only textures. Import it in the Mod tab instead: it goes over the current costume as it is.");
                _fusionEntries = [];
                return;
            }
            if (!meshParts.Contains(_fusionPartNumber)) _fusionPartNumber = meshParts[0];
        }
        PrepareFusionParts(ch, co, detectedCo);
    }

    private void PrepareFusionParts(int ch, int co, int bCo)
    {
        if (_vfs is null || _fusionBVfs is null) return;
        _fusionError = null;
        _fusionInfo = null;
        _fusionForKey = ch * 1000 + co;

        _fusionPartA = OutfitFusion.LoadPart(_vfs, ch, co, _fusionPartNumber, out var errA);
        if (_fusionPartA is null)
        {
            _fusionError = Loc.F("Could not load current costume part: {0}", errA ?? "");
            _fusionEntries = [];
            return;
        }

        int bCh = _fusionBCharacter >= 0 ? _fusionBCharacter : ch;
        _fusionPartB = OutfitFusion.LoadPart(_fusionBVfs, bCh, bCo, _fusionPartNumber, out var errB);
        if (_fusionPartB is null)
        {
            if (_fusionBKind == FusionSourceBKind.Vanilla)
            {
                _fusionError = Loc.T("Vanilla mesh not found in game .pak (Fluffy disables the .pak entry while a loose mod is installed). Turn that outfit mod off in Fluffy and import Mod 1 here in the Mod tab instead, so both Mod 1 and Vanilla are available together.");
            }
            else
            {
                _fusionError = Loc.F("Source B does not contain this fighter's part {0:00} (costume {1}): {2}", _fusionPartNumber, bCo, errB ?? "")
                    + (bCh != ch ? $" ({Loc.Fighter(bCh)})" : "");
            }
            _fusionEntries = [];
            return;
        }

        _fusionBColors = CostumeColorPreset.Available(_fusionBVfs, bCh, bCo).Where(c => c > 0).ToList();
        if (_fusionBColors.Count > 0 && !_fusionBColors.Contains(_fusionBColor))
            _fusionBColor = _fusionBColors.Contains(_settings.LastColor) ? _settings.LastColor
                          : _fusionBColors.Contains(1) ? 1 : _fusionBColors[0];

        _fusionEntries = OutfitFusion.CreateDefaultEntries(_fusionPartA, _fusionPartB);
        if (_fusionAddPieces && _fusionBKind == FusionSourceBKind.SecondMod)
        {
            OutfitFusion.ApplyPresetAddPieces(_fusionEntries);
            if (!_fusionEntries.Any(e => e.IsNewPiece))
                _fusionError = Loc.T("No new pieces found in this mod for this part: tick the ones you want under Source B below.");
        }
        TriggerFusionRebuild();
    }

    private void TriggerFusionRebuild()
    {
        if (_vfs is null || _fusionBVfs is null || _fusionPartA is null || _fusionPartB is null || _fusionEntries.Count == 0) return;
        if (FusionBusy) { _fusionRebuildQueued = true; return; }

        var baseVfs = _vfs;
        var srcBVfs = _fusionBVfs;
        int ch = _settings.LastCharacter, co = _settings.LastCostume;
        var partA = _fusionPartA;
        var partB = _fusionPartB;
        var entries = _fusionEntries;
        int bColor = _fusionBColor;
        var physMode = _fusionPhysicsMode;
        bool followBody = _fusionFollowBody;
        bool matchSkin = _fusionMatchSkin;
        var fits = _fusionBoneFits.Where(kv => !kv.Value.IsDefault)
            .ToDictionary(kv => kv.Key, kv => new BoneFit { OffsetMm = kv.Value.OffsetMm, Scale = kv.Value.Scale }, StringComparer.OrdinalIgnoreCase);

        _fusionBuildTask = Task.Run(() => OutfitFusion.Build(baseVfs, srcBVfs, ch, co, partA, partB, entries, bColor, physMode, fits, followBody, matchSkin));
    }

    private string FusionVanillaLabel(int bCh, int bCo) => bCh == _settings.LastCharacter
        ? Loc.F("Vanilla (Costume {0})", bCo)
        : $"{Loc.Fighter(bCh)} - " + Loc.F("Vanilla (Costume {0})", bCo);

    private bool FusionCrossFighter => _fusionBCharacter >= 0 && _fusionBCharacter != _settings.LastCharacter;

    /// <summary>Clothes from another fighter: per-bone offset and thickness on top of the automatic skeleton fit.</summary>
    private void DrawFusionBoneFit()
    {
        if (_fusionPartA is null || _fusionPartB is null) return;
        if (!FusionCrossFighter)
        {
            ImGui.Spacing();
            if (ImGui.Checkbox(Loc.T("Follow the body's skin weights") + "##fitfollow1", ref _fusionFollowBody))
                TriggerFusionRebuild();
            Theme.HelpTip(Loc.T("Clothes lying on the skin bend with this fighter's own body (its buttock, chest and shoulder helper bones) instead of the other fighter's weights. Skirts, ribbons and other physics parts keep their own bones."));
            return;
        }
        ImGui.SeparatorText(Loc.T("Fit to this fighter's skeleton"));
        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(Theme.TextDim, Loc.F("The clothes were moved from {0}'s skeleton onto {1}'s: every bone both fighters share takes {1}'s position, and the clothes stay bound to the same bones. Fine-tune a bone below: the clothes on it (and any skirt or ribbon bones under it) move or get thicker.",
            Loc.Fighter(_fusionBCharacter), Loc.Fighter(_settings.LastCharacter)));
        ImGui.PopTextWrapPos();

        if (ImGui.Checkbox(Loc.T("Follow the body's skin weights") + "##fitfollow", ref _fusionFollowBody))
            TriggerFusionRebuild();
        Theme.HelpTip(Loc.T("Clothes lying on the skin bend with this fighter's own body (its buttock, chest and shoulder helper bones) instead of the other fighter's weights. Skirts, ribbons and other physics parts keep their own bones."));
        if (ImGui.Checkbox(Loc.F("Skin tone like {0}'s", Loc.Fighter(_settings.LastCharacter)) + "##fitskin", ref _fusionMatchSkin))
            TriggerFusionRebuild();
        Theme.HelpTip(Loc.T("When Source B's body (its skin) is used, its skin color maps are shifted to this fighter's skin tone, so the body matches the head. The export uses the shifted maps, so it looks the same in game."));

        var subs = new List<int>();
        var infoB = _fusionPartB.Materials.ToDictionary(m => m.MaterialIndex);
        foreach (var e in _fusionEntries.Where(x => x.IsSecondary && x.Included))
            if (infoB.TryGetValue(e.MaterialIndex, out var mi)) subs.AddRange(mi.SubMeshIndices);
        var bones = FusionRetarget.WeightedBones(_fusionPartB.Mesh, subs, _fusionPartA.Mesh);
        if (bones.Count == 0) { ImGui.TextDisabled(Loc.T("No Source B clothes are selected.")); return; }
        if (_fusionFitBone is null || !bones.Any(b => b.Name.Equals(_fusionFitBone, StringComparison.OrdinalIgnoreCase)))
            _fusionFitBone = bones[0].Name;

        string BoneLabel((string Name, int Vertices, bool Shared) b) =>
            $"{b.Name}{BoneHint(b.Name)}  ({b.Vertices:N0}){(b.Shared ? "" : " " + Loc.T("[follows parent]"))}{(_fusionBoneFits.TryGetValue(b.Name, out var f) && !f.IsDefault ? " *" : "")}";
        // What a few helper bones shape: the chest's size is the Lung bones, not Chest (the whole upper body)
        static string BoneHint(string name) =>
            name.Contains("Lung", StringComparison.OrdinalIgnoreCase) ? " - " + Loc.T("chest / bust size")
            : name.EndsWith("Chest", StringComparison.OrdinalIgnoreCase) ? " - " + Loc.T("whole upper body")
            : "";

        Theme.Row(Loc.T("Bone"), 96);
        ImGui.SetNextItemWidth(-1);
        var cur = bones.First(b => b.Name.Equals(_fusionFitBone, StringComparison.OrdinalIgnoreCase));
        if (ImGui.BeginCombo("##fitbone", BoneLabel(cur)))
        {
            foreach (var b in bones)
                if (ImGui.Selectable(BoneLabel(b), b.Name.Equals(_fusionFitBone, StringComparison.OrdinalIgnoreCase)))
                    _fusionFitBone = b.Name;
            ImGui.EndCombo();
        }
        Theme.HelpTip(Loc.T("Bones the selected clothes are skinned to, most vertices first. * = adjusted. For the chest's size use the Lung bones; Chest moves the whole upper body."));

        if (!_fusionBoneFits.TryGetValue(_fusionFitBone, out var fit))
            _fusionBoneFits[_fusionFitBone] = fit = new BoneFit();
        bool changed = false;
        var off = fit.OffsetMm;
        Theme.Row(Loc.T("Offset XYZ"), 96); ImGui.SetNextItemWidth(-1);
        if (ImGui.DragFloat3("##fitoff", ref off, 0.5f, -150f, 150f, "%.1f mm")) fit.OffsetMm = off;
        if (ImGui.IsItemDeactivatedAfterEdit()) changed = true;
        float sc = fit.Scale * 100f;
        Theme.Row(Loc.T("Thickness"), 96); ImGui.SetNextItemWidth(-1);
        if (ImGui.SliderFloat("##fitsc", ref sc, 50f, 200f, "%.0f %%")) fit.Scale = sc / 100f;
        if (ImGui.IsItemDeactivatedAfterEdit()) changed = true;
        Theme.HelpTip(Loc.T("Scales the clothes around this bone, for a thinner or bulkier fighter."));

        float w = ImGui.GetContentRegionAvail().X * 0.5f - 4;
        if (ImGui.Button(Loc.T("Reset this bone") + "##fitrst", new Vector2(w, 0))) { fit.OffsetMm = Vector3.Zero; fit.Scale = 1f; changed = true; }
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("Reset all bones") + "##fitrsta", new Vector2(-1, 0))) { _fusionBoneFits.Clear(); changed = true; }
        if (changed) TriggerFusionRebuild();
    }

    private void DrawFusionTab()
    {
        if (_vfs is null) { ImGui.TextDisabled(Loc.T("Open the game folder first (Tools tab)")); return; }
        if (_source != Source.Costume) { ImGui.TextDisabled(Loc.T("Load a costume first (Character tab)")); return; }
        PollFusion();

        int ch = _settings.LastCharacter, co = _settings.LastCostume;
        int curKey = ch * 1000 + co;
        if (_fusionForKey >= 0 && _fusionForKey != curKey) ClearFusion(reload: false);

        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(Theme.TextDim, Loc.T("Combine body and clothing from two sources (for example: Mod 1 body + Vanilla clothes). Then adjust transparency or colors in the Edit tab and export in the Mod tab."));
        ImGui.PopTextWrapPos();

        // Part selector (01 Body / 02 Hair)
        ImGui.SeparatorText(Loc.T("Target part"));
        ImGui.BeginDisabled(Exporting || FusionBusy);
        int[] partNumbers = [1, 2, 0];
        int partIdx = Math.Max(0, Array.IndexOf(partNumbers, _fusionPartNumber));
        string[] partLabels = [Loc.T("01 Body & Clothes"), Loc.T("02 Hair"), Loc.T("00 Head / Face (beards)")];
        ImGui.SetNextItemWidth(-1);
        if (ImGui.Combo("##fuspart", ref partIdx, partLabels, partLabels.Length))
        {
            int nextPart = partNumbers[partIdx];
            if (nextPart != _fusionPartNumber)
            {
                _fusionPartNumber = nextPart;
                if (_fusionBKind != FusionSourceBKind.None)
                    PrepareFusionParts(ch, co, _fusionBCostume >= 0 ? _fusionBCostume : co);
            }
        }
        ImGui.EndDisabled();

        // Step 1: Pick Source B
        ImGui.SeparatorText(Loc.T("1. Choose second source (Source B)"));
        ImGui.TextColored(Theme.TextDim, Loc.F("Source A (current): {0} C{1}{2}",
            Loc.Fighter(ch), co, _importName is not null ? $" ({_importName})" : ""));

        ImGui.BeginDisabled(Exporting || FusionBusy || _fusionBPick is not null);
        if (Theme.PrimaryButton(Loc.T("Load Vanilla costume") + "##fusvan", new Vector2(-1, 32)))
        { _fusionAddPieces = false; LoadFusionVanilla(co); }
        Theme.HelpTip(Loc.T("Loads the game's original unmodded clothes from official .pak files so you can layer them over your Mod 1 body."));

        float half = ImGui.GetContentRegionAvail().X * 0.5f - 4;
        if (ImGui.Button(Loc.T("Import 2nd mod (.zip / .rar)...") + "##fuszip", new Vector2(half, 0)))
        { _fusionAddPieces = false; _fusionBPick = Dialogs.PickFile(Loc.T("Import second mod"), ModArchive.Filter); }
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("Import 2nd folder...") + "##fusdir", new Vector2(-1, 0)))
        { _fusionAddPieces = false; _fusionBPick = Dialogs.PickFolder(Loc.T("Import second mod"), null); }
        DrawAddPiecesButtons("fus");
        ImGui.EndDisabled();

        if (_fusionBKind != FusionSourceBKind.None)
        {
            ImGui.TextColored(Theme.Mod, Loc.F("Source B: {0}", _fusionBLabel));

            int bCh = _fusionBCharacter >= 0 ? _fusionBCharacter : ch;
            // Clothes from another fighter (vanilla Source B; a 2nd mod's fighter is detected from its files)
            if (_fusionBKind == FusionSourceBKind.Vanilla)
            {
                Theme.Row(Loc.T("Source B fighter"), 96);
                ImGui.SetNextItemWidth(-1);
                ImGui.BeginDisabled(Exporting || FusionBusy);
                if (ImGui.BeginCombo("##fusbch", Loc.Fighter(bCh)))
                {
                    foreach (var (c, list) in _catalog.OrderBy(kv => Loc.Fighter(kv.Key)))
                    {
                        if (list.Count == 0) continue;
                        if (ImGui.Selectable(Loc.Fighter(c) + (c == ch ? " " + Loc.T("(current)") : ""), c == bCh) && c != bCh)
                            LoadFusionVanilla(list.Contains(_fusionBCostume) ? _fusionBCostume : list[0], c);
                    }
                    ImGui.EndCombo();
                }
                ImGui.EndDisabled();
                Theme.HelpTip(Loc.T("Take the clothes from another fighter. They are moved onto this fighter's skeleton automatically; fine-tune the fit below."));
            }
            else if (bCh != ch)
                ImGui.TextColored(Theme.TextDim, Loc.F("Source B fighter: {0}", Loc.Fighter(bCh)));

            // Allow choosing another costume slot of Source B's fighter when Source B is loaded
            if (_catalog.TryGetValue(bCh, out var costumes) && costumes.Count > 1)
            {
                Theme.Row(Loc.T("Source B slot"), 96);
                ImGui.SetNextItemWidth(-1);
                ImGui.BeginDisabled(Exporting || FusionBusy);
                if (ImGui.BeginCombo("##fusbslot", Loc.F("Costume {0}", _fusionBCostume)))
                {
                    foreach (int c in costumes)
                    {
                        if (ImGui.Selectable(Loc.F("Costume {0}", c), c == _fusionBCostume))
                        {
                            _fusionBCostume = c;
                            if (_fusionBKind == FusionSourceBKind.Vanilla)
                                _fusionBLabel = FusionVanillaLabel(bCh, c);
                            PrepareFusionParts(ch, co, c);
                        }
                    }
                    ImGui.EndCombo();
                }
                ImGui.EndDisabled();
            }

            if (_fusionBColors.Count > 0)
            {
                Theme.Row(Loc.T("Source B color"), 96);
                ImGui.SetNextItemWidth(-1);
                ImGui.BeginDisabled(Exporting || FusionBusy);
                if (ImGui.BeginCombo("##fusbcol", Loc.F("Color {0}", _fusionBColor)))
                {
                    foreach (int c in _fusionBColors)
                    {
                        if (ImGui.Selectable(Loc.F("Color {0}", c), c == _fusionBColor))
                        {
                            _fusionBColor = c;
                            TriggerFusionRebuild();
                        }
                    }
                    ImGui.EndCombo();
                }
                ImGui.EndDisabled();
                Theme.HelpTip(Loc.T("Copies this color number's palette from Source B onto the fused clothes so they keep their real colors instead of turning gray."));
            }

            string[] physLabels = [Loc.T("Auto (follow clothes)"), Loc.T("Use Source B physics"), Loc.T("Keep Source A physics")];
            int pm = (int)_fusionPhysicsMode;
            Theme.Row(Loc.T("Cloth physics"), 96);
            ImGui.SetNextItemWidth(-1);
            ImGui.BeginDisabled(Exporting || FusionBusy);
            if (ImGui.Combo("##fusphys", ref pm, physLabels, physLabels.Length))
            {
                _fusionPhysicsMode = (FusionPhysicsMode)pm;
                TriggerFusionRebuild();
            }
            ImGui.EndDisabled();
            Theme.HelpTip(Loc.T("Copies Source B's .chain.52 physics file so ribbons, tassels, and skirts from Source B flow naturally instead of sticking straight out."));

            if (_fusionBKind == FusionSourceBKind.SecondMod && _fusionBOptions.Count > 1)
            {
                ImGui.TextDisabled(Loc.T("Source B options:"));
                ImGui.BeginDisabled(Exporting || FusionBusy);
                for (int i = 0; i < _fusionBOptions.Count; i++)
                {
                    var rel = Path.GetRelativePath(_fusionBImportRoot, _fusionBOptions[i]);
                    bool on = _fusionBOn[i];
                    if (ImGui.Checkbox($"{(rel == "." ? Loc.T("(main)") : rel)}##fusopt{i}", ref on))
                    {
                        _fusionBOn[i] = on;
                        ApplyFusionSecondModOptions();
                    }
                }
                ImGui.EndDisabled();
            }

            ImGui.BeginDisabled(Exporting || FusionBusy);
            if (ImGui.Button(Loc.T("Clear fusion") + "##fusclear", new Vector2(-1, 0)))
                ClearFusion(reload: true);
            ImGui.EndDisabled();
        }

        if (FusionBusy)
            ImGui.TextColored(Theme.Accent, Loc.T("Building fused mesh & anti-clipping..."));
        else if (_fusionInfo is not null)
            ImGui.TextColored(Theme.Mod, _fusionInfo);

        if (_fusionError is not null)
        {
            ImGui.PushTextWrapPos(0);
            ImGui.TextColored(Theme.Warn, _fusionError);
            ImGui.PopTextWrapPos();
        }

        if (_fusionEntries.Count == 0) return;

        // Step 2: Quick presets & one-click anti-clipping
        ImGui.SeparatorText(Loc.T("2. Quick presets & anti-clipping"));
        ImGui.BeginDisabled(Exporting || FusionBusy);
        if (ImGui.Button(Loc.T("Current body + Source B clothes") + "##fuspre1", new Vector2(-1, 0)))
        {
            OutfitFusion.ApplyPresetBaseBodySecondaryClothes(_fusionEntries, _fusionPartNumber);
            TriggerFusionRebuild();
        }
        if (ImGui.Button(Loc.T("Source B body + Current clothes") + "##fuspre2", new Vector2(-1, 0)))
        {
            OutfitFusion.ApplyPresetSecondaryBodyBaseClothes(_fusionEntries, _fusionPartNumber);
            TriggerFusionRebuild();
        }
        if (ImGui.Button(Loc.T("Current costume + only Source B's new pieces") + "##fuspre3", new Vector2(-1, 0)))
        {
            OutfitFusion.ApplyPresetAddPieces(_fusionEntries);
            TriggerFusionRebuild();
        }
        Theme.HelpTip(Loc.T("Keeps everything of the current costume and adds only what Source B has new: a beard, pubic hair, an accessory..."));
        if (ImGui.Button(Loc.T("Auto anti-clipping on all clothes") + "##fusacall", new Vector2(-1, 0)))
        {
            foreach (var e in _fusionEntries.Where(x => x.Included && !x.IsBodyCollider))
                e.Deform.AutoAntiClip = true;
            TriggerFusionRebuild();
        }
        Theme.HelpTip(Loc.T("Automatically detects clothing vertices poking inside the body surface and smoothly pushes them outward."));
        ImGui.EndDisabled();

        // Step 3: Per-material checkboxes & anti-clipping sliders
        ImGui.SeparatorText(Loc.T("3. Pick materials & fit adjustments"));
        ImGui.TextDisabled(Loc.T("Hover an included material to highlight it in blue. Expand a cloth material to adjust fit."));

        ImGui.BeginDisabled(Exporting || FusionBusy);
        DrawFusionSourceSection(Loc.T("Source A (Current)"), isSecondary: false);
        ImGui.Spacing();
        DrawFusionSourceSection(Loc.F("Source B ({0})", _fusionBLabel), isSecondary: true);
        DrawFusionBoneFit();
        ImGui.EndDisabled();

        // Quick navigation buttons
        ImGui.Spacing();
        ImGui.Separator();
        float navW = ImGui.GetContentRegionAvail().X * 0.5f - 4;
        if (ImGui.Button(Loc.T("Edit transparency / color ->") + "##fusgoedit", new Vector2(navW, 30)))
            _pendingTab = "recolor";
        ImGui.SameLine();
        if (Theme.PrimaryButton(Loc.T("Go to Export ->") + "##fusgoexp", new Vector2(-1, 30)))
            _pendingTab = "mod";
    }

    /// <summary>
    /// "Add pieces": a mod as Source B, the whole current costume kept and only the mod's new pieces (a beard, pubic
    /// hair...) ticked. From the Mod tab it opens the Fusion tab.
    /// </summary>
    private void DrawAddPiecesButtons(string id)
    {
        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(Theme.TextDim, Loc.T("Add only some pieces of another mod to this costume (a beard, pubic hair...):"));
        ImGui.PopTextWrapPos();
        float half = ImGui.GetContentRegionAvail().X * 0.5f - 4;
        bool zip = ImGui.Button(Loc.T("Add pieces (.zip / .rar)...") + $"##{id}apz", new Vector2(half, 0));
        ImGui.SameLine();
        bool dir = ImGui.Button(Loc.T("Add pieces (folder)...") + $"##{id}apd", new Vector2(-1, 0));
        if (!zip && !dir) return;
        _fusionAddPieces = true;
        _fusionBPick = zip ? Dialogs.PickFile(Loc.T("Add pieces from a mod"), ModArchive.Filter) : Dialogs.PickFolder(Loc.T("Add pieces from a mod"), null);
        if (id == "mod") _pendingTab = "fusion";
    }

    private void DrawFusionSourceSection(string heading, bool isSecondary)
    {
        ImGui.TextColored(Theme.Accent, heading);
        string partLabel = _fusionPartNumber switch { 2 => "02 Hair", 0 => "00 Head", _ => "01 Body" };

        for (int i = 0; i < _fusionEntries.Count; i++)
        {
            var e = _fusionEntries[i];
            if (e.IsSecondary != isSecondary) continue;

            ImGui.PushID(i);
            bool inc = e.Included;
            if (ImGui.Checkbox("##inc", ref inc))
            {
                e.Included = inc;
                OutfitFusion.AssignOutputNames(_fusionEntries);
                TriggerFusionRebuild();
            }
            ImGui.SameLine();

            string tag = e.IsNewPiece ? Loc.T("[New]")
                       : e.IsBodyCollider ? Loc.T("[Body]")
                       : e.IsHair ? Loc.T("[Hair]")
                       : e.Deform.HasAnyEffect ? Loc.T("[Adjusted]") : "";
            string label = $"{e.SourceName} ({e.TriangleCount:N0}) {tag}";
            if (e.Included)
            {
                bool open = ImGui.TreeNodeEx($"{label}##node", ImGuiTreeNodeFlags.SpanAvailWidth);
                if (ImGui.IsItemHovered() && HasActiveFusion)
                    _model.Highlight = MaterialEditStore.MaterialKey(partLabel, e.OutputName);

                if (open)
                {
                    if (e.OutputName != e.SourceName)
                        ImGui.TextDisabled(Loc.F("Merged material name: {0}", e.OutputName));

                    bool col = e.IsBodyCollider;
                    if (ImGui.Checkbox(Loc.T("Use as body collider (for anti-clipping)") + "##col", ref col))
                    {
                        e.IsBodyCollider = col;
                        if (col) e.Deform.AutoAntiClip = false;
                        TriggerFusionRebuild();
                    }

                    if (!e.IsBodyCollider)
                    {
                        bool ac = e.Deform.AutoAntiClip;
                        if (ImGui.Checkbox(Loc.T("Auto anti-clipping push-out") + "##ac", ref ac))
                        {
                            e.Deform.AutoAntiClip = ac;
                            TriggerFusionRebuild();
                        }
                        if (e.Deform.AutoAntiClip && e.LastPushedVertices > 0)
                        {
                            ImGui.SameLine();
                            ImGui.TextColored(Theme.Mod, Loc.F("({0} verts pushed)", e.LastPushedVertices.ToString("N0")));
                        }

                        bool changed = false;
                        float inf = e.Deform.InflateMm;
                        Theme.Row(Loc.T("Inflate (mm)"), 96); ImGui.SetNextItemWidth(-1);
                        if (FitSlider("inf", ref inf, -10f, 25f, "%.1f mm", -100f, 200f)) changed = true;
                        e.Deform.InflateMm = inf;

                        if (e.Deform.AutoAntiClip)
                        {
                            float clr = e.Deform.ClearanceMm;
                            Theme.Row(Loc.T("Clearance (mm)"), 96); ImGui.SetNextItemWidth(-1);
                            if (FitSlider("clr", ref clr, 0f, 15f, "%.1f mm", 0f, 200f)) changed = true;
                            e.Deform.ClearanceMm = clr;

                            float dep = e.Deform.MaxDepthMm;
                            Theme.Row(Loc.T("Search depth"), 96); ImGui.SetNextItemWidth(-1);
                            if (FitSlider("dep", ref dep, 10f, 120f, "%.0f mm", 5f, 500f)) changed = true;
                            e.Deform.MaxDepthMm = dep;

                            int sm = e.Deform.SmoothPasses;
                            Theme.Row(Loc.T("Smooth passes"), 96); ImGui.SetNextItemWidth(-1);
                            if (ImGui.SliderInt("##sm", ref sm, 0, 10)) e.Deform.SmoothPasses = sm;
                            if (ImGui.IsItemDeactivatedAfterEdit()) changed = true;
                        }

                        var off = e.Deform.OffsetMm;
                        Theme.Row(Loc.T("Offset XYZ"), 96); ImGui.SetNextItemWidth(-1);
                        if (ImGui.DragFloat3("##off", ref off, 0.2f, -50f, 50f, "%.1f mm")) e.Deform.OffsetMm = off;
                        if (ImGui.IsItemDeactivatedAfterEdit()) changed = true;

                        if (e.Deform.HasAnyEffect)
                        {
                            if (ImGui.SmallButton(Loc.T("Reset fit") + "##rst"))
                            {
                                e.Deform.InflateMm = 0;
                                e.Deform.OffsetMm = Vector3.Zero;
                                e.Deform.AutoAntiClip = false;
                                e.Deform.ClearanceMm = 3.0f;
                                e.Deform.MaxDepthMm = 55.0f;
                                e.Deform.SmoothPasses = 4;
                                changed = true;
                            }
                        }

                        if (changed) TriggerFusionRebuild();
                    }

                    ImGui.TreePop();
                }
            }
            else
            {
                ImGui.TextDisabled(label);
            }
            ImGui.PopID();
        }
    }
}
