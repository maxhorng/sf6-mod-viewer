using System.Numerics;
using ImGuiNET;
using SF6Viewer.App.Editing;
using SF6Viewer.App.Ui;

namespace SF6Viewer.App;

/// <summary>Tools tab: repairs a mod exported before the Havok cloth fix (see <see cref="ExportRepair"/>)</summary>
public sealed partial class ViewerApp
{
    private Task<string?>? _repairPick;
    private Task<ExportRepair.Result>? _repairTask;
    private ExportRepair.Result? _repairDone;
    private readonly List<string> _repairLog = [];

    private void DrawExportRepair()
    {
        if (_vfs is null) return;
        ImGui.SeparatorText(Loc.T("Repair an older export"));
        if (Environment.GetEnvironmentVariable("SF6_UI_REPAIR") is not null) ImGui.SetScrollHereY(0);   // tests (--uishot tools): scrolled to here
        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(Theme.TextDim, Loc.T("For a mod made with Outfit Fusion in an older version of this viewer: when the costume has Havok cloth, the rebuilt mesh can make the character not show up or the cloth stretch in game. This checks a mod and, if it needs it, makes a repaired copy named \"(fixed)\" (folder and zip for Fluffy) in the export folder. The mod you pick is not changed."));
        ImGui.PopTextWrapPos();

        bool busy = _repairPick is not null || _repairTask is not null;
        float w = ImGui.GetContentRegionAvail().X, sp = ImGui.GetStyle().ItemSpacing.X, half = (w - sp) / 2;
        ImGui.BeginDisabled(busy);
        if (ImGui.Button(Loc.T("Choose a mod zip...") + "##repairzip", new Vector2(half, 0)))
            _repairPick = Dialogs.PickFile(Loc.T("The mod to repair"), ModArchive.Filter);
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("Choose a mod folder...") + "##repairdir", new Vector2(half, 0)))
            _repairPick = Dialogs.PickFolder(Loc.T("The mod to repair"), Directory.Exists(_exportDir) ? _exportDir : null);
        ImGui.EndDisabled();

        if (_repairPick is { IsCompleted: true } pick)
        {
            _repairPick = null;
            if (pick.IsCompletedSuccessfully && pick.Result is { } src)
            {
                lock (_repairLog) { _repairLog.Clear(); _repairLog.Add(Loc.F("Checking {0}...", Path.GetFileName(src.TrimEnd('/', '\\')))); }
                _repairDone = null;
                var vfs = _vfs;
                string outDir = _exportDir;
                void Log(string s) { lock (_repairLog) _repairLog.Add(s); }
                _repairTask = Task.Run(() => ExportRepair.Repair(vfs, src, outDir, Log, Loc.T));
            }
        }
        if (_repairTask is { IsCompleted: true } t)
        {
            if (t.IsCompletedSuccessfully) _repairDone = t.Result;
            else lock (_repairLog) _repairLog.Add(Loc.F("Failed: {0}", t.Exception?.GetBaseException().Message ?? ""));
            _repairTask = null;
        }
        if (_repairTask is not null) ImGui.TextDisabled(Loc.T("Checking the mod..."));

        lock (_repairLog)
            if (_repairLog.Count > 0)
            {
                ImGui.PushTextWrapPos(0);
                foreach (var line in _repairLog.TakeLast(12)) ImGui.TextColored(Theme.TextDim, line);
                ImGui.PopTextWrapPos();
            }
        if (_repairDone is { Repaired: true, Folder: { } folder })
        {
            ImGui.PushTextWrapPos(0);
            ImGui.TextColored(Theme.Mod, Loc.T("Install the \"(fixed)\" zip in Fluffy in place of the old mod (uninstall the old one first), and try it in game."));
            ImGui.PopTextWrapPos();
            if (ImGui.Button(Loc.T("Open the folder") + "##repairopen", new Vector2(-1, 0))) Dialogs.Reveal(Path.GetDirectoryName(folder)!);
        }
    }
}
