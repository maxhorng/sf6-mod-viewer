using System.Numerics;
using ImGuiNET;
using SF6Viewer.App.Editing;
using SF6Viewer.App.Ui;

namespace SF6Viewer.App;

/// <summary>Tools tab: the mods in one patch pak of their own, for when a game update (or Steam's file check) undid
/// Fluffy's pak edits (see <see cref="ModPatch"/>)</summary>
public sealed partial class ViewerApp
{
    private List<ModPatch.ModItem>? _modList;
    private string? _modListFor;
    private DateTime _modListIni;
    private Task<string?>? _fluffyFind;
    private Task<string?>? _fluffyPick;
    private Task<string>? _modPakTask;
    private CancellationTokenSource? _modPakCancel;
    private double _modPakProgress;
    private string _modPakFilter = "";
    private readonly List<string> _modPakLog = [];
    private readonly Dictionary<string, List<string>> _modOptionNames = [];

    private void DrawModPatch()
    {
        ImGui.SeparatorText(Loc.T("Mods after a game update (without Fluffy)"));
        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(Theme.TextDim, Loc.T("A game update or Steam's \"Verify integrity\" puts the game's own pak back, and mods installed with Fluffy stop working (sometimes original models go missing too). This puts the mods into one extra pak the game reads over its own files. Nothing of the game is changed; \"Remove\" brings it back as it was."));
        ImGui.PopTextWrapPos();

        // Fluffy's folder: remembered, else looked for once
        if (_fluffyPick is { IsCompleted: true } fp)
        {
            if (fp.IsCompletedSuccessfully && ModPatch.FluffyGameDir(fp.Result) is { } g) { _settings.FluffyFolder = g; _settings.Save(); _modList = null; }
            else if (fp.IsCompletedSuccessfully && fp.Result is not null) _status = Loc.T("No installed.ini or Mods folder there: pick Fluffy Mod Manager's folder.");
            _fluffyPick = null;
        }
        if (_fluffyFind is { IsCompleted: true } ff)
        {
            if (ff.IsCompletedSuccessfully && ff.Result is { } g) { _settings.FluffyFolder = g; _settings.Save(); _modList = null; }
            _fluffyFind = null;
        }
        string? fluffy = ModPatch.FluffyGameDir(_settings.FluffyFolder);
        if (fluffy is null && _fluffyFind is null && _settings.FluffyFolder.Length == 0) { _settings.FluffyFolder = "-"; _fluffyFind = Task.Run(ModPatch.FindFluffy); }
        ImGui.TextDisabled(fluffy is not null ? Loc.F("Fluffy: {0}", fluffy) : _fluffyFind is not null ? Loc.T("Looking for Fluffy Mod Manager...") : Loc.T("Fluffy Mod Manager's folder wasn't found."));
        if (ImGui.Button(Loc.T("Choose Fluffy's folder...") + "##fluffypick", new Vector2(-1, 0)) && _fluffyPick is null)
            _fluffyPick = Dialogs.PickFolder(Loc.T("Fluffy Mod Manager's folder"), fluffy);
        if (fluffy is null || _vfs is null) return;

        var iniTime = File.GetLastWriteTimeUtc(Path.Combine(fluffy, "installed.ini"));   // Fluffy changed its mods: list again
        if (_modList is null || _modListFor != fluffy || _modListIni != iniTime)
        {
            _modListIni = iniTime;
            try { _modList = ModPatch.List(fluffy); } catch (Exception ex) { _modList = []; _status = ex.Message; }
            _modListFor = fluffy;
        }
        bool busy = _modPakTask is not null;
        var marker = ModPatch.ReadMarker(_vfs.GameRoot);
        if (marker is not null)
        {
            ImGui.TextColored(Theme.Mod, Loc.F("Mod pak in use: {0} ({1} mods, {2})", marker.Pak, marker.Mods.Count, marker.BuiltUtc.ToLocalTime().ToString("g")));
            var ini = Path.Combine(fluffy, "installed.ini");
            if (File.Exists(ini) && File.GetLastWriteTimeUtc(ini) > marker.BuiltUtc)
            {
                ImGui.PushTextWrapPos(0);
                ImGui.TextColored(Theme.Warn, Loc.T("Mods were changed in Fluffy after this pak was made: press \"Put the mods in\" again (the pak wins over Fluffy)."));
                ImGui.PopTextWrapPos();
            }
        }

        // The list: Fluffy's installed mods (on unless unticked), then the rest of its Mods folder (off unless ticked)
        int on = _modList.Count(IsModOn);
        if (ImGui.TreeNodeEx(Loc.F("Mods ({0} of {1} on)", on, _modList.Count) + "##modpaklist", ImGuiTreeNodeFlags.DefaultOpen))
        {
            ImGui.BeginDisabled(busy);
            ImGui.TextDisabled(Loc.T("Installed in Fluffy:"));
            foreach (var m in _modList.Where(m => m.Installed)) DrawModCheck(m);
            var others = _modList.Where(m => !m.Installed).ToList();
            // Mods only in Fluffy's Mods folder: the ticked ones always show; the rest behind a closed node with a search
            foreach (var m in others.Where(IsModOn)) DrawModCheck(m);
            if (others.Count > 0 && ImGui.TreeNode(Loc.F("Add from Fluffy's Mods folder ({0})", others.Count) + "##modpakothers"))
            {
                ImGui.SetNextItemWidth(-1);
                ImGui.InputTextWithHint("##modpakfilter", Loc.T("Search"), ref _modPakFilter, 256);
                int shown = 0;
                foreach (var m in others)
                {
                    if (IsModOn(m) || (_modPakFilter.Length > 0 && !m.Name.Contains(_modPakFilter, StringComparison.OrdinalIgnoreCase))) continue;
                    if (++shown > 200) { ImGui.TextDisabled(Loc.T("...type in the search box to find more")); break; }
                    DrawModCheck(m);
                }
                ImGui.TreePop();
            }
            ImGui.EndDisabled();
            ImGui.TreePop();
        }

        float w = ImGui.GetContentRegionAvail().X, sp = ImGui.GetStyle().ItemSpacing.X, half = (w - sp) / 2;
        ImGui.BeginDisabled(busy || on == 0);
        if (Theme.PrimaryButton(Loc.T("Put the mods in") + "##modpakbuild", new Vector2(half, 32)))
        {
            var mods = _modList.Where(IsModOn).ToList();
            var opts = new Dictionary<string, int>(_settings.ModPakOptions);
            string root = _vfs.GameRoot;
            lock (_modPakLog) _modPakLog.Clear();
            _modPakProgress = 0;
            _modPakCancel = new CancellationTokenSource();
            var ct = _modPakCancel.Token;
            void Log(string s) { lock (_modPakLog) _modPakLog.Add(s); }
            _modPakTask = Task.Run(() => ModPatch.Build(root, mods, opts, Log, p => _modPakProgress = p, ct), ct);
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(busy || marker is null);
        if (ImGui.Button(Loc.T("Remove") + "##modpakremove", new Vector2(half, 32)))
        {
            try
            {
                ModPatch.Remove(_vfs.GameRoot);
                lock (_modPakLog) { _modPakLog.Clear(); _modPakLog.Add(Loc.T("The mod pak was removed: the game reads its own files (and Fluffy's) again.")); }
                Reload();
            }
            catch (Exception ex) { lock (_modPakLog) _modPakLog.Add(Loc.F("Could not remove it: {0} (close the game first)", ex.Message)); }
        }
        ImGui.EndDisabled();
        Theme.HelpTip(Loc.T("Make it again after you change mods in Fluffy. Close the game first. Fluffy can stay as it is; this pak simply wins over it."));

        if (_modPakTask is not null)
        {
            ImGui.ProgressBar((float)_modPakProgress, new Vector2(-1, 0));
            if (ImGui.Button(Loc.T("Cancel") + "##modpakcancel", new Vector2(-1, 0))) _modPakCancel?.Cancel();
            if (_modPakTask.IsCompleted)
            {
                string msg = _modPakTask.IsCompletedSuccessfully ? _modPakTask.Result
                    : _modPakTask.IsCanceled ? Loc.T("Cancelled.")
                    : Loc.F("Failed: {0}", _modPakTask.Exception?.GetBaseException().Message ?? "");
                lock (_modPakLog) _modPakLog.Add(msg);
                _modPakTask = null;
                Reload();

            }
        }
        lock (_modPakLog)
            if (_modPakLog.Count > 0)
            {
                ImGui.PushTextWrapPos(0);
                foreach (var line in _modPakLog.TakeLast(busy ? 4 : 12)) ImGui.TextColored(Theme.TextDim, line);
                ImGui.PopTextWrapPos();
            }
    }

    private void DrawModCheck(ModPatch.ModItem m)
    {
        bool v = IsModOn(m);
        if (ImGui.Checkbox(m.Name + "##mp" + m.Name, ref v))
        {
            var (add, rem) = m.Installed ? (_settings.ModPakOff, _settings.ModPakOn) : (_settings.ModPakOn, _settings.ModPakOff);
            if (m.Installed ? !v : v) { if (!add.Contains(m.Name)) add.Add(m.Name); } else add.Remove(m.Name);
            rem.Remove(m.Name);
            _settings.Save();
        }
        if (!m.Installed && v && m.Source is not null) DrawModOption(m);
    }

    private bool IsModOn(ModPatch.ModItem m) =>
        m.Installed ? !_settings.ModPakOff.Contains(m.Name) : _settings.ModPakOn.Contains(m.Name);

    /// <summary>A Mods-folder mod with several option folders: which one goes in</summary>
    private void DrawModOption(ModPatch.ModItem m)
    {
        if (!_modOptionNames.TryGetValue(m.Name, out var names))
        {
            names = [];
            try
            {
                if (Directory.Exists(m.Source))
                    names = ModPatch.Options(m.Source!).Select(d => Path.GetRelativePath(m.Source!, d)).ToList();
            }
            catch { }
            _modOptionNames[m.Name] = names;
        }
        if (names.Count < 2) return;   // archives are unpacked when the pak is made; their first option goes in
        int cur = Math.Clamp(_settings.ModPakOptions.GetValueOrDefault(m.Name), 0, names.Count - 1);
        ImGui.Indent();
        ImGui.SetNextItemWidth(-1);
        if (ImGui.Combo("##mpopt" + m.Name, ref cur, names.ToArray(), names.Count)) { _settings.ModPakOptions[m.Name] = cur; _settings.Save(); }
        ImGui.Unindent();
    }
}
