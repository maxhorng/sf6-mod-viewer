using System.Numerics;
using System.Text.RegularExpressions;
using SF6Viewer.App.Rendering;
using SF6Viewer.Formats.Motion;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App.DesktopPet;

public enum PetAction { Taunt, Attack, Special, Win }

/// <summary>A move of any fighter, for playing it on the pet (another fighter's moves are retargeted, see
/// <see cref="MotionClip.RetargetScale"/>)</summary>
public sealed record GuestMove(int Character, string Group, string Name, MotionClip First, List<MotionClip> Rest, float SourceHip);

/// <summary>
/// Desktop pet motion: loops the fighting stance (or walk / crouch) and plays one-shot actions (taunts, normals,
/// specials, win poses) on request, cross-fading between clips so the switches don't pop.
/// Side-scrolling mode adds crouching and jumping: the animations only bend the legs, the jump arc itself
/// (<see cref="JumpArc"/>) is applied by the host by moving the window.
/// </summary>
public sealed partial class PetAnimator
{
    private const float FadeSeconds = 0.18f;
    /// <summary>Time in the air for a jump, seconds (SF6 jumps take about 45 frames)</summary>
    public const float AirTime = 0.75f;

    private readonly Dictionary<PetAction, List<MotionClip>> _clips = [];
    private MotionClip? _idle, _walkF, _walkB;
    private MotionClip? _crouchIn, _crouchLoop, _crouchOut;
    // Index: jump direction + 1 (0 = back, 1 = straight up, 2 = forward)
    private readonly MotionClip?[] _jumpStart = new MotionClip?[3], _jumpAir = new MotionClip?[3], _jumpLand = new MotionClip?[3];
    private List<MotionClip> _atkStand = [], _atkCrouch = [], _atkAir = [];
    private readonly Task _loading;
    private readonly Random _rng = new();
    private PetAction? _pending;

    /// <summary>How the current clip plays: Loop, Once (then back to the stance), Hold (stays on its last frame),
    /// Freeze (stays on <see cref="PoseFrame"/>)</summary>
    private enum Kind { Loop, Once, Hold, Freeze }
    private MotionClip? _cur;
    private float _frame;
    private Kind _kind;
    private bool _curIsAttack;   // a Once clip the player asked for (attacks, taunts); stance changes don't cut it short
    private MotionClip? _prev;
    private bool _prevLoops;
    private float _prevFrame, _fade = 1;
    private MotionClip? _lastAction;
    /// <summary>A move's first piece → the pieces played after it (see <see cref="Prune"/>)</summary>
    private readonly Dictionary<MotionClip, List<MotionClip>> _chains = [];
    private readonly Queue<MotionClip> _queue = new();

    private bool _pruned;

    public bool AutoActions = true;
    /// <summary>Starred moves (<see cref="GuestKey"/> / <see cref="ClipKey"/>): when any are starred, random actions
    /// are picked only from them</summary>
    public IReadOnlyList<string> Favorites = [];
    /// <summary>Playback speed of every motion (1 = as in the game)</summary>
    public float Speed = 1f;
    /// <summary>Random actions: seconds of rest after one ends before the next, picked between these two</summary>
    public float PauseMin = 8f, PauseMax = 22f;
    private float NextPause() => Math.Max(0, PauseMin + (float)_rng.NextDouble() * Math.Max(0, PauseMax - PauseMin));
    /// <summary>Walking in place: 1 = forward, -1 = backward, 0 = stand. Actions play over it and return to it.</summary>
    public int Walk;
    /// <summary>Held crouch (side-scrolling mode)</summary>
    public bool Crouch;
    private bool _crouched;
    private float _autoTimer = 6f;

    public bool Airborne { get; private set; }
    private float _airT;
    private int _jumpDir;

    /// <summary>Motions still loading (or not yet checked against the skeleton, see <see cref="Prune"/>)</summary>
    public bool IsLoading => !_pruned;
    /// <summary>An attack, taunt or other requested action is playing</summary>
    public bool IsBusy => _curIsAttack;
    public bool IsCrouching => _crouched;
    public string CurrentName => _cur?.Name ?? "";
    /// <summary>The motion list the current clip came from (e.g. "attack/normal"), for finding wrong animations</summary>
    public string CurrentSource => _cur is not null && SourceOf(_cur) is { } s ? s : "";
    public float CurrentFrame => _frame;
    public float CurrentFrameCount => _cur?.FrameCount ?? 0;
    /// <summary>Clips played most recently, newest first ("name  [list]")</summary>
    public IReadOnlyList<string> History => _history;
    private readonly List<string> _history = [];
    private readonly Dictionary<MotionClip, string> _source = [];
    private string? SourceOf(MotionClip c) { lock (_source) return _source.TryGetValue(c, out var s) ? s : null; }
    public int Count(PetAction a) => _clips.TryGetValue(a, out var l) ? l.Count : 0;
    /// <summary>0 on the ground, 1 at the top of a jump</summary>
    public float JumpArc
    {
        get
        {
            if (!Airborne) return 0;
            float t = Math.Clamp(_airT / AirTime, 0, 1);
            return 4 * t * (1 - t);
        }
    }

    private readonly GameFileSystem _vfs;
    private readonly int _character;
    private List<MotlistEntry> _lists = [];
    private readonly Dictionary<string, List<MotionClip>> _byList = [];

    /// <summary>Every motion list of the fighter ("basic/idle", "attack/normal"...), once loaded</summary>
    public IReadOnlyList<string> MotionLists => _loading.IsCompleted ? _lists.Select(l => l.Label).ToList() : [];
    /// <summary>All clips of a motion list (read on first use)</summary>
    public List<MotionClip> ClipsIn(string label) =>
        _lists.FirstOrDefault(l => l.Label == label) is { } e ? ReadList(e) : [];
    /// <summary>The motion list a clip came from</summary>
    public string? ListOf(MotionClip clip) => SourceOf(clip);

    private List<MotionClip> ReadList(MotlistEntry e)
    {
        lock (_byList) if (_byList.TryGetValue(e.Label, out var known)) return known;
        try
        {
            var clips = MotionCatalog.ReadFighterClips(_vfs, _character, e);   // no cats, horses or props
            lock (_source) foreach (var c in clips) _source[c] = e.Label;
            lock (_byList) _byList[e.Label] = clips;
            return clips;
        }
        catch { return []; }
    }

    private MotionClip? _pose;
    /// <summary>A motion the user picked: replaces the stance (loops, or holds <see cref="PoseFrame"/>); no random actions</summary>
    public MotionClip? Pose => _pose;
    /// <summary>The pose stays on one frame instead of playing</summary>
    public bool PoseFrozen { get; set; }
    public float PoseFrame { get; set; }

    /// <summary>Sets (or with null clears) the pose; it shows right away, cutting a playing action short</summary>
    public void SetPose(MotionClip? clip)
    {
        _pose = clip;
        _queue.Clear();
        if (_cur is null) return;
        var (stance, kind) = Stance();
        if (stance is not null) Start(stance, kind, attack: false, kind == Kind.Freeze ? PoseFrame : 0);
    }

    public PetAnimator(GameFileSystem vfs, int character)
    {
        _vfs = vfs;
        _character = character;
        _loading = Task.Run(() => Load(vfs, character));
    }

    [GeneratedRegex(@"^(.*_ATK_\d[A-Z]{2})_[BC]$", RegexOptions.IgnoreCase)]
    private static partial Regex RapidVariant();

    /// <summary>Target-combo follow-ups ("ATK_2HP_TC", "ATK_5MP_TC2", "ATK_TC_5HP_5HK")</summary>
    [GeneratedRegex(@"_TC(_|\d|$)", RegexOptions.IgnoreCase)]
    private static partial Regex TargetCombo();

    /// <summary>Pieces that go on from another one or need an opponent: loops, landings, hits and misses, the
    /// opponent's side of a throw ("SPD_"), test clips</summary>
    [GeneratedRegex(@"(^|_)(LOOP|AIR|END|LAND|HOLD|MISS|HIT|DMG|TEST|GUARD|SPD)(_|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Continuation();

    /// <summary>A move's name without its strength and piece: "esf009_SPA_SPIRALARROW_EX_START" → "esf009_SPA_SPIRALARROW"</summary>
    private static string Stem(string name)
    {
        var parts = name.Split('_').ToList();
        while (parts.Count > 2 && PieceToken().IsMatch(parts[^1])) parts.RemoveAt(parts.Count - 1);
        return string.Join('_', parts);
    }

    [GeneratedRegex(@"^(START|LOOP|AIR|END|LAND|HOLD|L|M|H|EX|OD|A|B|C|\d)$", RegexOptions.IgnoreCase)]
    private static partial Regex PieceToken();

    [GeneratedRegex(@"^[LRC]_(Toe|Foot|Ankle|Knee|Hip|Hand|Elbow|Head|Shoulder)$")]
    private static partial Regex BodyJoint();

    [GeneratedRegex(@"_ATK_(\d)")]
    private static partial Regex AttackDirection();

    private FacialRig? _face;

    private void Load(GameFileSystem vfs, int character)
    {
        var lists = MotionCatalog.Find(vfs, character);
        _lists = lists;
        List<MotionClip> Read(MotlistEntry e) => ReadList(e);
        static MotionClip? Named(List<MotionClip> clips, string suffix) =>
            clips.FirstOrDefault(c => c.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

        // Stance first so the pet starts moving as soon as possible
        if (lists.FirstOrDefault(l => l.Label == "basic/idle") is { } idle)
        {
            var clips = Read(idle);
            _idle = Named(clips, "STD_Loop") ?? clips.FirstOrDefault(c => c.Name.EndsWith("_Loop", StringComparison.OrdinalIgnoreCase));
            // Crouch: "esf001_BAS_STD_CRH" (down), "esf001_BAS_CRH_Loop", "esf001_BAS_CRH_STD" (up)
            _crouchIn = Named(clips, "BAS_STD_CRH");
            _crouchLoop = Named(clips, "BAS_CRH_Loop");
            _crouchOut = Named(clips, "BAS_CRH_STD");
        }
        // Walk loops "esf001_BAS_FORWARD_Loop" / "esf001_BAS_BACKWARD_Loop" (not the "_tired" ones);
        // jumps "esf001_BAS_JUMP_{B,N,F}_{START,AIR,LAND}"
        if (lists.FirstOrDefault(l => l.Label == "basic/move") is { } move)
        {
            var clips = Read(move);
            _walkF = Named(clips, "FORWARD_Loop");
            _walkB = Named(clips, "BACKWARD_Loop");
            string[] dirs = ["B", "N", "F"];
            for (int d = 0; d < 3; d++)
            {
                _jumpStart[d] = Named(clips, $"JUMP_{dirs[d]}_START");
                _jumpAir[d] = Named(clips, $"JUMP_{dirs[d]}_AIR");
                _jumpLand[d] = Named(clips, $"JUMP_{dirs[d]}_LAND");
            }
        }

        var found = new Dictionary<PetAction, List<MotionClip>>();
        List<MotionClip> normals = [];
        void AddFrom(PetAction a, Func<MotlistEntry, bool> pick, Func<MotionClip, bool> keep)
        {
            var list = new List<MotionClip>();
            foreach (var e in lists.Where(pick))
                list.AddRange(Read(e).Where(c => c.FrameCount > 5 && keep(c)));
            found[a] = list;
        }
        try { _face = FacialRig.Load(vfs, character); } catch { _face = null; }   // facial expressions
        AddFrom(PetAction.Taunt, e => e.Label.StartsWith("etc/provocative"), _ => true);
        AddFrom(PetAction.Attack, e => e.Label.StartsWith("attack/") || e.Label.StartsWith("basic/skill_"), _ => true);
        AddFrom(PetAction.Special, e => e.Label.StartsWith("specialskill/"),
            _ => true);
        AddFrom(PetAction.Win, e => e.Label.StartsWith("etc/win"), _ => true);

        // Normals by numpad direction: "ATK_5HP" standing, "ATK_2MK" crouching, "ATK_8HK" jumping (7/9 = back/forward jump)
        int Dir(MotionClip c) => AttackDirection().Match(c.Name) is { Success: true } m ? m.Groups[1].Value[0] - '0' : 5;
        normals = found[PetAction.Attack];
        // "ATK_2LP_B" / "_C": the 2nd and 3rd hits of a rapid light attack. They start mid-motion and mostly hold a
        // neutral crouch or stance, so on their own they look like a generic pose (Juri's 2LP_B). The base clip stays.
        var names = normals.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        normals = normals.Where(c => RapidVariant().Match(c.Name) is not { Success: true } m || !names.Contains(m.Groups[1].Value)).ToList();
        // Target-combo follow-ups ("ATK_2HP_TC") go on from the previous hit's pose and some hit an opponent who isn't
        // there; alone they jump in mid-motion (Cammy's and Manon's 2HP_TC)
        normals = normals.Where(c => !TargetCombo().IsMatch(c.Name)).ToList();
        _atkCrouch = normals.Where(c => Dir(c) is 1 or 2 or 3).ToList();
        _atkAir = normals.Where(c => Dir(c) is 7 or 8 or 9).ToList();
        _atkStand = normals.Where(c => Dir(c) is 4 or 5 or 6).ToList();
        // Jumping attacks would float in place in the normal pet mode
        found[PetAction.Attack] = normals.Where(c => Dir(c) is not (7 or 8 or 9)).ToList();
        lock (_clips) foreach (var kv in found) _clips[kv.Key] = kv.Value;
    }

    /// <summary>Plays a random clip of the kind (queued if the motions are still loading).</summary>
    public void Play(PetAction action)
    {
        List<MotionClip>? list;
        lock (_clips) _clips.TryGetValue(action, out list);
        if (list is null || !_pruned) { _pending = action; return; }   // played once the clips are checked
        PlayFrom(list);
    }

    private void PlayFrom(List<MotionClip> list)
    {
        if (list.Count == 0) return;
        var pick = list[_rng.Next(list.Count)];
        if (list.Count > 1 && pick == _lastAction) pick = list[_rng.Next(list.Count)];
        _lastAction = pick;
        Start(pick, Kind.Once, attack: true);
        if (_chains.TryGetValue(pick, out var rest)) foreach (var n in rest) _queue.Enqueue(n);
    }

    /// <summary>A random attack, sometimes a special move.</summary>
    public void PlayRandomAttack() => Play(_rng.NextDouble() < 0.3 && Count(PetAction.Special) > 0 ? PetAction.Special : PetAction.Attack);

    /// <summary>Side-scrolling mode: a jumping attack in the air, a crouching one while crouched, else a standing one</summary>
    public void StageAttack()
    {
        if (IsLoading) return;
        var list = Airborne ? _atkAir : _crouched ? _atkCrouch : _atkStand;
        if (list.Count > 0) PlayFrom(list);
        else if (!Airborne) PlayRandomAttack();
    }

    /// <summary>Starts a jump: 1 = forward, 0 = straight up, -1 = back</summary>
    public void Jump(int dir)
    {
        if (Airborne || IsLoading) return;
        Airborne = true;
        _airT = 0;
        _jumpDir = Math.Clamp(dir, -1, 1);
        _crouched = false;
        var start = _jumpStart[_jumpDir + 1] ?? _jumpStart[1];
        if (start is not null) Start(start, Kind.Once, attack: false);
        else if (Air() is { } air) Start(air, Kind.Hold, attack: false);
    }

    private MotionClip? Air() => _jumpAir[_jumpDir + 1] ?? _jumpAir[1];

    private void Start(MotionClip clip, Kind kind, bool attack, float frame = 0)
    {
        _queue.Clear();
        if (_cur is not null) { _prev = _cur; _prevFrame = _frame; _prevLoops = _kind == Kind.Loop; _fade = 0; }
        if (clip != _cur)
        {
            var entry = SourceOf(clip) is { } src ? $"{clip.Name}  [{src}]" : clip.Name;
            _history.Insert(0, entry);
            if (_history.Count > 8) _history.RemoveAt(_history.Count - 1);
        }
        _cur = clip;
        _frame = frame;
        _kind = kind;
        _curIsAttack = attack;
        _autoTimer = NextPause();
    }

    /// <summary>Stops the action playing (and the rest of its pieces): back to the stance at once</summary>
    public void Stop()
    {
        _pending = null;
        _queue.Clear();
        var (stance, kind) = Stance();
        if (stance is not null) Start(stance, kind, attack: false, kind == Kind.Freeze ? PoseFrame : 0);
        else _curIsAttack = false;
    }

    /// <summary>
    /// Drops clips that only move a prop or a few bones and not the fighter: Viper's mirror, lips and head
    /// ("_atama"), Mai's fan, Terry's items, Cammy's cat, Bison's horse. The game layers them on the main
    /// clip; played alone, the fighter would stand frozen for seconds. A real motion moves most of the
    /// skeleton: at least 60 % of the bones the stance moves.
    /// </summary>
    private void Prune(Skeleton skeleton)
    {
        _pruned = true;
        int reference = _idle is not null ? skeleton.Matches(_idle) : 0;
        if (reference <= 0) return;
        bool Full(MotionClip c) => skeleton.Matches(c) >= reference * 0.6f;
        lock (_clips)
            foreach (var key in _clips.Keys.ToList()) _clips[key] = _clips[key].Where(Full).ToList();
        _atkStand = _atkStand.Where(Full).ToList();
        _atkCrouch = _atkCrouch.Where(Full).ToList();
        _atkAir = _atkAir.Where(Full).ToList();
        if (_idle is null) return;

        // Special moves come in pieces: "SPIRALARROW_H" (on the ground into the slide), "_LOOP" (sliding, in the air),
        // "_END" (back on the ground). Played alone, a piece starts or ends mid-air or mid-motion. So a move is
        // played from its first piece through the pieces that follow it, and pieces that start in the air (Cammy's
        // Cannon Strike, done from a jump; Hooligan follow-ups) or mid-move are never played on their own.
        // Heights and poses come from body joints (the root and helper bones stay on the floor), relative to the
        // stance's height.
        var body = Enumerable.Range(0, skeleton.Count).Where(i => BodyJoint().IsMatch(skeleton.Names[i])).ToArray();
        if (body.Length == 0) return;
        Vector3[] Shape(MotionClip c, float f) { skeleton.Pose(c, f, true); return body.Select(b => skeleton.World[b].Translation).ToArray(); }
        var idleShape = Shape(_idle, 0);
        float ground = idleShape.Min(v => v.Y), height = idleShape.Max(v => v.Y) - ground;
        if (height <= 0) return;
        var crouchShape = _crouchLoop is not null ? Shape(_crouchLoop, 0) : idleShape;
        float Dist(Vector3[] a, Vector3[] b) => MathF.Sqrt(a.Zip(b, Vector3.DistanceSquared).Average()) / height;
        bool InAir(Vector3[] shape) => shape.Min(v => v.Y) - ground > height * 0.12f;

        var starts = new Dictionary<MotionClip, Vector3[]>();
        var ends = new Dictionary<MotionClip, Vector3[]>();
        List<MotionClip> all;
        lock (_clips) all = _clips.Values.SelectMany(l => l).Concat(_atkStand).Concat(_atkCrouch).Distinct().ToList();
        foreach (var c in all) { starts[c] = Shape(c, 0); ends[c] = Shape(c, Math.Max(c.FrameCount - 1, 0)); }

        // The piece after one: same motion list, same move name ("SPA_SPIRALARROW_LOOP" after "SPA_SPIRALARROW_H"),
        // starting closest to where this one ends, and closer than the stance is (else the move is over)
        MotionClip? Next(MotionClip c, List<MotionClip> chain)
        {
            var stem = Stem(c.Name);
            var src = SourceOf(c);
            float stop = Math.Min(Dist(ends[c], idleShape), Dist(ends[c], crouchShape));
            if (!InAir(ends[c]) && stop < 0.2f) return null;
            return all.Where(n => !chain.Contains(n) && SourceOf(n) == src && n.Name.StartsWith(stem + "_", StringComparison.OrdinalIgnoreCase)
                                  && !n.Name.Contains("SPD_", StringComparison.OrdinalIgnoreCase))
                      .Select(n => (n, d: Dist(ends[c], starts[n])))
                      .Where(x => x.d < 0.25f && x.d < stop)
                      .OrderBy(x => x.d).Select(x => x.n).FirstOrDefault();
        }

        _chains.Clear();
        var log = Environment.GetEnvironmentVariable("SF6_DEBUG_PET") is not null;
        bool Playable(MotionClip c)
        {
            if (_chains.ContainsKey(c)) return true;
            if (InAir(starts[c]) || Continuation().IsMatch(c.Name)) { if (log) Console.WriteLine($"drop {c.Name}"); return false; }
            var chain = new List<MotionClip> { c };
            while (chain.Count < 5 && Next(chain[^1], chain) is { } n) chain.Add(n);
            if (InAir(ends[chain[^1]])) { if (log) Console.WriteLine($"drop {c.Name} (ends in the air)"); return false; }
            _chains[c] = chain.Skip(1).ToList();
            if (log && chain.Count > 1) Console.WriteLine("chain " + string.Join(" > ", chain.Select(x => x.Name)));
            return true;
        }
        lock (_clips)
            foreach (var key in _clips.Keys.ToList()) _clips[key] = _clips[key].Where(Playable).ToList();
        _atkStand = _atkStand.Where(Playable).ToList();
        _atkCrouch = _atkCrouch.Where(Playable).ToList();
        if (Environment.GetEnvironmentVariable("SF6_DEBUG_PET") is not null)
            foreach (var (label, list) in new[] { ("stand", _atkStand), ("crouch", _atkCrouch), ("air", _atkAir) })
                Console.WriteLine($"{label}: " + string.Join(" ", list.Select(c => $"{c.Name}({c.FrameCount})")));
    }

    /// <summary>What plays when nothing else does: in the air, crouched, walking or standing</summary>
    private (MotionClip? clip, Kind kind) Stance()
    {
        if (Airborne) return (Air(), Kind.Hold);
        if (_crouched && _crouchLoop is not null) return (_crouchLoop, Kind.Loop);
        if (Walk == 0 && _pose is not null) return (_pose, PoseFrozen ? Kind.Freeze : Kind.Loop);
        return ((Walk > 0 ? _walkF : Walk < 0 ? _walkB : null) ?? _idle, Kind.Loop);
    }

    // ------------------------------------------------------------------ other fighters' moves

    private readonly Dictionary<int, Task<List<GuestMove>>> _guests = [];
    private Skeleton? _skeleton;

    /// <summary>A fighter's special moves, supers, taunts and win poses (read in the background on first use)</summary>
    public Task<List<GuestMove>> GuestMoves(int character)
    {
        lock (_guests)
        {
            if (!_guests.TryGetValue(character, out var t)) _guests[character] = t = Task.Run(() => LoadGuest(character));
            return t;
        }
    }

    /// <summary>The other fighter's side of a move or a damage piece: never played alone</summary>
    [GeneratedRegex(@"(^|_)(SAD\d*|CAD\d*|SPD|DMG|TEST|MISS|HIT)(_|$)", RegexOptions.IgnoreCase)]
    private static partial Regex GuestSkip();

    [GeneratedRegex(@"_(LOOP|END|LAND)$", RegexOptions.IgnoreCase)]
    private static partial Regex GuestPiece();

    private List<GuestMove> LoadGuest(int character)
    {
        var lists = MotionCatalog.Find(_vfs, character);
        // The fighter's hip height (stance), to scale the moves' up-and-down and travel to this fighter's size
        float hip = 0;
        if (lists.FirstOrDefault(l => l.Label == "basic/idle") is { } idle)
        {
            var clips = MotionCatalog.ReadFighterClips(_vfs, character, idle);
            var std = clips.FirstOrDefault(c => c.Name.EndsWith("STD_Loop", StringComparison.OrdinalIgnoreCase)) ?? clips.FirstOrDefault();
            uint h = MotlistFile.BoneHash("C_Hip");
            if (std?.Bones.FirstOrDefault(b => b.BoneHash == h)?.SamplePosition(0) is { } p) hip = p.Y;
        }
        var result = new List<GuestMove>();
        (string prefix, string group)[] groups = [("specialskill/", "Special"), ("superarts/", "Super"), ("etc/provocative", "Taunt"), ("etc/win", "Win")];
        foreach (var (prefix, group) in groups)
            foreach (var e in lists.Where(l => l.Label.StartsWith(prefix)))
            {
                List<MotionClip> clips;
                try { clips = MotionCatalog.ReadFighterClips(_vfs, character, e); } catch { continue; }
                foreach (var c in clips)
                {
                    if (c.FrameCount <= 5 || GuestSkip().IsMatch(c.Name) || GuestPiece().IsMatch(c.Name)) continue;
                    if (c.Name.Contains("_AIR", StringComparison.OrdinalIgnoreCase)) continue;   // done in the air: would float
                    // Its loop / end pieces ("TATSUMAKI_START" > "_LOOP" > "_END")
                    string stem = Stem(c.Name);
                    var rest = new List<MotionClip>();
                    foreach (var piece in new[] { "_LOOP", "_END", "_LAND" })
                        if (clips.FirstOrDefault(n => n != c && n.Name.Equals(stem + piece, StringComparison.OrdinalIgnoreCase)) is { } n) rest.Add(n);
                    string name = c.Name.Length > 7 && c.Name.StartsWith("esf", StringComparison.OrdinalIgnoreCase) ? c.Name[7..] : c.Name;
                    result.Add(new GuestMove(character, group, name, c, rest, hip));
                }
            }
        return result;
    }

    /// <summary>Plays a move of any fighter once (another fighter's on this body)</summary>
    public void PlayGuest(GuestMove m)
    {
        if (IsLoading) return;
        float scale = 0;
        if (m.Character != _character)
            scale = _skeleton is { } sk && sk.BindHipHeight > 0.01f && m.SourceHip > 0.01f ? Math.Clamp(sk.BindHipHeight / m.SourceHip, 0.5f, 2f) : 1f;
        foreach (var c in m.Rest.Prepend(m.First))
        {
            c.RetargetScale = scale;
            lock (_source) _source[c] = $"{Ui.Loc.FighterEnglish(m.Character)} {m.Group}";
        }
        Start(m.First, Kind.Once, attack: true);
        foreach (var n in m.Rest) _queue.Enqueue(n);
    }

    // ------------------------------------------------------------------ starred moves

    /// <summary>Key of a move in the other fighters' moves list (any fighter, this one too)</summary>
    public static string GuestKey(GuestMove m) => $"g:{m.Character}:{m.Group}:{m.Name}";
    /// <summary>Key of one of this fighter's clips in the motion list</summary>
    public string ClipKey(string list, MotionClip c) => $"c:{_character}:{list}:{c.Name}";
    public bool IsFavorite(string key) => Favorites.Contains(key);

    private string? _lastFavorite;

    /// <summary>Random action from the starred moves. False when nothing is starred (the usual random actions then).</summary>
    private bool PlayRandomFavorite()
    {
        var favs = Favorites.ToList();
        if (favs.Count == 0) return false;
        var ready = new List<(string key, Action play)>();
        bool waiting = false;
        foreach (var key in favs)
        {
            var p = key.Split(':', 4);
            if (p.Length != 4 || !int.TryParse(p[1], out int ch)) continue;
            if (p[0] == "g")
            {
                var t = GuestMoves(ch);   // starts loading that fighter's moves on first use
                if (!t.IsCompleted) { waiting = true; continue; }
                if (t.IsCompletedSuccessfully && t.Result.FirstOrDefault(m => m.Group == p[2] && m.Name == p[3]) is { } gm)
                    ready.Add((key, () => PlayGuest(gm)));
            }
            else if (p[0] == "c" && ch == _character && ClipsIn(p[2]).FirstOrDefault(c => c.Name == p[3]) is { } clip)
                ready.Add((key, () =>
                {
                    Start(clip, Kind.Once, attack: true);
                    if (_chains.TryGetValue(clip, out var rest)) foreach (var n in rest) _queue.Enqueue(n);
                }));
        }
        if (ready.Count == 0)
        {
            if (waiting) { _autoTimer = 0.5f; return true; }   // the starred moves are still loading: try again shortly
            return false;                                       // none of them exists for this fighter
        }
        var pick = ready[_rng.Next(ready.Count)];
        if (ready.Count > 1 && pick.key == _lastFavorite) pick = ready[_rng.Next(ready.Count)];
        _lastFavorite = pick.key;
        pick.play();
        return true;
    }

    public void Update(float dt, Skeleton skeleton)
    {
        if (skeleton.IsEmpty) return;
        _skeleton = skeleton;
        if (!_pruned && _loading.IsCompleted) Prune(skeleton);
        if (_pending is { } p && !IsLoading) { _pending = null; Play(p); }

        // Jump: land when the air time is over (cuts a jumping attack short, as landing does in game)
        if (Airborne)
        {
            _airT += dt;
            if (_airT >= AirTime)
            {
                Airborne = false;
                if ((_jumpLand[_jumpDir + 1] ?? _jumpLand[1]) is { } land) Start(land, Kind.Once, attack: false);
            }
        }
        // Crouch down / stand up (an attack in progress finishes first)
        if (!Airborne && Crouch != _crouched && _crouchLoop is not null)
        {
            _crouched = Crouch;
            var tr = _crouched ? _crouchIn : _crouchOut;
            if (!_curIsAttack && tr is not null) Start(tr, Kind.Once, attack: false);
        }

        var (stance, stanceKind) = Stance();
        if (_cur is null)
        {
            if (stance is null) { skeleton.SetBindPose(); return; }
            Start(stance, stanceKind, attack: false);
            _fade = 1;
        }
        // Switch between standing, walking and crouching (a one-shot clip finishes first)
        if (_kind != Kind.Once && stance is not null && (_cur != stance || _kind != stanceKind))
            Start(stance, stanceKind, attack: false, stanceKind == Kind.Freeze ? PoseFrame : 0);
        if (Walk != 0 || _crouched || Airborne) _autoTimer = Math.Max(_autoTimer, 4f);   // no random actions while being moved around

        if (_kind != Kind.Once && AutoActions && !IsLoading && _pose is null)
        {
            _autoTimer -= dt;
            if (_autoTimer <= 0)
            {
                if (!PlayRandomFavorite())
                {
                    double r = _rng.NextDouble();
                    Play(r < 0.4 ? PetAction.Taunt : r < 0.8 ? PetAction.Attack : PetAction.Special);
                }
            }
        }

        if (_loading.IsCompleted && skeleton.Face != _face) skeleton.Face = _face;
        var clip = _cur!;
        float play = dt * Math.Clamp(Speed, 0.05f, 5f);
        _frame += play * clip.FrameRate;
        float end = Math.Max(clip.FrameCount, 1);
        if (_kind == Kind.Once && _frame >= end && _queue.Count > 0)
        {
            // The next piece of the move: straight on, with only a short blend over the seam
            var rest = _queue.ToArray();
            Start(rest[0], Kind.Once, _curIsAttack);
            foreach (var n in rest.Skip(1)) _queue.Enqueue(n);
            _fade = 0.6f;
            clip = _cur!;
        }
        else if (_kind == Kind.Once && _frame >= end)
        {
            _frame = end;
            (stance, stanceKind) = Stance();
            // Back in the air after a jumping attack: the mid-air pose rather than the take-off
            if (stance is not null) Start(stance, stanceKind, attack: false, Airborne ? stance.FrameCount * 0.5f : 0);
            clip = _cur!;
        }
        else if (_kind == Kind.Loop) _frame %= end;
        else if (_kind == Kind.Freeze) _frame = Math.Clamp(PoseFrame, 0, Math.Max(clip.FrameCount - 1, 0));
        else if (_kind == Kind.Hold) _frame = Math.Min(_frame, end);

        if (_prev is not null && _fade < 1)
        {
            _fade = Math.Min(1, _fade + dt / FadeSeconds);
            // The clip we fade out of holds its last pose (an action) or keeps looping (stance / walk)
            _prevFrame = _prevLoops ? (_prevFrame + play * _prev.FrameRate) % Math.Max(_prev.FrameCount, 1) : Math.Min(_prevFrame, _prev.FrameCount);
            float w = _fade * _fade * (3 - 2 * _fade);
            skeleton.Pose(clip, _frame, true, _prev, _prevFrame, w);
        }
        else skeleton.Pose(clip, _frame, true);
    }
}
