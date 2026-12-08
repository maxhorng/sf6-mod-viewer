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
    private int _fusionPartNumber = 1;         // 1 = 01 Body, 2 = 02 Hair
    private FusionSourceBKind _fusionBKind = FusionSourceBKind.None;
    private string _fusionBLabel = "";
    private int _fusionBCostume = -1;          // costume number inside Source B (defaults to same costume)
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

        if (reload && _vfs is not null && _source == Source.Costume)
            LoadCostume(_settings.LastCharacter, _settings.LastCostume, frame: false);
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
                    _fusionRequiredSlot = res.RequiredExportSlot;
                    _fusionSlotLockError = res.SlotLockError;
                    _fusionLastPushed = res.TotalPushedVertices;
                    _fusionError = res.SlotLockError ?? (res.Warnings.Count > 0 ? string.Join(" ", res.Warnings) : null);
                    int kept = _fusionEntries.Count(e => e.Included);
                    string physNote = res.UsedSecondaryPhysics ? " " + Loc.T("(Source B physics)") : "";
                    _fusionInfo = (res.TotalPushedVertices > 0
                        ? Loc.F("Fusion active: {0} materials, {1} clipping vertices pushed out", kept, res.TotalPushedVertices.ToString("N0"))
                        : Loc.F("Fusion active: {0} materials", kept)) + physNote;
                    LoadCostume(_settings.LastCharacter, _settings.LastCostume, frame: false);
                }
                else
                {
                    _fusionError = res.Warnings.Count > 0 ? string.Join(" ", res.Warnings) : Loc.T("Fusion build failed");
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

    private void LoadFusionVanilla(int? sourceCostume = null)
    {
        if (_vfs is null || _source != Source.Costume) return;
        int ch = _settings.LastCharacter, co = _settings.LastCostume;
        int bCo = sourceCostume ?? co;

        _fusionBVfs?.Dispose();
        _fusionBVfs = _vfs.CreateVanillaView();
        _fusionBKind = FusionSourceBKind.Vanilla;
        _fusionBCostume = bCo;
        _fusionBOptions = [];
        _fusionBOn = [];
        _fusionBLabel = Loc.F("Vanilla (Costume {0})", bCo);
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
                if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    _fusionError = Loc.T("Only .zip mods (or an unpacked folder) can be imported");
                    return;
                }
                root = Path.Combine(AppContext.BaseDirectory, "imported_fusion", SafeName(Path.GetFileNameWithoutExtension(path)));
                if (Directory.Exists(root)) Directory.Delete(root, true);
                ZipFile.ExtractToDirectory(path, root);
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
        _fusionBVfs = _vfs.CreateOverlayView(dirs, vanillaBase: true);

        // Auto-detect which costume slot of THIS character the 2nd mod edits; fallback to current costume
        int detectedCo = dirs.SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
            .Select(f => EsfFolder().Match(f.Replace('\\', '/')))
            .Where(m => m.Success && int.Parse(m.Groups[1].Value) == ch)
            .GroupBy(m => int.Parse(m.Groups[2].Value))
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefault(co);
        _fusionBCostume = detectedCo;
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

        _fusionPartB = OutfitFusion.LoadPart(_fusionBVfs, ch, bCo, _fusionPartNumber, out var errB);
        if (_fusionPartB is null)
        {
            if (_fusionBKind == FusionSourceBKind.Vanilla)
            {
                _fusionError = Loc.T("Vanilla mesh not found in game .pak (Fluffy disables the .pak entry while a loose mod is installed). Turn that outfit mod off in Fluffy and import Mod 1 here in the Mod tab instead, so both Mod 1 and Vanilla are available together.");
            }
            else
            {
                _fusionError = Loc.F("Source B does not contain this fighter's part {0:00} (costume {1}): {2}", _fusionPartNumber, bCo, errB ?? "");
            }
            _fusionEntries = [];
            return;
        }

        _fusionBColors = CostumeColorPreset.Available(_fusionBVfs, ch, bCo).Where(c => c > 0).ToList();
        if (_fusionBColors.Count > 0 && !_fusionBColors.Contains(_fusionBColor))
            _fusionBColor = _fusionBColors.Contains(_settings.LastColor) ? _settings.LastColor
                          : _fusionBColors.Contains(1) ? 1 : _fusionBColors[0];

        _fusionEntries = OutfitFusion.CreateDefaultEntries(_fusionPartA, _fusionPartB);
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

        _fusionBuildTask = Task.Run(() => OutfitFusion.Build(baseVfs, srcBVfs, ch, co, partA, partB, entries, bColor, physMode));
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
        int partIdx = _fusionPartNumber == 2 ? 1 : 0;
        string[] partLabels = [Loc.T("01 Body & Clothes"), Loc.T("02 Hair")];
        ImGui.SetNextItemWidth(-1);
        if (ImGui.Combo("##fuspart", ref partIdx, partLabels, partLabels.Length))
        {
            int nextPart = partIdx == 1 ? 2 : 1;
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
            LoadFusionVanilla(co);
        Theme.HelpTip(Loc.T("Loads the game's original unmodded clothes from official .pak files so you can layer them over your Mod 1 body."));

        float half = ImGui.GetContentRegionAvail().X * 0.5f - 4;
        if (ImGui.Button(Loc.T("Import 2nd mod (.zip)...") + "##fuszip", new Vector2(half, 0)))
            _fusionBPick = Dialogs.PickFile(Loc.T("Import second mod"), "Mod (*.zip)|*.zip");
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("Import 2nd folder...") + "##fusdir", new Vector2(-1, 0)))
            _fusionBPick = Dialogs.PickFolder(Loc.T("Import second mod"), null);
        ImGui.EndDisabled();

        if (_fusionBKind != FusionSourceBKind.None)
        {
            ImGui.TextColored(Theme.Mod, Loc.F("Source B: {0}", _fusionBLabel));

            // Allow choosing another costume slot of the same fighter when Source B is loaded
            if (_catalog.TryGetValue(ch, out var costumes) && costumes.Count > 1)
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
                                _fusionBLabel = Loc.F("Vanilla (Costume {0})", c);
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

    private void DrawFusionSourceSection(string heading, bool isSecondary)
    {
        ImGui.TextColored(Theme.Accent, heading);
        string partLabel = _fusionPartNumber == 2 ? "02 Hair" : "01 Body";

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

            string tag = e.IsBodyCollider ? Loc.T("[Body]")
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
                        if (ImGui.SliderFloat("##inf", ref inf, -10f, 25f, "%.1f mm")) e.Deform.InflateMm = inf;
                        if (ImGui.IsItemDeactivatedAfterEdit()) changed = true;

                        if (e.Deform.AutoAntiClip)
                        {
                            float clr = e.Deform.ClearanceMm;
                            Theme.Row(Loc.T("Clearance (mm)"), 96); ImGui.SetNextItemWidth(-1);
                            if (ImGui.SliderFloat("##clr", ref clr, 0f, 15f, "%.1f mm")) e.Deform.ClearanceMm = clr;
                            if (ImGui.IsItemDeactivatedAfterEdit()) changed = true;

                            float dep = e.Deform.MaxDepthMm;
                            Theme.Row(Loc.T("Search depth"), 96); ImGui.SetNextItemWidth(-1);
                            if (ImGui.SliderFloat("##dep", ref dep, 10f, 120f, "%.0f mm")) e.Deform.MaxDepthMm = dep;
                            if (ImGui.IsItemDeactivatedAfterEdit()) changed = true;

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
