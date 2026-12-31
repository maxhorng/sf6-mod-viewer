using System.Numerics;
using ImGuiNET;
using SF6Viewer.App.Ui;
using SF6Viewer.App.Rendering;
using SF6Viewer.Formats.Motion;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App;

/// <summary>Picks a motion list and clip for the current character, plays it, and poses the skeleton every frame.</summary>
public sealed class AnimationController
{
    private int _character = -1;
    private List<MotlistEntry> _motlists = [];
    private int _motlistIdx = -1;
    private Task<List<MotionClip>>? _loading;
    private string? _wantClip;              // clip name to select after the motlist loads (keeps the clip across F5)
    private List<MotionClip> _clips = [];
    private int _clipIdx = -1;
    private string _status = "";
    private Task<FacialRig?>? _faceLoading;
    private FacialRig? _face;

    public bool Enabled = true;
    public bool Playing = true;
    public bool Loop = true;
    public bool InPlace = true;
    public float Speed = 1f;
    public float Frame;
    /// <summary>Animate the face with the game's facial clips</summary>
    public bool Facial = true;

    public MotionClip? Clip => _clipIdx >= 0 && _clipIdx < _clips.Count ? _clips[_clipIdx] : null;
    public bool IsLoading => _loading is not null;
    /// <summary>The facial clip that plays with the clip</summary>
    public MotionClip? FaceClip => Facial && Clip is { } c ? _face?.Match(c, 0).clip : null;
    /// <summary>File of the motion list the clip is from</summary>
    public string? MotlistPath => _motlistIdx >= 0 && _motlistIdx < _motlists.Count ? _motlists[_motlistIdx].Path : null;

    /// <summary>Called when the character changes: lists its motion lists and loads the idle one.</summary>
    public void SetCharacter(GameFileSystem vfs, int character)
    {
        if (character == _character) return;
        _character = character;
        _motlists = MotionCatalog.Find(vfs, character);
        LoadFace(vfs, character);
        _clips = []; _clipIdx = -1; _motlistIdx = -1;
        _status = _motlists.Count == 0 ? "No motion lists found for this character" : "";
        if (_motlists.Count > 0) LoadMotlist(vfs, 0);
    }

    /// <summary>F5: re-read the current motion list (a mod may have replaced it), keeping the clip and frame.</summary>
    public void Reload(GameFileSystem vfs)
    {
        int ch = _character;
        _character = -1;
        int keep = _motlistIdx;
        string? clip = Clip?.Name;
        float frame = Frame;
        _motlists = MotionCatalog.Find(vfs, ch);
        LoadFace(vfs, ch);
        _character = ch;
        if (keep >= 0 && keep < _motlists.Count)
        {
            LoadMotlist(vfs, keep, clip);
            Frame = frame;
        }
    }

    private void LoadFace(GameFileSystem vfs, int character)
    {
        _face = null;
        _faceLoading = Task.Run(() => { try { return FacialRig.Load(vfs, character); } catch { return null; } });
    }

    private void LoadMotlist(GameFileSystem vfs, int index, string? clipName = null)
    {
        _motlistIdx = index;
        _wantClip = clipName;
        var entry = _motlists[index];
        int ch = _character;
        _loading = Task.Run(() => MotionCatalog.ReadFighterClips(vfs, ch, entry));
    }

    /// <summary>For --snapshot: load the first motion list whose label contains <paramref name="label"/> and stop on a frame.</summary>
    public void SelectForSnapshot(GameFileSystem vfs, int character, string label, int clip, float frame)
    {
        SetCharacter(vfs, character);
        if (label == "bind") { Enabled = false; return; }
        int i = _motlists.FindIndex(m => m.Label.Contains(label, StringComparison.OrdinalIgnoreCase));
        if (i < 0) { _status = "No motion list matches " + label; return; }
        LoadMotlist(vfs, i);
        _loading!.Wait();
        _faceLoading?.Wait();
        Poll();
        if (Environment.GetEnvironmentVariable("SF6_LIST_CLIPS") is not null) for (int k = 0; k < _clips.Count; k++) Console.WriteLine($"clip {k}: {_clips[k].Name} ({_clips[k].FrameCount})");
        _clipIdx = Math.Clamp(clip, 0, Math.Max(0, _clips.Count - 1));
        Frame = frame;
        Playing = false;
    }

    private void Poll()
    {
        if (_faceLoading is { IsCompleted: true } ft) { _faceLoading = null; _face = ft.IsCompletedSuccessfully ? ft.Result : null; }
        if (_loading is not { IsCompleted: true } task) return;
        _loading = null;
        if (!task.IsCompletedSuccessfully)
        {
            _status = "Motion list failed: " + task.Exception?.GetBaseException().Message;
            _clips = []; _clipIdx = -1;
            return;
        }
        _clips = task.Result;
        int want = _wantClip is null ? -1 : _clips.FindIndex(c => c.Name == _wantClip);
        if (want < 0)
        {
            // Default: the standing loop, otherwise any loop, otherwise the first clip
            want = _clips.FindIndex(c => c.Name.EndsWith("STD_Loop", StringComparison.OrdinalIgnoreCase));
            if (want < 0) want = _clips.FindIndex(c => c.Name.EndsWith("_Loop", StringComparison.OrdinalIgnoreCase));
            if (want < 0) want = 0;
            Frame = 0;
        }
        _clipIdx = _clips.Count > 0 ? want : -1;
        _status = Loc.F("{0} clips", _clips.Count);
    }

    public void Update(float dt, Skeleton skeleton)
    {
        Poll();
        var clip = Clip;
        if (!Enabled || clip is null || skeleton.IsEmpty)
        {
            if (!skeleton.IsEmpty) skeleton.SetBindPose();
            return;
        }
        if (Playing)
        {
            Frame += dt * clip.FrameRate * Speed;
            float end = Math.Max(clip.FrameCount, 1);
            if (Frame >= end) Frame = Loop ? Frame % end : end;
            if (Frame < 0) Frame = Loop ? end + Frame % end : 0;
        }
        var face = Facial ? _face : null;
        if (skeleton.Face != face) skeleton.Face = face;
        skeleton.Pose(clip, Frame, InPlace);
    }

    public void DrawUi(GameFileSystem? vfs, Skeleton skeleton)
    {
        ImGui.SeparatorText(Loc.T("Motion"));
        if (vfs is null || _character < 0) { ImGui.TextDisabled(Loc.T("Load a character first")); return; }

        ImGui.Checkbox(Loc.T("Play animation") + "##play", ref Enabled);
        ImGui.SameLine(ImGui.GetContentRegionAvail().X * 0.5f + 16);
        ImGui.Checkbox(Loc.T("In place") + "##inplace", ref InPlace);
        Theme.HelpTip(Loc.T("Keep the character on the spot (ignore walking / dashing movement)"));
        ImGui.Checkbox(Loc.T("Facial expressions") + "##facial", ref Facial);
        Theme.HelpTip(Loc.T("Play the game's facial animation (eyes, mouth, brows) with the motion"));
        ImGui.BeginDisabled(!Enabled);

        Theme.Row(Loc.T("Motion list"), 110);
        if (ImGui.BeginCombo("##motlist", _motlistIdx >= 0 && _motlistIdx < _motlists.Count ? _motlists[_motlistIdx].Label : Loc.T("(choose)"), ImGuiComboFlags.HeightLarge))
        {
            for (int i = 0; i < _motlists.Count; i++)
            {
                var m = _motlists[i];
                var label = m.Location.Origin == FileOrigin.Loose ? $"{m.Label}   [MOD]" : m.Label;
                if (ImGui.Selectable(label, i == _motlistIdx) && i != _motlistIdx) LoadMotlist(vfs, i);
            }
            ImGui.EndCombo();
        }

        if (_loading is not null) ImGui.TextDisabled(Loc.T("Loading motion list..."));
        else if (_clips.Count > 0)
        {
            Theme.Row(Loc.T("Clip"), 110);
            if (ImGui.BeginCombo("##clip", Clip is { } c ? ClipLabel(c) : Loc.T("(choose)"), ImGuiComboFlags.HeightLarge))
            {
                for (int i = 0; i < _clips.Count; i++)
                    if (ImGui.Selectable($"{ClipLabel(_clips[i])}##{i}", i == _clipIdx)) { _clipIdx = i; Frame = 0; Playing = true; }
                ImGui.EndCombo();
            }

            if (Clip is { } clip)
            {
                if (Theme.PrimaryButton((Playing ? Loc.T("Pause") : Loc.T("Play")) + "##pp", new Vector2(90, 0))) Playing = !Playing;
                ImGui.SameLine();
                if (ImGui.Button("|<", new Vector2(40, 0))) Frame = 0;
                ImGui.SameLine();
                if (ImGui.Button("<", new Vector2(40, 0))) { Playing = false; Frame = MathF.Max(0, MathF.Floor(Frame) - 1); }
                ImGui.SameLine();
                if (ImGui.Button(">", new Vector2(40, 0))) { Playing = false; Frame = MathF.Min(clip.FrameCount, MathF.Floor(Frame) + 1); }
                ImGui.SameLine();
                ImGui.Checkbox(Loc.T("Loop") + "##loop", ref Loop);

                ImGui.SetNextItemWidth(-1);
                float f = Frame;
                if (ImGui.SliderFloat("##frame", ref f, 0, Math.Max(clip.FrameCount, 1), Loc.F("frame %.0f / {0}", clip.FrameCount.ToString("0")))) Frame = f;
                Theme.Row(Loc.T("Speed"), 110);
                ImGui.SliderFloat("##speed", ref Speed, 0.05f, 2f, "%.2fx");
                ImGui.TextDisabled(Loc.F("{0} tracks, {1} match this model", clip.Bones.Count, skeleton.Matches(clip)));
                if (Facial && _face is not null && skeleton.FaceClipName is { } fc) ImGui.TextDisabled(Loc.F("Face: {0}", fc));
            }
        }
        ImGui.EndDisabled();
        if (_status.Length > 0) ImGui.TextDisabled(_status);
    }

    private static string ClipLabel(MotionClip c) => $"{c.Name}  ({c.FrameCount:0}f)";
}
