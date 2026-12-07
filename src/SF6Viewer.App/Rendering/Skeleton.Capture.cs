using System.Numerics;

namespace SF6Viewer.App.Rendering;

// Driving the skeleton from a game capture (PhysicsCompare, a developer tool)
public sealed partial class Skeleton
{
    /// <summary>
    /// Physics knobs. The defaults were fitted to game captures (tools/reframework/sf6viewer_capture.lua; --physcmp / --physfit):
    /// Chun-Li 001, Cammy 003, Terry 001 and Jamie 001 hair, checked on separate takes. Against the game, they bring the
    /// mean angle error of chain hair from 13-49 to 5-18 degrees and stop its jitter (strands turned 13-16 degrees a frame
    /// where the game turns them 1-5). Havok particles (Terry's ponytail) keep their old values, which fit better.
    /// </summary>
    public sealed class PhysTune
    {
        public float DampScale = 1, DampAdd = 0.1f, SpringScale = 1, SpringAdd = 0f, GravScale = 0.5f, LimitScale = 0.5f, Carry = 0.7f;
        public float FrameTime = 0, SecondDampW = 0, RestBlend = 0, ColScale = 1;
        public float HavokKeep = 0.85f, HavokPull = 0.006f, HavokMax = 60f;
        public float ClothKeep = 0.78f, ClothCarry = 0.55f, ClothPbdDamp = 0.65f;
        public float ColRadiusCap = 0.02f;   // below 0: the node's own radius
        public bool LimitToAnimated, CollideAfter, HavokGameColliders = true, HavokLimbs = true;

        public PhysTune With(string spec)
        {
            var t = (PhysTune)MemberwiseClone();
            foreach (var kv in spec.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var (k, v) = (kv.Split('=')[0].Trim(), kv.Split('=')[1].Trim());
                var f = typeof(PhysTune).GetField(k) ?? throw new ArgumentException("unknown knob " + k);
                f.SetValue(t, f.FieldType == typeof(bool) ? v is "1" or "true" : (object)float.Parse(v, System.Globalization.CultureInfo.InvariantCulture));
            }
            return t;
        }
    }

    public static PhysTune Tune { get; set; } = new();

    /// <summary>How deep a point is inside the body colliders a segment collides with (m; 0 = outside), at the current pose.</summary>
    public float Penetration(int head, Vector3 p)
    {
        int set = _colSet[head] >= 0 ? _colSet[head] : _havok.Length > head && _havok[head] ? _havokColSet : -1;
        if (set < 0) return 0;
        float worst = 0;
        foreach (var c in _colliders[set])
        {
            var a = Vector3.Transform(c.Pos, World[c.Joint]);
            Vector3 closest; float r;
            if (c.Sphere) { closest = a; r = c.R0; }
            else
            {
                var b = Vector3.Transform(c.PairPos, World[c.Pair]);
                var ab = b - a;
                float t = ab.LengthSquared() > 1e-10f ? Math.Clamp(Vector3.Dot(p - a, ab) / ab.LengthSquared(), 0f, 1f) : 0f;
                closest = a + ab * t; r = c.R0 + (c.R1 - c.R0) * t;
            }
            worst = MathF.Max(worst, r - Vector3.Distance(p, closest));
        }
        return worst;
    }

    /// <summary>Diagnostics: per collider (set, index) → (hits, summed depth) of points found inside it</summary>
    public Dictionary<string, (int hits, double depth)> ColliderHits { get; } = [];

    /// <summary>Records which colliders of the segment's set contain point p more than 1 cm deep.</summary>
    public void RecordHits(int head, Vector3 p)
    {
        int set = _colSet[head] >= 0 ? _colSet[head] : _havok.Length > head && _havok[head] ? _havokColSet : -1;
        if (set < 0) return;
        for (int k = 0; k < _colliders[set].Count; k++)
        {
            var c = _colliders[set][k];
            var a = Vector3.Transform(c.Pos, World[c.Joint]);
            Vector3 closest; float r;
            if (c.Sphere) { closest = a; r = c.R0; }
            else
            {
                var b = Vector3.Transform(c.PairPos, World[c.Pair]);
                var ab = b - a;
                float t = ab.LengthSquared() > 1e-10f ? Math.Clamp(Vector3.Dot(p - a, ab) / ab.LengthSquared(), 0f, 1f) : 0f;
                closest = a + ab * t; r = c.R0 + (c.R1 - c.R0) * t;
            }
            float d = r - Vector3.Distance(p, closest);
            if (d <= 0.01f) continue;
            string key = $"set{set} #{k} {_names[c.Joint]}->{_names[c.Pair]} r {c.R0:F3}/{c.R1:F3} {(c.Sphere ? "sphere" : "capsule")} pos {c.Pos} pair {c.PairPos} | {GroupOf(_names[head])}";
            var (h, dd) = ColliderHits.GetValueOrDefault(key);
            ColliderHits[key] = (h + 1, dd + d);
        }
    }

    private static string GroupOf(string n) => System.Text.RegularExpressions.Regex.Replace(n, @"(_\d+|_end)+$", "");

    /// <summary>Diagnostics: for each way of reading collider offsets, how many points are inside a collider (&gt; 1 cm) and touching (|d| &lt; 1 cm)</summary>
    public long[,] ModeHits { get; } = new long[6, 2];

    public void RecordModes(int head, Vector3 p)
    {
        int set = _colSet[head];
        if (set < 0) return;
        for (int mode = 0; mode < 6; mode++)
        {
            float worst = -1;
            foreach (var c in _colliders[set])
            {
                Vector3 Place(Vector3 off, int joint)
                {
                    var w = World[joint];
                    var rot = c.Rot.LengthSquared() > 0.5f ? Quaternion.Normalize(c.Rot) : Quaternion.Identity;
                    var jr = Quaternion.CreateFromRotationMatrix(w);
                    return mode switch
                    {
                        0 => Vector3.Transform(off, w),
                        _ => Vector3.Transform(off, w),
                    };
                }
                var a = Place(c.Pos, c.Joint);
                Vector3 closest; float r;
                if (c.Sphere) { closest = a; r = c.R0; }
                else
                {
                    var b = Place(c.PairPos, c.Pair);
                    var ab = b - a;
                    float t = ab.LengthSquared() > 1e-10f ? Math.Clamp(Vector3.Dot(p - a, ab) / ab.LengthSquared(), 0f, 1f) : 0f;
                    closest = a + ab * t; r = c.R0 + (c.R1 - c.R0) * t;
                }
                if (mode == 1) r *= 0.5f; else if (mode == 2) r *= 0.75f; else if (mode == 3) r *= 0.85f; else if (mode == 4) r -= 0.02f; else if (mode == 5) r -= 0.04f;
                worst = MathF.Max(worst, r - Vector3.Distance(p, closest));
            }
            if (worst > 0.01f) ModeHits[mode, 0]++;
            else if (worst > -0.01f) ModeHits[mode, 1]++;
        }
    }

    /// <summary>One line per physics segment: kind, settings and how many colliders it has (--physinfo)</summary>
    public IEnumerable<string> PhysicsReport()
    {
        foreach (int i in _physOrder)
        {
            string kind = _tailChild[i] >= 0 ? (_jiggleRange[i] > 0 ? "jiggle+swing" : "chain") : _havok[i] ? "havok" : _cloth.Length > i && _cloth[i] ? "cloth" : _jiggleRange[i] > 0 ? "jiggle" : "";
            if (kind == "") continue;
            int set = _colSet[i] >= 0 ? _colSet[i] : _havok[i] ? _havokColSet : _cloth.Length > i && _cloth[i] ? _clothColSet : -1;
            yield return $"{_names[i],-34} {kind,-12} damp {_damp[i]:F2} spring {_spring[i]:F2} limit {_maxAngle[i] * 180 / MathF.PI,5:F0} grav {_gravity[i].Length():F1} colR {_colRadiusRaw[i]:F3} colliders {(set >= 0 ? _colliders[set].Count : 0)}";
        }
    }

    public int Parent(int i) => _parents[i];
    public Matrix4x4 BindLocal(int i) => _bindLocal[i];

    /// <summary>Bones the physics pass moves (simulated bones and everything below them)</summary>
    public bool[] SimulatedSet()
    {
        var s = new bool[_names.Count];
        foreach (int i in _physOrder) s[i] = true;
        return s;
    }

    /// <summary>Every physics segment as (head bone, tail bone): chain segments, Havok particles, cloth particles, jiggle bones.</summary>
    public List<(int head, int tail)> PhysicsSegments()
    {
        var list = new List<(int, int)>();
        foreach (int i in _physOrder)
        {
            if (_tailChild[i] >= 0) list.Add((i, _tailChild[i]));
            else if (_havok[i] && _effParent[i] >= 0) list.Add((_effParent[i], i));
            else if (((_cloth.Length > i && _cloth[i]) || _jiggleRange[i] > 0) && _parents[i] >= 0) list.Add((_parents[i], i));
        }
        return list;
    }

    /// <summary>
    /// Poses from world transforms by bone name (a game capture). Bones the physics moves, and bones the capture lacks, keep
    /// their bind pose relative to their parent: in game those are the physics' output, not its input.
    /// </summary>
    public void PoseFromWorld(Func<string, Matrix4x4?> world)
    {
        var sim = SimulatedSet();
        var locals = new Matrix4x4[_names.Count];
        var w = new Matrix4x4[_names.Count];
        foreach (int i in _order)
        {
            int p = _parents[i];
            if (!sim[i] && world(_names[i]) is { } cw)
            {
                w[i] = cw;
                locals[i] = p >= 0 && Matrix4x4.Invert(w[p], out var inv) ? cw * inv : cw;
            }
            else
            {
                locals[i] = _bindLocal[i];
                w[i] = p >= 0 ? locals[i] * w[p] : locals[i];
            }
        }
        Compose(i => locals[i]);
    }
}
