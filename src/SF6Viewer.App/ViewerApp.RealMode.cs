using System.Numerics;
using ImGuiNET;
using SF6Viewer.App.Editing;
using SF6Viewer.App.RealMode;
using SF6Viewer.App.Rendering;
using SF6Viewer.App.Ui;
using SF6Viewer.Formats.Rsz;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App;

/// <summary>Real mode: the button that opens the costume in the game itself, and what keeps the game on the same costume, color and move.</summary>
public sealed partial class ViewerApp
{
    private Task? _realTask;
    private string _realText = "";
    private bool _realFailed, _realAsk, _realActive;
    private DateTime _realPolled, _realChanged;
    private string _realSent = "", _realSeen = "";
    private RealModeMove? _realMotionSent;
    private RealModeFiles? _realFiles;
    private int _realCostume;

    /// <summary>Changes with every edit of this run</summary>
    private int RealModeEdits => _edits.Revision + _erase.Revision + _paintStore.Revision + _bodyShapeRevision;
    private int _realEditsSent, _realEditsSeen;

    private static float RealModeCardHeight => 46 * Theme.Scale;

    /// <summary>What real mode had to work around: the same mod would hang the normal game</summary>
    private string RealModeWarnings
    {
        get
        {
            if (_realFiles is not { } f || _realTask is not null) return "";
            var s = "";
            if (f.MissingTextures.Count > 0) s += Loc.F("{0} textures this mod uses are neither in the mod nor in the game ({1}). In the normal game this costume would load forever. The in-game view shows the closest texture of the game instead. The mod may need a second mod with the textures.", f.MissingTextures.Count, Path.GetFileName(f.MissingTextures.First())) + "\n\n";
            if (f.Outdated.Count > 0) s += Loc.F("Files from an older version of the game: {0}. In the normal game this costume may never load. \"Repair an older export\" in the Tools tab fixes it.", string.Join(", ", f.Outdated.Take(3).Select(Path.GetFileName))) + "\n\n";
            return s;
        }
    }

    /// <summary>What the game should show; edits are only sent with the button (each one repaints textures)</summary>
    private string RealModeKey => $"{_settings.LastCharacter}|{_settings.LastCostume}|{_settings.LastColor}|{_activeModId}|{_importRoot}|{HasActiveFusion}";

    private void DrawRealModeCard()
    {
        PollRealMode();
        bool busy = _realTask is not null;
        bool enabled = _vfs is not null && _source == Source.Costume && _model.Parts.Count > 0 && _loading is null && !busy;
        var pos = ImGui.GetCursorScreenPos();
        var size = new Vector2(ImGui.GetContentRegionAvail().X, RealModeCardHeight);
        bool clicked = ImGui.InvisibleButton("##realcard", size) && enabled;
        bool hover = ImGui.IsItemHovered() && enabled, active = ImGui.IsItemActive() && enabled;
        if (hover) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        Theme.HelpTip((_realText.Length > 0 ? _realText + "\n\n" : "") + RealModeWarnings + Loc.T("Shows this character in the game itself, in place of the 3D view: Street Fighter 6's own picture and physics, no stage and no menus.\nTurn, move and zoom it as usual. The costume, color, move and your edits follow by themselves.\nTools tab: keep the game in a window of its own, or start it together with the viewer.\nEverything is taken out of the game folder when the game closes."));

        var dl = ImGui.GetWindowDrawList();
        var col = new Vector4(0.16f, 0.50f, 0.36f, 1f);
        var bg = !enabled && !busy ? new Vector4(0.2f, 0.21f, 0.24f, 1f) : active ? col * new Vector4(0.85f, 0.85f, 0.85f, 1f) : hover ? new Vector4(0.21f, 0.60f, 0.44f, 1f) : col;
        dl.AddRectFilled(pos, pos + size, ImGui.GetColorU32(bg), 10);
        dl.AddRectFilled(pos, pos + new Vector2(size.X, size.Y * 0.5f), ImGui.GetColorU32(new Vector4(1, 1, 1, 0.06f)), 10, ImDrawFlags.RoundCornersTop);
        var text = new Vector4(1, 1, 1, enabled || busy ? 1f : 0.45f);
        ImGui.PushFont(Theme.Title);
        var title = Loc.T("In-Game View");
        var tSize = ImGui.CalcTextSize(title);
        dl.AddText(pos + new Vector2(18 * Theme.Scale, (size.Y - tSize.Y) * 0.5f), ImGui.GetColorU32(text), title);
        ImGui.PopFont();
        var sub = _realText.Length > 0 ? _realText : Loc.T("Show it in the game itself");
        float left = tSize.X + 34 * Theme.Scale, room = size.X - left - 16 * Theme.Scale;
        if (ImGui.CalcTextSize(sub).X > room) { while (sub.Length > 1 && ImGui.CalcTextSize(sub + "...").X > room) sub = sub[..^1]; sub += "..."; }
        var sSize = ImGui.CalcTextSize(sub);
        var subCol = _realFailed ? new Vector4(1f, 0.75f, 0.55f, 1f) : text with { W = text.W * 0.85f };
        dl.AddText(pos + new Vector2(size.X - sSize.X - 16 * Theme.Scale, (size.Y - sSize.Y) * 0.5f), ImGui.GetColorU32(subCol), sub);
        if (clicked)
        {
            if (!RealModeHost.GameRunning && RealModeHost.NeedsDownload(_settings.GameRoot)) _realAsk = true;
            else StartRealMode();
        }
    }

    /// <summary>Asked once: real mode needs REFramework, which has to be downloaded</summary>
    private void DrawRealModeConsent()
    {
        if (!_realAsk) return;
        var io = ImGui.GetIO();
        ImGui.SetNextWindowPos(io.DisplaySize * 0.5f, ImGuiCond.Always, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSize(new Vector2(MathF.Min(560 * Theme.Scale, io.DisplaySize.X - 40), 0));
        bool open = true;
        if (ImGui.Begin(Loc.T("In-Game View") + "##realask", ref open, ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoResize))
        {
            ImGui.TextWrapped(Loc.T("The in-game view starts Street Fighter 6 and shows only this character. For that it needs REFramework, the usual mod loader for the game (about 20 MB). It is downloaded once from its official GitHub page and kept in the viewer's folder."));
            ImGui.Spacing();
            ImGui.TextWrapped(Loc.T("While the game runs, REFramework and the costume's files are in the game folder. When the game closes they are removed and your own files are put back. The game stays on the title screen and never goes online."));
            ImGui.Spacing();
            if (ImGui.Button(Loc.T("Download and start") + "##realyes")) { _realAsk = false; StartRealMode(); }
            ImGui.SameLine();
            if (ImGui.Button(Loc.T("Cancel") + "##realno")) _realAsk = false;
        }
        ImGui.End();
        if (!open) _realAsk = false;
    }

    private void PollRealMode()
    {
        if (_realTask is { IsCompleted: true } t)
        {
            _realTask = null;
            if (t.IsFaulted) { _realFailed = true; _realText = t.Exception!.GetBaseException().Message; DebugConsole.Log("Real mode: " + t.Exception.GetBaseException()); }
            else { _realActive = true; _realText = Loc.T("Waiting for the game..."); _realPolled = DateTime.UtcNow; _realStarted = DateTime.UtcNow; }
        }
        if (_settings.RealModeAutoStart && !_realAutoTried && WindowHandle != 0 && !EditorMode && !PetMode && _model.Parts.Count > 0 && _loading is null)
        {
            _realAutoTried = true;
            if (!RealModeHost.GameRunning && !RealModeHost.NeedsDownload(_settings.GameRoot)) StartRealMode();
        }
        if (!_realActive || _realTask is not null) return;
        if ((DateTime.UtcNow - _realPolled).TotalMilliseconds < 400) return;
        _realPolled = DateTime.UtcNow;
        var root = _settings.GameRoot;
        if (!RealModeHost.GameRunning)
        {
            // starting through Steam takes a moment
            if (_realRan || (DateTime.UtcNow - _realStarted).TotalMinutes > 5) { _realActive = _realRan = false; _realText = ""; _realSent = ""; _realMotionSent = null; _realFiles = null; }
            return;
        }
        _realRan = true;
        var (state, info) = RealModeHost.Status(root) ?? ("", "");
        _realFailed = state == "error" || state == "shown" && RealModeWarnings.Length > 0;
        _realText = state switch
        {
            "shown" => RealModeWarnings.Length > 0 ? Loc.T("Shown, but this mod has a problem (point here)") : Loc.T("Shown in the game"),
            "error" => Loc.F("The game couldn't show it: {0}", info),
            "" => Loc.T("The game is starting..."),
            _ => Loc.T("Loading in the game..."),
        };
        if (_loading is not null || FusionBusy) return;
        var key = RealModeKey;
        if (key != _realSeen) { _realSeen = key; _realChanged = DateTime.UtcNow; }
        if (key != _realSent)
        {
            if ((DateTime.UtcNow - _realChanged).TotalMilliseconds > 700 && _source == Source.Costume) StartRealMode();
            return;
        }
        // Edits: a moment after the last one (each repaints textures, so not while a slider moves)
        if (RealModeEdits != _realEditsSeen) { _realEditsSeen = RealModeEdits; _realChanged = DateTime.UtcNow; }
        if (_realEditsSeen != _realEditsSent)
        {
            if ((DateTime.UtcNow - _realChanged).TotalMilliseconds > 600 && !ImGui.IsMouseDown(ImGuiMouseButton.Left) && !BrushMode && !Exporting) StartRealMode();
            return;
        }
        if (state == "shown" && _realFiles is { } f && RealModeMotion(f) is { } move && move != _realMotionSent)
        {
            _realMotionSent = move;
            RealModeHost.WriteMotion(root, move);
        }
    }
    private DateTime _realStarted;
    private bool _realRan, _realAutoTried;

    private RealModeMove RealModeMotion(RealModeFiles f)
    {
        var face = _anim.FaceClip;
        return _anim is { Enabled: true, Clip.MotionId: >= 0 and var id, MotlistPath: { } list }
            ? new(f.BankOf(list), id, face?.Bank ?? 0, face?.MotionId ?? -1) : new(0, 0, face?.Bank ?? 0, face?.MotionId ?? -1);
    }

    private Queue<string>? _realTest;
    private DateTime _realTestAt;
    private int _realAskFrames;

    /// <summary>Tests (--uishot with SF6_UI_REAL="costume=16:2;show;anim=label:clip;..."): the steps one after another, each
    /// left on screen for 6 seconds once the game shows it. True when all are done.</summary>
    public bool RealModeForTest()
    {
        if (Environment.GetEnvironmentVariable("SF6_UI_REAL") is not { } spec) return true;
        if (spec == "ask") { _realAsk = true; return ++_realAskFrames > 5; }   // the window before the first download
        _realTest ??= new(spec.Split(';'));
        bool settled = !_realActive && _realTask is null || _realTask is null && _realSent == RealModeKey && RealModeHost.Status(_settings.GameRoot)?.state == "shown" || _realFailed;
        if (!settled) { _realTestAt = default; return false; }
        if (_realTestAt == default) { _realTestAt = DateTime.UtcNow; return false; }
        if ((DateTime.UtcNow - _realTestAt).TotalSeconds < 6) return false;
        Console.WriteLine($"{DateTime.Now:mm:ss.f} covers={RealCovers} taller={_realTaller} holes={string.Join(' ', _realHoles.Select(h => $"{h.L},{h.T},{h.R},{h.B}"))} now: {_realText} | {RealModeWarnings.ReplaceLineEndings(" ")} | {_realMotionSent}");
        _realTestAt = default;
        if (!_realTest.TryDequeue(out var step)) return true;
        Console.WriteLine("step: " + step);
        if (step == "show") StartRealMode();
        else if (step.Split('=') is ["costume", var c] && c.Split(':') is [var a, var b]) SelectCostume(int.Parse(a), int.Parse(b), 1);
        else if (step.Split('=') is ["cam", var v] && v.Split(':') is [var yaw, var pitch, var dist]) (Camera.Yaw, Camera.Pitch, Camera.Distance) = (float.Parse(yaw), float.Parse(pitch), float.Parse(dist));
        else if (step.Split('=') is ["tint", var t] && t.Split(':') is [var r, var g, var b2] && _model.Edits is { } ed)   // every material: an edit made while the game runs
        {
            foreach (var part in _model.Parts) foreach (var mat in part.Draws.Select(d => d.mat).Distinct()) ed[MaterialEditStore.MaterialKey(part.Label, mat.Name)] = new MaterialEdit { Srgb = new(float.Parse(r), float.Parse(g), float.Parse(b2)), Amount = 1 };
            _edits.MarkChanged();
        }
        else if (step.Split('=') is ["view", var w]) _realViewWanted = w == "game";
        else if (step.Split('=') is ["anim", var m] && m.Split(':') is [var label, var clip]) SetAnimationForSnapshot(label, int.Parse(clip), 0);
        return false;
    }

    private void StartRealMode()
    {
        if (_vfs is null || ActiveVfs is not { } vfs || _realTask is not null || Exporting) return;
        _realFailed = false;
        _realText = Loc.T("Preparing...");
        _realSent = _realSeen = RealModeKey;
        _realEditsSent = _realEditsSeen = RealModeEdits;
        if (!_realActive) _realViewWanted = true;
        if (_gameWindow?.Attached != true) _realTake = true;
        _realShown = false;
        int ch = _settings.LastCharacter, co = _settings.LastCostume, color = Math.Max(_settings.LastColor, 1);
        var root = _settings.GameRoot;
        var log = new List<string>();

        // Everything changed in the viewer goes over the costume's files in memory
        var files = new Dictionary<string, byte[]>(_fusionMemory ?? [], StringComparer.OrdinalIgnoreCase);
        var meshes = ErasedMeshFiles(vfs, log);
        AddBodyShapedMeshFiles(vfs, meshes, log);
        foreach (var (p, d) in meshes) files[p] = d;
        var edits = (_model.Edits ?? []).ToDictionary(kv => kv.Key, kv => kv.Value.Clone());
        var paint = PaintForExport();
        var presets = _edits.AllPresetColors(ch, co, _activeModId);
        bool fused = HasActiveFusion;
        int show = fused && _fusionRequiredSlot is int slot ? slot : co;
        ExportRequest? export = fused || edits.Count > 0 || paint.Count > 0 || presets.Count > 0
            ? new ExportRequest(vfs, ch, co, _settings.LastColor >= 0 ? CostumeColorPreset.PresetPath(ch, co, _settings.LastColor) : null, edits, "", "real", "", "", null, fused, ExportFormat.Folder,
                fused && show != co ? show : null, presets, HasFusion: fused, FusionRequiredSlot: _fusionRequiredSlot, FusionSlotLockError: _fusionSlotLockError, FusionPartNumber: _fusionPartNumber,
                HasMeshEdits: meshes.Count > 0, Paint: paint, FolderOnly: true)
            : null;
        var baseVfs = _vfs;
        void Say(string s) => _realText = s;

        _realCostume = show;
        _realTask = Task.Run(() =>
        {
            GameFileSystem? before = null, after = null;
            var tmp = Path.Combine(Path.GetTempPath(), $"sf6mv_real_{Environment.ProcessId}");
            // (called while the game starts, which takes longer than most edits)
            RealModeFiles Collect(Func<string, bool> w)
            {
                before = files.Count > 0 ? baseVfs.CreateMemoryView(files) : null;
                var use = before ?? vfs;
                if (export is not null)
                {
                    Say(Loc.T("Applying your edits..."));
                    var res = RecolorExporter.Run(export with { Vfs = use, OutputFolder = tmp }, _ => { });
                    if (!res.Ok || res.ModFolder is null) throw new InvalidOperationException(res.Log.LastOrDefault() ?? Loc.T("The edits couldn't be applied"));
                    foreach (var f in Directory.EnumerateFiles(Path.Combine(res.ModFolder, "natives"), "*", SearchOption.AllDirectories))
                        files[Path.GetRelativePath(res.ModFolder, f).Replace('\\', '/')] = File.ReadAllBytes(f);
                    use = after = baseVfs.CreateMemoryView(files);
                }
                return RealModeFiles.Collect(use, ch, show, w);
            }
            try
            {
                RealModeHost.Show(root, w => _realFiles = Collect(w),
                    f =>
                    {
                        var move = RealModeMotion(f);
                        _realMotionSent = move;
                        return new(f.Scene, ch, show, color, move);
                    }, Say);
                _realFiles = _realFiles is { } rf ? rf with { Files = [] } : null;   // only the list of moves is needed from here on
            }
            finally
            {
                after?.Dispose();
                before?.Dispose();
                try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
            }
        });
    }
}
