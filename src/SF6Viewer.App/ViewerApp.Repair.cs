using System.Numerics;
using ImGuiNET;
using SF6Viewer.App.Editing;
using SF6Viewer.App.Ui;

namespace SF6Viewer.App;

/// <summary>Tools tab: repairs mods exported before the Havok cloth fix, one or a whole folder of them (see <see cref="ExportRepair"/>)</summary>
public sealed partial class ViewerApp
{
    private Task<string?>? _repairPick;
    private bool _repairPickMany;
    private Task<string>? _repairTask;
    private CancellationTokenSource? _repairCancel;
    private double _repairProgress;
    private readonly List<string> _repairLog = [];
    private readonly List<string> _repairMade = [];   // the "(fixed)" zips of the last run
    private (Vector2 Min, Vector2 Max, bool Open) _toolsTab;   // the Tools tab header, for the hint bubble
    private bool _scrollToRepair;

    /// <summary>A small speech bubble under the Tools tab: mods that black-screen after a game update can be repaired
    /// there. Shown until it is closed or the repair section has been on screen.</summary>
    private void DrawRepairHint()
    {
        if (_settings.RepairHintSeen || _vfs is null || _toolsTab.Open || _toolsTab.Max.X <= 0) return;
        float s = Theme.Scale, tip = 9 * s;
        float panelW = PanelW(ImGui.GetIO().DisplaySize.X);
        float w = MathF.Min(300 * s, panelW - 16 * s);
        float cx = (_toolsTab.Min.X + _toolsTab.Max.X) / 2;
        float x = Math.Clamp(cx - w * 0.75f, 8 * s, MathF.Max(8 * s, panelW - w - 8 * s));
        ImGui.SetNextWindowPos(new Vector2(x, _toolsTab.Max.Y + tip));
        ImGui.SetNextWindowSize(new Vector2(w, 0));
        var bg = new Vector4(0.13f, 0.14f, 0.17f, 1f);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, bg);
        ImGui.PushStyleColor(ImGuiCol.Border, Theme.Accent);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 10 * s);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 1.5f * s);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(12, 10) * s);
        if (ImGui.Begin("##repairhint", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings
                                        | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoMove))
        {
            // the tail pointing up at the tab
            var dl = ImGui.GetWindowDrawList();
            var top = ImGui.GetWindowPos().Y;
            dl.PushClipRectFullScreen();
            var a = new Vector2(cx - tip, top + 1.5f * s); var b = new Vector2(cx + tip, top + 1.5f * s); var c = new Vector2(cx, top - tip + 1);
            dl.AddTriangleFilled(a, b, c, ImGui.GetColorU32(bg));
            dl.AddLine(a, c, ImGui.GetColorU32(Theme.Accent), 1.5f * s);
            dl.AddLine(c, b, ImGui.GetColorU32(Theme.Accent), 1.5f * s);
            dl.PopClipRect();

            ImGui.PushTextWrapPos(0);
            ImGui.TextColored(Theme.Accent, Loc.T("Mods black-screen after a game update?"));
            ImGui.TextUnformatted(Loc.T("The Tools tab can repair them, every mod in Fluffy's Mods folder in one click."));
            ImGui.PopTextWrapPos();
            ImGui.Spacing();
            if (Theme.PrimaryButton(Loc.T("Show me") + "##hintgo", new Vector2(0, 0)))
            { _pendingTab = "tools"; _scrollToRepair = true; CloseRepairHint(); }
            ImGui.SameLine();
            if (ImGui.Button(Loc.T("Got it") + "##hintok")) CloseRepairHint();
        }
        ImGui.End();
        ImGui.PopStyleVar(3);
        ImGui.PopStyleColor(2);
    }

    private void CloseRepairHint()
    {
        if (_settings.RepairHintSeen) return;
        _settings.RepairHintSeen = true;
        _settings.Save();
    }

    private void DrawExportRepair()
    {
        if (_vfs is null) return;
        ImGui.SeparatorText(Loc.T("Repair an older export"));
        if (_scrollToRepair || Environment.GetEnvironmentVariable("SF6_UI_REPAIR") is not null) { ImGui.SetScrollHereY(0); _scrollToRepair = false; }   // the hint bubble's "Show me"; tests (--uishot tools)
        if (ImGui.IsItemVisible() && Environment.GetEnvironmentVariable("SF6_UI_REPAIR") is null) CloseRepairHint();   // seen: the bubble isn't needed any more
        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(Theme.TextDim, Loc.T("Fixes three things that make a mod black-screen or break in game: scene / user / prefab files made before an SF6 update (their class versions no longer match the game), and meshes rebuilt by Outfit Fusion in an older version of this viewer with the costume's Havok cloth still on, and materials that use textures neither the mod nor the game has (the game then loads forever). This checks a mod and, if it needs it, makes a repaired copy named \"(fixed)\" (folder and zip for Fluffy) in the export folder. The mod you pick is not changed."));
        ImGui.PopTextWrapPos();

        bool busy = _repairPick is not null || _repairTask is not null;
        float w = ImGui.GetContentRegionAvail().X, sp = ImGui.GetStyle().ItemSpacing.X, half = (w - sp) / 2;
        ImGui.BeginDisabled(busy);
        if (ImGui.Button(Loc.T("Choose a mod zip...") + "##repairzip", new Vector2(half, 0)))
        { _repairPickMany = false; _repairPick = Dialogs.PickFile(Loc.T("The mod to repair"), ModArchive.Filter); }
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("Choose a mod folder...") + "##repairdir", new Vector2(half, 0)))
        { _repairPickMany = false; _repairPick = Dialogs.PickFolder(Loc.T("The mod to repair"), Directory.Exists(_exportDir) ? _exportDir : null); }
        if (ImGui.Button(Loc.T("Repair every mod in a folder...") + "##repairmany", new Vector2(-1, 0)))
        { _repairPickMany = true; _repairPick = Dialogs.PickFolder(Loc.T("The folder with the mods to repair"), Directory.Exists(_exportDir) ? _exportDir : null); }
        string? fluffyMods = ModPatch.FluffyGameDir(_settings.FluffyFolder) is { } fl && Directory.Exists(Path.Combine(fl, "Mods")) ? Path.Combine(fl, "Mods") : null;
        if (fluffyMods is not null && Theme.PrimaryButton(Loc.T("Repair every mod in Fluffy's Mods folder") + "##repairfluffy", new Vector2(-1, 0)))
            StartRepair(fluffyMods, many: true);
        ImGui.EndDisabled();
        Theme.HelpTip(Loc.T("Every mod in the folder is checked (zips, .rar, .7z and mod folders); only the ones that need it get a \"(fixed)\" copy. A mod already repaired earlier is skipped."));

        if (_repairPick is { IsCompleted: true } pick)
        {
            _repairPick = null;
            if (pick.IsCompletedSuccessfully && pick.Result is { } src) StartRepair(src, _repairPickMany);
        }
        if (_repairTask is not null)
        {
            ImGui.ProgressBar((float)_repairProgress, new Vector2(-1, 0));
            if (ImGui.Button(Loc.T("Cancel") + "##repaircancel", new Vector2(-1, 0))) _repairCancel?.Cancel();
            if (_repairTask.IsCompleted)
            {
                string msg = _repairTask.IsCompletedSuccessfully ? _repairTask.Result
                    : _repairTask.IsCanceled ? Loc.T("Cancelled.")
                    : Loc.F("Failed: {0}", _repairTask.Exception?.GetBaseException().Message ?? "");
                if (msg.Length > 0) lock (_repairLog) _repairLog.Add(msg);
                _repairTask = null;
            }
        }

        lock (_repairLog)
            if (_repairLog.Count > 0)
            {
                ImGui.PushTextWrapPos(0);
                foreach (var line in _repairLog.TakeLast(_repairTask is not null ? 6 : 14)) ImGui.TextColored(Theme.TextDim, line);
                ImGui.PopTextWrapPos();
            }
        int made;
        lock (_repairMade) made = _repairMade.Count;
        if (_repairTask is null && made > 0)
        {
            ImGui.PushTextWrapPos(0);
            ImGui.TextColored(Theme.Mod, Loc.T("Install the \"(fixed)\" zip in Fluffy in place of the old mod (uninstall the old one first), and try it in game."));
            ImGui.PopTextWrapPos();
            if (ImGui.Button(Loc.T("Open the folder") + "##repairopen", new Vector2(-1, 0))) Dialogs.Reveal(_exportDir);
        }
    }

    /// <summary>Repairs one mod, or (<paramref name="many"/>) every mod in a folder, in the background</summary>
    private void StartRepair(string source, bool many)
    {
        if (_vfs is null) return;
        var vfs = _vfs;
        string outDir = _exportDir;
        lock (_repairLog) _repairLog.Clear();
        lock (_repairMade) _repairMade.Clear();
        _repairProgress = 0;
        _repairCancel = new CancellationTokenSource();
        var ct = _repairCancel.Token;
        void Log(string s) { lock (_repairLog) _repairLog.Add(s); }
        void Made(ExportRepair.Result r) { if (r is { Repaired: true, Zip: { } z }) lock (_repairMade) _repairMade.Add(z); }

        if (!many)
        {
            Log(Loc.F("Checking {0}...", Path.GetFileName(source.TrimEnd('/', '\\'))));
            _repairTask = Task.Run(() =>
            {
                var r = ExportRepair.Repair(vfs, source, outDir, Log, Loc.T);
                Made(r);
                _repairProgress = 1;
                return r.Repaired ? Loc.T("Done.") : "";
            }, ct);
            return;
        }

        _repairTask = Task.Run(() =>
        {
            var b = ExportRepair.RepairAll(vfs, source, outDir, Log, Loc.T, p => _repairProgress = p, ct);
            lock (_repairMade) _repairMade.AddRange(b.Zips);
            return Loc.F("Done: {0} mods checked, {1} repaired, {2} repaired earlier, {3} could not be read.", b.Checked, b.Repaired, b.AlreadyDone, b.Failed);
        }, ct);
    }
}
