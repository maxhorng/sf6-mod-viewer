using System.Numerics;
using ImGuiNET;
using SF6Viewer.App.Editing;
using SF6Viewer.App.Ui;

namespace SF6Viewer.App;

/// <summary>Tools tab: the game file fingerprint (see <see cref="GameFingerprint"/>): what the last SF6 update changed,
/// and which mods replace those files</summary>
public sealed partial class ViewerApp
{
    private Task? _fpTask;
    private string? _fpStampSeen;
    private (GameFingerprint.Snapshot? cur, GameFingerprint.Snapshot? prev, GameFingerprint.Change? change)? _fpInfo;
    private Task<List<GameFingerprint.ModHit>>? _fpCheck;
    private List<GameFingerprint.ModHit>? _fpHits;
    private int _fpChecked;
    private bool _fpAllMods;

    /// <summary>Records the fingerprint in the background when the official paks are new or changed (at game open / F5)</summary>
    private void UpdateFingerprint()
    {
        if (_vfs is null || _fpTask is { IsCompleted: false }) return;
        var vfs = _vfs;
        string stamp;
        try { stamp = GameFingerprint.StampOf(vfs); } catch { return; }
        if (stamp == _fpStampSeen) return;
        _fpStampSeen = stamp;
        _fpTask = Task.Run(() =>
        {
            try
            {
                if (GameFingerprint.Update(vfs)) _status = Loc.T("The game was updated: Tools > Game file fingerprint shows what changed.");
            }
            catch (Exception ex) { _status = Loc.F("Could not record the game file fingerprint: {0}", ex.Message); }
            _fpInfo = null;
        });
    }

    private void DrawFingerprint()
    {
        if (_vfs is null) return;
        UpdateFingerprint();
        ImGui.SeparatorText(Loc.T("Game file fingerprint"));
        if (_fpTask is { IsCompleted: false }) { ImGui.TextDisabled(Loc.T("Recording the game files...")); return; }
        if (_fpInfo is null)
        {
            var cur = GameFingerprint.Load(GameFingerprint.CurrentPath);
            var prev = GameFingerprint.Load(GameFingerprint.PreviousPath);
            _fpInfo = (cur, prev, cur is not null && prev is not null ? GameFingerprint.Compare(prev, cur) : null);
        }
        var (c, p, change) = _fpInfo.Value;
        ImGui.PushTextWrapPos(0);
        if (c is null) { ImGui.TextDisabled(Loc.T("Not recorded yet.")); ImGui.PopTextWrapPos(); return; }
        ImGui.TextColored(Theme.TextDim, Loc.F("Recorded {0}: {1:N0} game files.", c.TakenUtc.ToLocalTime().ToString("g"), c.Files.Count));
        if (p is null || change is null)
        {
            ImGui.TextColored(Theme.TextDim, Loc.T("After the next SF6 update, this shows which game files Capcom changed and which of your mods replace them. Nothing to do: it is recorded by itself when the viewer opens the game."));
            ImGui.PopTextWrapPos();
            return;
        }
        ImGui.TextColored(change.Changed.Count > 0 ? Theme.Warn : Theme.Mod,
            Loc.F("Game update (since {0}): {1:N0} files changed, {2:N0} new, {3:N0} removed.", p.TakenUtc.ToLocalTime().ToString("g"), change.Changed.Count, change.Added.Count, change.Removed.Count));
        ImGui.PopTextWrapPos();

        ImGui.Checkbox(Loc.T("Also every mod in Fluffy's Mods folder (slower)") + "##fpall", ref _fpAllMods);
        string? fluffy = ModPatch.FluffyGameDir(_settings.FluffyFolder);
        ImGui.BeginDisabled(_fpCheck is not null || fluffy is null);
        if (ImGui.Button(Loc.T("Which mods does it affect?") + "##fpcheck", new Vector2(-1, 0)))
        {
            var marker = ModPatch.ReadMarker(_vfs.GameRoot);
            var inPak = new HashSet<string>(marker?.Mods ?? [], StringComparer.OrdinalIgnoreCase);
            var ticked = new HashSet<string>(_settings.ModPakOn, StringComparer.OrdinalIgnoreCase);
            bool all = _fpAllMods;
            _fpCheck = Task.Run(() =>
            {
                var mods = ModPatch.List(fluffy!).Where(m => all || m.Installed || inPak.Contains(m.Name) || ticked.Contains(m.Name)).ToList();
                _fpChecked = mods.Count;
                var lists = mods.Select(m =>
                {
                    try { return (m.Name, (IEnumerable<string>)ModPatch.GamePaths(m)); }
                    catch { return (m.Name, Enumerable.Empty<string>()); }
                });
                return GameFingerprint.ModsHit(change, lists);
            });
        }
        ImGui.EndDisabled();
        if (fluffy is null) ImGui.TextDisabled(Loc.T("Choose Fluffy's folder above first."));
        if (_fpCheck is { IsCompleted: true })
        {
            _fpHits = _fpCheck.IsCompletedSuccessfully ? _fpCheck.Result : [];
            if (_fpCheck.IsFaulted) _status = _fpCheck.Exception?.GetBaseException().Message ?? "";
            _fpCheck = null;
        }
        if (_fpCheck is not null) ImGui.TextDisabled(Loc.T("Checking the mods..."));
        else if (_fpHits is not null)
        {
            ImGui.PushTextWrapPos(0);
            if (_fpHits.Count == 0) ImGui.TextColored(Theme.Mod, Loc.F("None of the {0} mods checked replaces a file the update changed.", _fpChecked));
            else
            {
                ImGui.TextColored(Theme.Warn, Loc.F("{0} of {1} mods replace files the update changed. Their copies of those files are from before the update: if such a mod looks wrong in game, it needs an update from its author (or a new export from this viewer).", _fpHits.Count, _fpChecked));
                foreach (var h in _fpHits)
                {
                    if (!ImGui.TreeNode(Loc.F("{0} ({1} changed, {2} no longer in the game)", h.Mod, h.Changed.Count, h.Removed.Count) + "##fph" + h.Mod)) continue;
                    foreach (var f in h.Changed.Take(30)) ImGui.BulletText(f);
                    foreach (var f in h.Removed.Take(10)) ImGui.TextDisabled("- " + f);
                    ImGui.TreePop();
                }
            }
            ImGui.PopTextWrapPos();
        }
    }
}
