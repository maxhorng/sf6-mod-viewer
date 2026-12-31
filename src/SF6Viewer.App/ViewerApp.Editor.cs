using System.Diagnostics;
using System.IO.Compression;
using System.Numerics;
using System.Text.RegularExpressions;
using ImGuiNET;
using SF6Viewer.App.Editing;
using SF6Viewer.App.Rendering;
using SF6Viewer.App.Ui;
using SF6Viewer.Formats.Rsz;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App;

/// <summary>
/// The mod color editor (its own window, "--editor"): import a mod without installing it, recolor it in the Recolor
/// tab, export the result as a Fluffy Mod Manager mod (see <see cref="RecolorExporter"/>).
/// </summary>
public sealed partial class ViewerApp
{
    /// <summary>The separate color editor window: Mod / Recolor / Character / Look tabs, no pet card</summary>
    public bool EditorMode { get; }

    // Import
    private Task<string?>? _importPick;
    private string? _importName;
    private string _importRoot = "";
    private List<string> _importOptions = [];
    private List<bool> _importOn = [];
    private bool _importIncludeBody = true;
    private bool _importIncludeHair = true;
    private bool _importIncludeHead = true;
    private bool _importIncludeColors = true;

    // Export
    private string _modName = "", _modAuthor = "", _modDesc = "";
    private string _exportDir = Path.Combine(AppContext.BaseDirectory, "exports");
    private Task<string?>? _exportDirPick;
    private bool _includeImported = true;
    private int _exportFormat;          // ExportFormat: 0 auto, 1 folder, 2 pak
    private int _exportSlot = -1;       // costume slot the mod replaces; -1 = the costume's own
    private int _exportSlotFor = -1;    // character * 1000 + costume the slot was picked for (another costume resets it)
    private bool _exportMulti;          // export to several slots at once, one mod each ("<name> C<slot>")
    private readonly SortedSet<int> _exportSlots = [];
    private Task<ExportResult>? _export;
    private readonly List<string> _exportLog = [];
    private ExportResult? _lastExport;
    private bool _shotPending, _inShot;

    private bool Exporting => _export is { IsCompleted: false };

    /// <summary>Starts the editor window as its own process (the viewer and the editor share color_edits.json)</summary>
    private void LaunchEditor()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is null) return;
            _edits.SaveIfChanged(force: true);
            _settings.Save();
            var args = $"--editor {_settings.LastCharacter} {_settings.LastCostume} {_settings.LastColor}";
            if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                args = $"\"{typeof(ViewerApp).Assembly.Location}\" " + args;
            Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory });
        }
        catch (Exception ex) { _status = ex.Message; }
    }

    // ---------------------------------------------------------- Mod tab

    private void DrawModTab()
    {
        if (_vfs is null) { ImGui.TextDisabled(Loc.T("Open the game folder first (Tools tab)")); return; }
        PollImport();

        ImGui.SeparatorText(Loc.T("1. Import a mod (optional)"));
        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(Theme.TextDim, Loc.T("See a mod without installing it: a .zip, .rar or .7z from Nexus, or a mod folder. Without an import, the editor shows the game as installed (your Fluffy mods included)."));
        ImGui.PopTextWrapPos();
        ImGui.BeginDisabled(Exporting || _importPick is not null);
        float half = ImGui.GetContentRegionAvail().X * 0.5f - 4;
        if (ImGui.Button(Loc.T("Import .zip / .rar...") + "##impzip", new Vector2(half, 0)))
            _importPick = Dialogs.PickFile(Loc.T("Import a mod"), ModArchive.Filter);
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("Import folder...") + "##impdir", new Vector2(-1, 0)))
            _importPick = Dialogs.PickFolder(Loc.T("Import a mod"), null);
        ImGui.EndDisabled();

        if (_importName is not null)
        {
            ImGui.TextColored(Theme.Mod, Loc.F("Imported: {0}", _importName));
            if (_importOptions.Count > 1)
            {
                // Like Fluffy: a mod's options are turned on one by one; some need another one (a "body" base) too
                ImGui.TextDisabled(Loc.T("Options (tick the ones you'd turn on in Fluffy):"));
                ImGui.BeginDisabled(Exporting);
                for (int i = 0; i < _importOptions.Count; i++)
                {
                    var rel = Path.GetRelativePath(_importRoot, _importOptions[i]);
                    bool on = _importOn[i];
                    if (ImGui.Checkbox($"{(rel == "." ? Loc.T("(main)") : rel)}##opt{i}", ref on)) { _importOn[i] = on; ApplyImport(); }
                }
                ImGui.EndDisabled();
            }
            ImGui.TextDisabled(Loc.T("Imported parts (uncheck what you don't want):"));
            ImGui.BeginDisabled(Exporting);
            bool filterChanged = false;
            filterChanged |= ImGui.Checkbox(Loc.T("Body & Clothes (01)") + "##impb", ref _importIncludeBody);
            ImGui.SameLine();
            filterChanged |= ImGui.Checkbox(Loc.T("Hair (02)") + "##imph", ref _importIncludeHair);
            filterChanged |= ImGui.Checkbox(Loc.T("Head / Face (00)") + "##impf", ref _importIncludeHead);
            ImGui.SameLine();
            filterChanged |= ImGui.Checkbox(Loc.T("Color presets") + "##impc", ref _importIncludeColors);
            if (filterChanged) ApplyImport(jumpToCostume: false);
            if (ImGui.Button(Loc.T("Remove the import") + "##impoff", new Vector2(-1, 0))) RemoveImport();
            ImGui.EndDisabled();
        }

        if (_source == Source.Costume)
        {
            ImGui.BeginDisabled(Exporting || FusionBusy || _fusionBPick is not null);
            DrawAddPiecesButtons("mod");
            ImGui.EndDisabled();
        }

        ImGui.SeparatorText(Loc.T("2. Outfit Fusion & Edit"));
        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(Theme.TextDim, Loc.T("Combine body & clothes in the Outfit Fusion tab, or paint / adjust opacity in the Edit tab. Works on the game's own costumes too: no import needed."));
        ImGui.PopTextWrapPos();
        if (HasActiveFusion && _fusionInfo is not null)
            ImGui.TextColored(Theme.Mod, _fusionInfo);
        int n = _model.Edits?.Count(e => e.Value.Enabled && e.Key != MaterialEditStore.SkinKey) ?? 0;
        bool skinOn = _model.Edits?.TryGetValue(MaterialEditStore.SkinKey, out var sk) == true && sk.Enabled;
        n += _edits.AllPresetColors(_settings.LastCharacter, _settings.LastCostume, _activeModId).Sum(kv => kv.Value.Count);
        ImGui.TextUnformatted(Loc.F("{0} edited materials on this costume", n));
        if (skinOn) ImGui.TextUnformatted(Loc.T("Skin shine / sweat: changed"));

        ImGui.SeparatorText(Loc.T("3. Export as a mod"));
        ImGui.BeginDisabled(Exporting);
        if (_modName.Length == 0 && _source == Source.Costume)
            _modName = HasActiveFusion
                ? $"{Loc.FighterEnglish(_settings.LastCharacter)} C{_fusionRequiredSlot ?? _settings.LastCostume} Fusion"
                : $"{Loc.FighterEnglish(_settings.LastCharacter)} C{_settings.LastCostume} Recolor";
        Theme.Row(Loc.T("Mod name"), 90); ImGui.SetNextItemWidth(-1); ImGui.InputText("##modname", ref _modName, 80);
        Theme.Row(Loc.T("Author"), 90); ImGui.SetNextItemWidth(-1); ImGui.InputText("##modauthor", ref _modAuthor, 60);
        Theme.Row(Loc.T("Description"), 90); ImGui.SetNextItemWidth(-1); ImGui.InputText("##moddesc", ref _modDesc, 200);
        // Two kinds: everything in one mod, or only the recolor on top of the original author's mod
        if (HasActiveFusion) _includeImported = true;
        ImGui.TextUnformatted(Loc.T("Export as:"));
        ImGui.BeginDisabled(HasActiveFusion);
        if (ImGui.RadioButton(Loc.T("Complete mod (works on its own)") + "##kind0", _includeImported)) _includeImported = true;
        Theme.HelpTip(Loc.T("Also packs the files of the mods this costume uses now (imported, installed loose or as a pak): mesh, materials, textures, physics. Install only this one; turn the original outfit mod off."));
        if (ImGui.RadioButton(Loc.T("Recolor only (with the original mod)") + "##kind1", !_includeImported)) _includeImported = false;
        Theme.HelpTip(Loc.T("Only the new colors. Keep the original author's mod on in Fluffy, with every option you used here, and put this recolor above it (install it after). Without the original mod the game can't load the costume."));
        ImGui.EndDisabled();
        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(Theme.TextDim, Loc.T(HasActiveFusion
            ? "Outfit Fusion always exports as a complete mod containing the merged mesh and materials."
            : _includeImported
                ? "Turn the original outfit mod off in Fluffy and install only this one."
                : "Needs the original mod on in Fluffy, with the same options; install this one after it."));
        ImGui.PopTextWrapPos();
        string[] formats = [Loc.T("Automatic"), Loc.T("Folder (loose files)"), Loc.T(".pak file")];
        Theme.Row(Loc.T("Format"), 90);
        ImGui.SetNextItemWidth(-1);
        ImGui.Combo("##expfmt", ref _exportFormat, formats, formats.Length);
        Theme.HelpTip(Loc.T("Automatic: a .pak when the costume comes from a pak mod (loose files can't override a pak), otherwise a folder. A .pak always wins over other mods, since Fluffy installs it as the newest pak."));
        // Costume slot: the mod can replace another of the fighter's slots (a slot swap).
        // Restricted so official DLC meshes can only ever be exported to their own official slot (e.g. C1 mod body + Vanilla C2 -> locked to C2).
        int slotKey = _settings.LastCharacter * 1000 + _settings.LastCostume;
        if (_exportSlotFor != slotKey) { _exportSlot = -1; _exportSlotFor = slotKey; _exportSlots.Clear(); }
        bool fusionLocked = HasActiveFusion && (_fusionRequiredSlot is not null || _fusionSlotLockError is not null);
        bool canSwapSlot = _source == Source.Costume && !fusionLocked
                           && (HasActiveFusion || RecolorExporter.CanSwapSlot(_vfs, _settings.LastCharacter, _settings.LastCostume));
        if (HasActiveFusion && _fusionRequiredSlot is int lockedSlot)
            _exportSlot = lockedSlot == _settings.LastCostume ? -1 : lockedSlot;
        else if (!canSwapSlot)
            _exportSlot = -1;
        var slots = _catalog.TryGetValue(_settings.LastCharacter, out var cl) ? cl.Where(c => c != _settings.LastCostume && c != 0).ToList() : [];
        string SlotName(int c) => c < 0 ? Loc.F("Same as now (costume {0})", _settings.LastCostume) : Loc.F("Costume {0}", c);
        if (!canSwapSlot) _exportMulti = false;
        ImGui.BeginDisabled(!canSwapSlot);
        ImGui.Checkbox(Loc.T("Export to several slots at once") + "##expmulti", ref _exportMulti);
        ImGui.EndDisabled();
        Theme.HelpTip(Loc.T("Makes one mod per ticked slot, each named with its slot at the end (e.g. \"My mod C1\", \"My mod C2\")."));
        if (_exportMulti)
        {
            var all = new[] { _settings.LastCostume }.Concat(slots).Order().ToList();
            if (_exportSlots.Count == 0) _exportSlots.Add(_settings.LastCostume);
            float cw = 70 * Theme.Scale;
            int perRow = Math.Max(1, (int)((ImGui.GetContentRegionAvail().X + ImGui.GetStyle().ItemSpacing.X) / cw));
            for (int k = 0; k < all.Count; k++)
            {
                int c = all[k];
                if (k % perRow != 0) ImGui.SameLine(k % perRow * cw);
                bool on = _exportSlots.Contains(c);
                if (ImGui.Checkbox($"C{c}##expms{c}", ref on)) { if (on) _exportSlots.Add(c); else _exportSlots.Remove(c); }
            }
            ImGui.PushTextWrapPos(0);
            ImGui.TextColored(Theme.TextDim, _exportSlots.Count == 0 ? Loc.T("Tick at least one slot.")
                : Loc.F("{0} mods: {1}", _exportSlots.Count, string.Join(", ", _exportSlots.Select(c => SlotModName(_modName, c)))));
            ImGui.PopTextWrapPos();
        }
        Theme.Row(Loc.T("Costume slot"), 90);
        ImGui.SetNextItemWidth(-1);
        ImGui.BeginDisabled(!canSwapSlot || _exportMulti);
        if (ImGui.BeginCombo("##expslot", SlotName(_exportSlot)))
        {
            foreach (int c in new[] { -1 }.Concat(slots))
                if (ImGui.Selectable(SlotName(c), _exportSlot == c)) _exportSlot = c;
            ImGui.EndCombo();
        }
        ImGui.EndDisabled();
        Theme.HelpTip(Loc.T(canSwapSlot
            ? "Which costume this mod replaces in game. Another slot moves the whole costume there (meshes, materials, textures, physics chains, color presets); the original slot stays as it is."
            : "Official game meshes from .pak can only be exported to their own official costume slot (slot swap is only available when all meshes come from third-party mods)."));
        if (HasActiveFusion && _fusionSlotLockError is not null)
        {
            ImGui.PushTextWrapPos(0);
            ImGui.TextColored(Theme.Warn, Loc.T("Cannot export meshes combined from two different official DLC costumes."));
            ImGui.PopTextWrapPos();
        }
        else if (HasActiveFusion && _fusionRequiredSlot is int reqSlot)
        {
            ImGui.PushTextWrapPos(0);
            ImGui.TextColored(Theme.TextDim, Loc.F("Includes official Costume {0} mesh (.pak): export is locked to Costume {0}.", reqSlot));
            ImGui.PopTextWrapPos();
        }
        else if (!canSwapSlot && _source == Source.Costume)
        {
            ImGui.PushTextWrapPos(0);
            ImGui.TextColored(Theme.TextDim, Loc.T("Official costume (.pak): slot swap is disabled; same-slot recolor is available."));
            ImGui.PopTextWrapPos();
        }
        else if (_exportSlot >= 0 && !_exportMulti)
        {
            ImGui.PushTextWrapPos(0);
            ImGui.TextColored(Theme.TextDim, Loc.F("In game, costume {0} will show this costume. Always a complete mod.", _exportSlot));
            ImGui.PopTextWrapPos();
        }
        ImGui.TextDisabled(Loc.F("Saved to: {0}", _exportDir));
        if (ImGui.Button(Loc.T("Change folder...") + "##expdir", new Vector2(-1, 0)) && _exportDirPick is null)
            _exportDirPick = Dialogs.PickFolder(Loc.T("Where to save the mod"), _exportDir);
        if (_exportDirPick is { IsCompleted: true } dp)
        {
            if (dp.IsCompletedSuccessfully && dp.Result is { } d) _exportDir = d;
            _exportDirPick = null;
        }
        ImGui.Spacing();
        bool multi = _exportMulti && _exportSlots.Count > 0;
        bool can = (n > 0 || skinOn || PaintedCount > 0 || (_exportSlot >= 0 && !_exportMulti) || multi && _exportSlots.Any(c => c != _settings.LastCostume) || HasActiveFusion)
            && (!_exportMulti || multi) && _fusionSlotLockError is null && _modName.Trim().Length > 0 && _source == Source.Costume && _loading is null && !FusionBusy;
        ImGui.BeginDisabled(!can);
        if (Theme.PrimaryButton(Loc.T("Export mod") + "##export", new Vector2(-1, 38))) { _exportAgreed = false; ImGui.OpenPopup("###exportnotice"); }
        ImGui.EndDisabled();
        ImGui.EndDisabled();
        // Tests (--uishot mod with SF6_UI_EXPORTNOTICE=1): the notice the export button opens
        if (!_noticeTested && Environment.GetEnvironmentVariable("SF6_UI_EXPORTNOTICE") is not null) { _noticeTested = true; ImGui.OpenPopup("###exportnotice"); }
        DrawExportNotice();
        if (n == 0 && !skinOn && PaintedCount == 0 && _exportSlot < 0 && !_exportMulti && !HasActiveFusion) ImGui.TextDisabled(Loc.T("Edit materials or fuse an outfit first (Outfit Fusion / Edit tab)"));

        // Progress and result
        if (_export is not null || _exportLog.Count > 0)
        {
            ImGui.Spacing();
            if (Exporting) ImGui.TextColored(Theme.Accent, Loc.T("Exporting... (large textures take a minute)"));
            ImGui.PushTextWrapPos(0);
            lock (_exportLog)
                foreach (var line in _exportLog.TakeLast(Exporting ? 6 : 40)) ImGui.TextColored(Theme.TextDim, line);
            ImGui.PopTextWrapPos();
        }
        if (_export is { IsCompleted: true } done)
        {
            _lastExport = done.IsCompletedSuccessfully ? done.Result : new ExportResult(false, null, null, []);
            _export = null;
        }
        if (_lastExport is { Ok: true, ModFolder: { } folder, ZipPath: { } zip })
        {
            ImGui.TextColored(Theme.Mod, Loc.T("The mod is ready:"));
            ImGui.TextWrapped(zip);
            if (ImGui.Button(Loc.T("Open the folder") + "##reveal", new Vector2(-1, 0))) Dialogs.Reveal(Path.GetDirectoryName(folder)!);
            ImGui.PushTextWrapPos(0);
            ImGui.TextColored(Theme.TextDim, Loc.T("To install: drag the .zip into Fluffy Mod Manager (or copy the folder into Fluffy's Games/SF6/Mods), then turn it on. With an outfit mod, put the recolor above it."));
            ImGui.PopTextWrapPos();
        }
    }

    private bool _exportAgreed, _noticeTested;

    /// <summary>Shown before every export: permission from the original mod's author, and crediting this tool</summary>
    private void DrawExportNotice()
    {
        var vp = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(vp.GetCenter(), ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSize(new Vector2(MathF.Min(vp.Size.X - 40, 34 * ImGui.GetFontSize()), 0), ImGuiCond.Appearing);
        bool open = true;
        if (!ImGui.BeginPopupModal(Loc.T("Before you export") + "###exportnotice", ref open, ImGuiWindowFlags.NoSavedSettings)) return;
        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(Theme.Warn, Loc.T("If this mod is not yours, ask its original author for permission before you publish it online."));
        ImGui.Spacing();
        ImGui.TextUnformatted(Loc.T("Mods exported with this viewer must state that they were made with SF6 Mod Viewer / Editor (for example in the mod page's description). The exported modinfo.ini already says so."));
        ImGui.PopTextWrapPos();
        ImGui.Spacing();
        ImGui.Checkbox(Loc.T("I understand and agree") + "##exportagree", ref _exportAgreed);
        ImGui.Spacing();
        float w = ImGui.GetContentRegionAvail().X * 0.5f - 4;
        ImGui.BeginDisabled(!_exportAgreed);
        if (Theme.PrimaryButton(Loc.T("Export mod") + "##exportok", new Vector2(w, 32)))
        {
            _shotPending = true;   // screenshot next frame, then export
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("Cancel") + "##exportcancel", new Vector2(-1, 32))) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    /// <summary>"&lt;name&gt; C&lt;slot&gt;", replacing a slot already at the end of the name</summary>
    private static string SlotModName(string name, int slot) =>
        System.Text.RegularExpressions.Regex.Replace(name.Trim(), @"\s+C\d+$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase) + $" C{slot}";

    /// <summary>Called at the start of RenderScene: the screenshot for the mod page, then the export itself</summary>
    private void TakeExportScreenshot()
    {
        if (!_shotPending || _inShot) return;
        _shotPending = false;
        _inShot = true;
        byte[]? png = null;
        var shift = Camera.ShiftX;
        var tmp = Path.Combine(Path.GetTempPath(), $"sf6mv_shot_{Environment.ProcessId}.png");
        try
        {
            Camera.ShiftX = 0;
            Snapshot.Capture(_gl, 900, 900, (w, h) => RenderScene(w, h), tmp);
            png = File.ReadAllBytes(tmp);
        }
        catch { }
        finally { Camera.ShiftX = shift; _inShot = false; try { File.Delete(tmp); } catch { } }
        StartExport(png);
    }

    private void StartExport(byte[]? screenshot)
    {
        var vfs = ActiveVfs;
        if (vfs is null || _model.Edits is null || Exporting) return;
        var edits = _model.Edits.ToDictionary(kv => kv.Key, kv => kv.Value.Clone());
        var preset = _settings.LastColor >= 0 ? CostumeColorPreset.PresetPath(_settings.LastCharacter, _settings.LastCostume, _settings.LastColor) : null;
        int? targetSlot = HasActiveFusion && _fusionRequiredSlot is int reqSlot
            ? (reqSlot == _settings.LastCostume ? null : reqSlot)
            : (_exportSlot >= 0 ? _exportSlot : null);
        // Erased triangles: the changed meshes go over the fused files as one memory view
        var eraseLog = new List<string>();
        var erased = ErasedMeshFiles(vfs, eraseLog);
        AddBodyShapedMeshFiles(vfs, erased, eraseLog);
        if (erased.Count > 0 && _vfs is not null)
        {
            var files = new Dictionary<string, byte[]>(_fusionMemory ?? [], StringComparer.OrdinalIgnoreCase);
            foreach (var (path, data) in erased) files[path] = data;
            _eraseExportVfs?.Dispose();
            vfs = _eraseExportVfs = _vfs.CreateMemoryView(files);
        }
        var req = new ExportRequest(vfs, _settings.LastCharacter, _settings.LastCostume, preset, edits, _exportDir, _modName.Trim(),
            _modAuthor.Trim(), _modDesc.Trim(), screenshot, _includeImported || HasActiveFusion || erased.Count > 0, (ExportFormat)_exportFormat, targetSlot,
            _edits.AllPresetColors(_settings.LastCharacter, _settings.LastCostume, _activeModId),
            HasFusion: HasActiveFusion, FusionRequiredSlot: _fusionRequiredSlot, FusionSlotLockError: _fusionSlotLockError, FusionPartNumber: _fusionPartNumber, HasMeshEdits: erased.Count > 0, Paint: PaintForExport());
        lock (_exportLog) { _exportLog.Clear(); _exportLog.AddRange(eraseLog); }
        _lastExport = null;
        _edits.SaveIfChanged(force: true);
        void Log(string s) { lock (_exportLog) _exportLog.Add(s); }
        if (!_exportMulti || _exportSlots.Count == 0 || HasActiveFusion)
        {
            _export = Task.Run(() => RecolorExporter.Run(req, Log));
            return;
        }
        // Several slots: one mod per slot, one after another, each named with its slot
        var targets = _exportSlots.ToList();
        int own = _settings.LastCostume;
        string baseName = req.ModName;
        _export = Task.Run(() =>
        {
            var zips = new List<string>();
            ExportResult? last = null;
            foreach (int slot in targets)
            {
                Log(Loc.F("--- Costume {0} ---", slot));
                var r = RecolorExporter.Run(req with { TargetCostume = slot == own ? null : slot, ModName = SlotModName(baseName, slot), IncludeModFiles = req.IncludeModFiles || slot != own }, Log);
                if (r.Ok && r.ZipPath is { } z) { zips.Add(z); last = r; }
                else Log(Loc.F("Costume {0}: not exported", slot));
            }
            return new ExportResult(zips.Count > 0, last?.ModFolder, zips.Count > 0 ? string.Join(Environment.NewLine, zips) : null, []);
        });
    }

    // ---------------------------------------------------------- import

    private void PollImport()
    {
        if (_importPick is not { IsCompleted: true } pick) return;
        _importPick = null;
        if (pick.IsCompletedSuccessfully && pick.Result is { } path) Import(path);
    }

    private void Import(string path)
    {
        if (_vfs is null) return;
        try
        {
            string root = path;
            if (File.Exists(path))
            {
                if (!ModArchive.IsArchive(path)) { _status = Loc.T("Only .zip, .rar or .7z mods (or an unpacked folder) can be imported"); return; }
                root = Path.Combine(AppContext.BaseDirectory, "imported", SafeName(Path.GetFileNameWithoutExtension(path)));
                if (Directory.Exists(root)) Directory.Delete(root, true);
                ModArchive.Extract(path, root);
            }
            // Mod options: folders with a natives/ folder or .pak files (a mod may hold several, Fluffy shows them as choices)
            var options = Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).Prepend(root)
                .Where(d => !Path.GetFileName(d).Equals("natives", StringComparison.OrdinalIgnoreCase)
                            && (Directory.Exists(Path.Combine(d, "natives")) || Directory.EnumerateFiles(d, "*.pak").Any()))
                .ToList();
            if (options.Count == 0) { _status = Loc.T("No natives folder or .pak file in this mod"); return; }
            _importRoot = root;
            _importOptions = options;
            // On at first: the first option, and the "required" ones that mods name with a leading "!" (Fluffy sorts them first)
            _importOn = options.Select((o, i) => i == 0 || Path.GetFileName(o).StartsWith('!')).ToList();
            _importName = Path.GetFileName(path.TrimEnd('\\', '/'));
            ApplyImport();
        }
        catch (Exception ex) { _status = Loc.F("Import failed: {0}", ex.Message); }
    }

    private bool ImportOverlayFilter(string vpath)
    {
        var p = vpath.Replace('\\', '/');
        if (!_importIncludeColors && p.Contains("_cmd_", StringComparison.OrdinalIgnoreCase) && p.EndsWith(".user.2", StringComparison.OrdinalIgnoreCase))
            return false;
        var pm = EsfPartFolder().Match(p);
        if (pm.Success)
        {
            return pm.Groups[1].Value switch
            {
                "00" => _importIncludeHead,
                "01" => _importIncludeBody,
                "02" => _importIncludeHair,
                _ => true,
            };
        }
        var cm = EsfPartChain().Match(p);
        if (cm.Success)
        {
            return cm.Groups[1].Value switch
            {
                "00" => _importIncludeHead,
                "01" => _importIncludeBody,
                "02" => _importIncludeHair,
                _ => true,
            };
        }
        return true;
    }

    private void ApplyImport(bool jumpToCostume = true)
    {
        if (_vfs is null || _importOptions.Count == 0) return;
        ClearFusion(reload: false);
        var dirs = _importOptions.Where((_, i) => _importOn[i]).ToList();
        bool hasFilter = !_importIncludeBody || !_importIncludeHair || !_importIncludeHead || !_importIncludeColors;
        _vfs.SetOverlay(dirs, hasFilter ? ImportOverlayFilter : null);
        _catalog = CostumeScanner.Scan(_vfs);
        if (jumpToCostume)
        {
            // Jump to the costume the mod changes most (by the esf###/### folders of its files)
            var guess = dirs.SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
                .Select(f => EsfFolder().Match(f.Replace('\\', '/')))
                .Where(m => m.Success)
                .GroupBy(m => (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)))
                .OrderByDescending(g => g.Count()).Select(g => g.Key)
                .FirstOrDefault(k => _catalog.TryGetValue(k.Item1, out var c) && c.Contains(k.Item2), (-1, -1));
            if (guess.Item1 >= 0) LoadCostume(guess.Item1, guess.Item2, frame: true);
            else Reload();
        }
        else
        {
            Reload();
        }
        _status = Loc.F("Imported: {0}", _importName ?? "");
    }

    private void RemoveImport()
    {
        if (_vfs is null) return;
        ClearFusion(reload: false);
        _vfs.SetOverlay(null);
        _importName = null;
        _importOptions = [];
        _importIncludeBody = _importIncludeHair = _importIncludeHead = _importIncludeColors = true;
        _catalog = CostumeScanner.Scan(_vfs);
        Reload();
    }

    [GeneratedRegex(@"/esf(\d{3})/(\d{3})/", RegexOptions.IgnoreCase)]
    private static partial Regex EsfFolder();

    [GeneratedRegex(@"/esf\d{3}/\d{3}/(\d{2})/", RegexOptions.IgnoreCase)]
    private static partial Regex EsfPartFolder();

    [GeneratedRegex(@"esf\d{3}_\d{3}_(\d{2})_chain\.chain\.52$", RegexOptions.IgnoreCase)]
    private static partial Regex EsfPartChain();

    private static string SafeName(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        var n = new string(s.Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim().Trim('.').Trim();
        return n.Length == 0 ? "mod" : n;   // never "." or "..": the folder is deleted before extracting
    }
}
