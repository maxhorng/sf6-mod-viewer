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
