using System.Numerics;
using ImGuiNET;
using SF6Viewer.App.RealMode;
using SF6Viewer.App.Ui;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App;

/// <summary>Real mode inside the viewer: the game's picture takes the place of the 3D view, with the same camera and mouse control (see <see cref="GameWindow"/>)</summary>
public sealed partial class ViewerApp
{
    /// <summary>The window the game's picture goes over (0 in tests)</summary>
    public nint WindowHandle { get; set; }

    private GameWindow? _gameWindow;
    private bool _realViewWanted = true;   // the switch above the view: the game's picture, or the viewer's own
    private bool _realTake;                // the next game window is for this viewer
    private bool _realOnScreen;
    private DateTime _realShownPolled;
    private bool _realShown;
    private string _realCamera = "";
    private float _realTaller = 1;

    private bool RealInside => _settings.RealModeInside && WindowHandle != 0 && (_realActive || _realTask is not null);

    /// <summary>The game's picture covers the 3D view</summary>
    public bool RealCovers => _realOnScreen;

    /// <summary>The switch at the top of the view while real mode runs</summary>
    private void DrawRealBar(float panelW)
    {
        if (!RealInside) return;
        var io = ImGui.GetIO();
        ImGui.SetNextWindowPos(new Vector2(io.DisplaySize.X - 16, 14), ImGuiCond.Always, new Vector2(1, 0));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 0);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(6, 6) * Theme.Scale);
        if (ImGui.Begin("##realbar", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings
                                     | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoMove))
        {
            if (!_realShown || _realTask is not null) { ImGui.AlignTextToFramePadding(); ImGui.TextColored(_realFailed ? Theme.Warn : Theme.TextDim, _realText); ImGui.SameLine(); }
            if (Theme.Chip(Loc.T("Game picture") + "##realgame", _realViewWanted && !BrushMode, Vector2.Zero)) _realViewWanted = true;
            ImGui.SameLine();
            if (Theme.Chip(Loc.T("Viewer picture") + "##realown", !_realViewWanted || BrushMode, Vector2.Zero)) _realViewWanted = false;
            if (ImGui.IsItemHovered() && BrushMode) ImGui.SetTooltip(Loc.T("While erasing or painting the viewer's own picture is shown; the game follows when you stop"));
            ImGui.SameLine();
            if (ImGui.Button(Loc.T("Close the game") + "##realclose")) { _realViewWanted = false; Task.Run(RealModeHost.CloseGame); }
        }
        ImGui.End();
        ImGui.PopStyleVar(3);
    }

    /// <summary>After each frame's interface: keeps the game's window over the 3D view</summary>
    public void PlaceRealView()
    {
        if (!RealInside) { _realOnScreen = false; return; }
        _gameWindow ??= new GameWindow(WindowHandle);
        // (only the game real mode started: a game the user plays has no list of ours in its folder)
        if (_realTake && File.Exists(RealModeManifest.FilePath(_settings.GameRoot)) && _gameWindow.Attach()) (_realTake, _realCamera) = (false, "");
        if (!_gameWindow.Attached) { _realOnScreen = false; return; }

        if ((DateTime.UtcNow - _realShownPolled).TotalMilliseconds > (_realShown ? 250 : 40))
        {
            _realShownPolled = DateTime.UtcNow;
            _realShown = _realTask is null && RealModeHost.ShowsLastRequest(_settings.GameRoot);
        }
        var io = ImGui.GetIO();
        float panelW = PanelW(io.DisplaySize.X);
        var view = new GameWindow.Rect((int)MathF.Ceiling(panelW), 0, (int)io.DisplaySize.X, (int)io.DisplaySize.Y);

        float fov = 2 * MathF.Atan(MathF.Tan(Camera.FovY / 2) * _realTaller * 16 / 9) * 180 / MathF.PI;   // the game's angle is the horizontal one
        var c = $"{Camera.Yaw:R} {Camera.Pitch:R} {Camera.Distance:R} {Camera.Target} {fov:R}";
        if (c != _realCamera && RealModeHost.WriteCamera(_settings.GameRoot, Camera.Yaw, Camera.Pitch, Camera.Distance, Camera.Target, fov)) _realCamera = c;

        bool visible = _realShown && _realViewWanted && !BrushMode && _loading is null;
        _realTaller = _gameWindow.Place(view, visible ? PopupsOver(view) : [], visible);
        _realOnScreen = visible;
    }

    private List<GameWindow.Rect> _realHoles = [];

    /// <summary>Where the viewer's own windows, menus and tooltips are over the 3D view</summary>
    private List<GameWindow.Rect> PopupsOver(GameWindow.Rect view)
    {
        var holes = new List<GameWindow.Rect>();
        var data = ImGui.GetDrawData();
        unsafe { if (data.NativePtr == null || !data.Valid) return _realHoles; }   // between two frames
        for (int i = 0; i < data.CmdListsCount; i++)
        {
            var list = data.CmdLists[i];
            var name = list._OwnerName.ToString() ?? "";
            if (name.StartsWith("##Background", StringComparison.Ordinal) || name.StartsWith("##panel", StringComparison.Ordinal)) continue;
            float l = float.MaxValue, t = float.MaxValue, r = float.MinValue, b = float.MinValue;
            for (int v = 0; v < list.VtxBuffer.Size; v++)
            {
                var p = list.VtxBuffer[v].pos;
                l = MathF.Min(l, p.X); t = MathF.Min(t, p.Y); r = MathF.Max(r, p.X); b = MathF.Max(b, p.Y);
            }
            if (l >= r) continue;
            // a child list can reach past its window: no further than its clipping
            float cl = float.MaxValue, ct = float.MaxValue, cr = float.MinValue, cb = float.MinValue;
            for (int k = 0; k < list.CmdBuffer.Size; k++)
            {
                var q = list.CmdBuffer[k].ClipRect;
                cl = MathF.Min(cl, q.X); ct = MathF.Min(ct, q.Y); cr = MathF.Max(cr, q.Z); cb = MathF.Max(cb, q.W);
            }
            var hole = new GameWindow.Rect(Math.Max(view.L, (int)MathF.Max(l, cl)), Math.Max(view.T, (int)MathF.Max(t, ct)),
                Math.Min(view.R, (int)MathF.Ceiling(MathF.Min(r, cr))), Math.Min(view.B, (int)MathF.Ceiling(MathF.Min(b, cb))));
            if (hole.L < hole.R && hole.T < hole.B) holes.Add(hole);
        }
        return _realHoles = holes;
    }

    /// <summary>Tools tab</summary>
    private void DrawRealModeSettings()
    {
        ImGui.SeparatorText(Loc.T("In-Game View"));
        bool inside = _settings.RealModeInside, auto = _settings.RealModeAutoStart;
        if (ImGui.Checkbox(Loc.T("Show the game inside this window") + "##realinside", ref inside)) { _settings.RealModeInside = inside; _settings.Save(); }
        Theme.HelpTip(Loc.T("Off: the game keeps a window of its own. Takes effect the next time the in-game view starts."));
        if (ImGui.Checkbox(Loc.T("Start the game together with the viewer") + "##realauto", ref auto)) { _settings.RealModeAutoStart = auto; _settings.Save(); }
        Theme.HelpTip(Loc.T("The game gets ready in the background (about 10 seconds), so the in-game view is there when you need it. It uses several GB of memory."));
    }

    /// <summary>The viewer closes: the game inside it goes too (its files are cleaned up by the helper)</summary>
    private void EndRealView()
    {
        if (_gameWindow?.Attached == true) RealModeHost.CloseGame();
    }
}
