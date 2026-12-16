using System.Numerics;
using ImGuiNET;
using SF6Viewer.App.Editing;
using SF6Viewer.App.Rendering;
using SF6Viewer.App.Ui;
using SF6Viewer.Formats.Mesh;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App;

/// <summary>
/// Erase mode (Edit tab): a round brush that removes the triangles of clothes under the mouse, like an eraser.
/// Left drag erases, Shift + left drag puts triangles back, Alt + left drag still turns the camera. The removed
/// triangles are remembered per costume and part (erase_edits.json) and the export writes the meshes without them.
/// </summary>
public sealed partial class ViewerApp
{
    private readonly EraseStore _erase = EraseStore.Load();
    private bool _eraseMode;
    /// <summary>The Edit tab was open last frame (for the T-pose option)</summary>
    private bool _editTabOpen;
    private float _eraseRadius = 28f;
    private float _eraseDepthCm = 3f;
    private bool _eraseClothesOnly = true;
    private bool _eraseStroke;
    private readonly List<List<(string part, int[] tris, bool erased)>> _eraseUndo = [];
    private List<(string part, int[] tris, bool erased)>? _eraseCurrent;
    private Matrix4x4 _lastViewProj = Matrix4x4.Identity;
    private GameFileSystem? _eraseExportVfs;

    /// <summary>The left mouse button paints with the eraser (Program.cs then doesn't turn the camera).</summary>
    public bool EraseBrushActive => BrushMode && _source == Source.Costume && _model.Parts.Count > 0 && !ImGui.GetIO().KeyAlt;

    /// <summary>Tests (--uishot with SF6_UI_SELECT="part|material"): that material opened in the Edit tab.</summary>
    public void SelectMaterialForTest(string key) => _selectedMat = key;

    /// <summary>Tests (--uishot with SF6_UI_ERASE): open the Edit tab in erase mode.</summary>
    public void StartEraseModeForTest() => _eraseModeForTest = true;
    private bool _eraseModeForTest;

    private string EraseCostumeKey => MaterialEditStore.CostumeKey(_settings.LastCharacter, _settings.LastCostume, _activeModId);

    /// <summary>Only the costume's own meshes: a part borrowed from another costume (the shared head) is used by other costumes too.</summary>
    private bool CanErase(GpuPart p) =>
        _source == Source.Costume && p.MeshPath.Contains($"/esf{_settings.LastCharacter:000}/{_settings.LastCostume:000}/", StringComparison.OrdinalIgnoreCase);

    /// <summary>After a load: the remembered erased triangles of this costume's parts, if the meshes are the same.</summary>
    private void ApplyStoredErase()
    {
        _eraseUndo.Clear();
        _eraseCurrent = null;
        if (_source != Source.Costume) return;
        foreach (var p in _model.Parts)
        {
            if (!CanErase(p)) continue;
            var tris = _erase.Get(EraseCostumeKey, p.Label, EraseStore.Fingerprint(p.Mesh));
            if (tris is null || tris.Count == 0) continue;
            p.Erased = [.. tris];
            _model.UploadErased(p);
        }
    }

    private int ErasedCount => _model.Parts.Sum(p => p.Erased.Count);

    /// <summary>Locks are per costume (any mod / fusion build of it), by material</summary>
    private string LockCostumeKey => MaterialEditStore.CostumeKey(_settings.LastCharacter, _settings.LastCostume, null);

    private bool IsEraseLocked(GpuPart p, CpuMaterial m) => _erase.IsLocked(LockCostumeKey, MaterialEditStore.MaterialKey(p.Label, m.Name));

    /// <summary>The lock button of a material row (Edit tab): a locked material can't be erased</summary>
    private void DrawLockButton(string materialKey)
    {
        bool locked = _erase.IsLocked(LockCostumeKey, materialKey);
        if (locked)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.85f, 0.55f, 0.15f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.95f, 0.65f, 0.25f, 1f));
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.1f, 0.08f, 0.05f, 1f));
        }
        if (ImGui.SmallButton((locked ? Loc.T("Locked") : Loc.T("Lock")) + "##lock")) _erase.SetLocked(LockCostumeKey, materialKey, !locked);
        if (locked) ImGui.PopStyleColor(3);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(locked ? Loc.T("Locked: the eraser leaves this material alone. Click to unlock.")
                                    : Loc.T("Lock: the eraser leaves this material alone (e.g. keep a belt while erasing the jacket around it)."));
    }

    private void SaveErase(GpuPart p)
    {
        _erase.Set(EraseCostumeKey, p.Label, EraseStore.Fingerprint(p.Mesh), p.Erased);
        _erase.SaveIfChanged();
    }

    /// <summary>Called every frame: the brush circle, painting while the mouse is held, Ctrl+Z.</summary>
    private void UpdateErase()
    {
        if (!_eraseMode) { _eraseStroke = false; return; }
        if (_source != Source.Costume || _model.Parts.Count == 0) return;
        var io = ImGui.GetIO();
        if (!io.WantTextInput)
        {
            if (io.KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.Z)) UndoErase();
            if (ImGui.IsKeyPressed(ImGuiKey.LeftBracket)) _eraseRadius = MathF.Max(4, _eraseRadius / 1.2f);
            if (ImGui.IsKeyPressed(ImGuiKey.RightBracket)) _eraseRadius = MathF.Min(300, _eraseRadius * 1.2f);
        }

        bool overScene = !io.WantCaptureMouse || _eraseStroke;
        bool restore = io.KeyShift;
        var mouse = io.MousePos;
        if (overScene && !io.KeyAlt)
        {
            var dl = ImGui.GetForegroundDrawList();
            uint col = ImGui.GetColorU32(restore ? new Vector4(0.45f, 0.9f, 0.5f, 0.95f) : new Vector4(1f, 0.45f, 0.35f, 0.95f));
            dl.AddCircle(mouse, _eraseRadius, col, 48, 2f);
            dl.AddCircle(mouse, 1.5f, col, 8, 2f);
        }

        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && !io.WantCaptureMouse && !io.KeyAlt)
        {
            _eraseStroke = true;
            _eraseCurrent = [];
        }
        if (_eraseStroke && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            var hits = EraseBrush.Pick(_model, _lastViewProj, mouse, io.DisplaySize, _eraseRadius, _eraseDepthCm / 100f,
                _eraseClothesOnly, restore, CanErase, IsEraseLocked);
            foreach (var h in hits)
            {
                var changed = h.Triangles.Where(t => restore ? h.Part.Erased.Remove(t) : h.Part.Erased.Add(t)).ToArray();
                if (changed.Length == 0) continue;
                _model.UploadErased(h.Part);
                _eraseCurrent?.Add((h.Part.Label, changed, !restore));
            }
        }
        if (_eraseStroke && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            _eraseStroke = false;
            if (_eraseCurrent is { Count: > 0 })
            {
                _eraseUndo.Add(_eraseCurrent);
                if (_eraseUndo.Count > 100) _eraseUndo.RemoveAt(0);
                foreach (var label in _eraseCurrent.Select(c => c.part).Distinct())
                    if (_model.Parts.FirstOrDefault(p => p.Label == label) is { } p) SaveErase(p);
            }
            _eraseCurrent = null;
        }
    }

    private void UndoErase()
    {
        if (_eraseStroke || _eraseUndo.Count == 0) return;
        var stroke = _eraseUndo[^1];
        _eraseUndo.RemoveAt(_eraseUndo.Count - 1);
        foreach (var label in stroke.Select(s => s.part).Distinct())
        {
            if (_model.Parts.FirstOrDefault(p => p.Label == label) is not { } part) continue;
            foreach (var (_, tris, erased) in stroke.Where(s => s.part == label).Reverse())
                foreach (int t in tris) { if (erased) part.Erased.Remove(t); else part.Erased.Add(t); }
            _model.UploadErased(part);
            SaveErase(part);
        }
    }

    private void ClearErase()
    {
        foreach (var p in _model.Parts.Where(p => p.Erased.Count > 0))
        {
            p.Erased.Clear();
            _model.UploadErased(p);
            SaveErase(p);
        }
        _eraseUndo.Clear();
    }

    /// <summary>Erase mode's section at the top of the Edit tab.</summary>
    private void DrawEraseSection()
    {
        ImGui.SeparatorText(Loc.T("Erase mode"));
        if (_eraseModeForTest) { _eraseMode = true; _eraseModeForTest = false; }
        if (_eraseMode)
        {
            if (Theme.PrimaryButton(Loc.T("Stop erasing") + "##erasetoggle", new Vector2(-1, 30))) _eraseMode = false;
        }
        else if (ImGui.Button(Loc.T("Erase parts of the clothes...") + "##erasetoggle", new Vector2(-1, 30))) { if (_paintMode) EndPaintStroke(); _paintMode = false; _eraseMode = true; }
        Theme.HelpTip(Loc.T("Rub out the parts of the clothes you don't want with the mouse, like an eraser. The export writes the meshes without them."));

        int count = ErasedCount;
        if (!_eraseMode)
        {
            if (count > 0) ImGui.TextColored(Theme.Mod, Loc.F("{0} triangles erased", count.ToString("N0")));
            return;
        }

        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(Theme.TextDim, Loc.T("Left drag: erase. Shift + left drag: put back. Alt + left drag: turn the camera. Right drag: move the camera. [ and ]: brush size. Ctrl+Z: undo."));
        ImGui.PopTextWrapPos();
        Theme.Row(Loc.T("Brush size"), 110); ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("##erad", ref _eraseRadius, 4f, 300f, "%.0f px");
        Theme.Row(Loc.T("Depth"), 110); ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("##edep", ref _eraseDepthCm, 0.5f, 40f, "%.1f cm");
        Theme.HelpTip(Loc.T("How far behind the surface under the mouse the brush still reaches. Small: only the outer layer. Large: also the layers below it (a jacket and the shirt under it)."));
        ImGui.Checkbox(Loc.T("Clothes only (keep the skin)") + "##eclothes", ref _eraseClothesOnly);
        int locks = _erase.LockedCount(LockCostumeKey);
        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(locks > 0 ? Theme.Mod : Theme.TextDim, locks > 0 ? Loc.F("{0} locked materials (not erased)", locks)
            : Loc.T("Tip: the Lock button next to each material below keeps it from being erased."));
        ImGui.PopTextWrapPos();
        if (locks > 0 && ImGui.Button(Loc.T("Unlock all") + "##eunlock", new Vector2(-1, 0))) _erase.UnlockAll(LockCostumeKey);

        if (_model.Parts.Any(p => !CanErase(p)))
        {
            ImGui.PushTextWrapPos(0);
            ImGui.TextDisabled(Loc.F("Not erasable here (shared with other costumes): {0}", string.Join(", ", _model.Parts.Where(p => !CanErase(p)).Select(p => p.Label))));
            ImGui.PopTextWrapPos();
        }

        ImGui.TextColored(count > 0 ? Theme.Mod : Theme.TextDim, Loc.F("{0} triangles erased", count.ToString("N0")));
        float w = ImGui.GetContentRegionAvail().X * 0.5f - 4;
        ImGui.BeginDisabled(_eraseUndo.Count == 0);
        if (ImGui.Button(Loc.T("Undo") + "##eundo", new Vector2(w, 0))) UndoErase();
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(count == 0);
        if (ImGui.Button(Loc.T("Put everything back") + "##eclear", new Vector2(-1, 0))) ClearErase();
        ImGui.EndDisabled();
        ImGui.Spacing();
    }

    /// <summary>
    /// For the export: the meshes of this costume with their erased triangles removed (the mesh files themselves are
    /// changed in place, see <see cref="MeshEraser"/>), as memory files over the fusion's.
    /// </summary>
    private Dictionary<string, byte[]> ErasedMeshFiles(GameFileSystem vfs, List<string> log)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in _model.Parts)
        {
            if (p.Erased.Count == 0 || !CanErase(p)) continue;
            if (vfs.ReadFile(p.MeshPath) is not { } bytes) { log.Add(Loc.F("Could not read {0}", p.MeshPath)); continue; }
            try
            {
                var r = MeshEraser.Apply(bytes, p.Erased);
                files[p.MeshPath] = r.Data;
                log.Add(Loc.F("{0}: {1} triangles erased ({2} more in the far LODs)", p.Label, r.Lod0Erased.ToString("N0"), r.OtherErased.ToString("N0")));
            }
            catch (Exception ex) { log.Add(Loc.F("{0}: could not erase ({1})", p.Label, ex.Message)); }
        }
        return files;
    }

    /// <summary>
    /// Tests (--snapshot with SF6_ERASE_BRUSH="x,y,radiusPx,depthCm[,restore]", x/y as 0..1 of the picture): one brush dab,
    /// saved like a real stroke; SF6_ERASE_DUMP=dir also writes the erased meshes there (for SF6_OVERLAY).
    /// </summary>
    public void EraseForSnapshot(string spec, int width, int height)
    {
        var a = spec.Split(',');
        float F(int i) => float.Parse(a[i], System.Globalization.CultureInfo.InvariantCulture);
        _eraseMode = true;   // the pose holds still from here, like in the viewer
        var screen = new Vector2(width, height);
        var vp = Camera.View * Camera.Projection(width / (float)height);
        var hits = EraseBrush.Pick(_model, vp, new Vector2(F(0), F(1)) * screen, screen, F(2), F(3) / 100f, true, a.Length > 4, CanErase, IsEraseLocked);
        foreach (var h in hits)
        {
            foreach (int t in h.Triangles) { if (a.Length > 4) h.Part.Erased.Remove(t); else h.Part.Erased.Add(t); }
            _model.UploadErased(h.Part);
            SaveErase(h.Part);
            Console.WriteLine($"erase: {h.Part.Label} {h.Triangles.Count} triangles (now {h.Part.Erased.Count})");
        }
        if (Environment.GetEnvironmentVariable("SF6_ERASE_DUMP") is { } dump && _vfs is not null)
        {
            var log = new List<string>();
            foreach (var (path, data) in ErasedMeshFiles(_vfs, log))
            {
                var file = Path.Combine(dump, path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, data);
            }
            foreach (var l in log) Console.WriteLine("dump: " + l);
        }
    }
}
