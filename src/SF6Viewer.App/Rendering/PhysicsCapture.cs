using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace SF6Viewer.App.Rendering;

/// <summary>
/// A recording of the game's joints (tools/reframework/sf6viewer_capture.lua): per frame, the world position and rotation of
/// every joint of the fighters. Used to compare the viewer's hair / cloth physics with the game's (developer tool).
/// </summary>
public sealed class PhysicsCapture
{
    /// <summary>Joint names of one fighter (all its objects merged; the first object that has a name wins)</summary>
    public List<string> Names { get; } = [];
    /// <summary>Per frame: world matrix of each joint in <see cref="Names"/></summary>
    public List<Matrix4x4[]> Frames { get; } = [];
    /// <summary>Per frame: seconds since the recording started (game time as the script saw it)</summary>
    public List<float> Times { get; } = [];

    /// <param name="prefix">Path up to "_header.txt", e.g. ...\take_20261206_183045</param>
    /// <param name="fighter">Object name prefix, e.g. esf004v00</param>
    /// <param name="preferredBones">Optional skeleton bone names to disambiguate mirror matches or hidden clones.</param>
    public static PhysicsCapture Load(string prefix, string fighter, IEnumerable<string>? preferredBones = null)
    {
        var cap = new PhysicsCapture();
        var objJoints = new Dictionary<int, List<string>>();
        var objNames = new Dictionary<int, string>();
        foreach (var line in File.ReadLines(prefix + "_header.txt"))
        {
            var f = line.Split(' ');
            if (f[0] == "O" && f[2].StartsWith(fighter, StringComparison.OrdinalIgnoreCase))
            {
                int id = int.Parse(f[1]);
                objJoints[id] = [];
                objNames[id] = f[2];
            }
            else if (f[0] == "J" && objJoints.TryGetValue(int.Parse(f[1]), out var list)) list.Add(f[3]);
        }

        // Split into per-fighter instances when a mirror match or clone repeats object names (e.g. two esf013v00_00 or
        // three esf028v00_00). Pick the instance that best matches preferredBones, preferring the later/active fighter on ties.
        var instances = new List<List<int>>();
        var curInst = new List<int>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (int o in objJoints.Keys.OrderBy(k => k))
        {
            if (seenNames.Contains(objNames[o]) && curInst.Count > 0)
            {
                instances.Add(curInst);
                curInst = [];
                seenNames.Clear();
            }
            curInst.Add(o);
            seenNames.Add(objNames[o]);
        }
        if (curInst.Count > 0) instances.Add(curInst);

        var prefSet = preferredBones is null ? null : new HashSet<string>(preferredBones, StringComparer.Ordinal);
        List<int> chosen = instances.Count > 0 ? instances[^1] : [];
        if (instances.Count > 1 && prefSet is not null)
        {
            // Keep the last instance among those achieving the highest bone-name overlap (later instance = active fighter over hidden clones)
            int bestScore = -1;
            foreach (var inst in instances)
            {
                int score = inst.SelectMany(o => objJoints[o]).Distinct(StringComparer.Ordinal).Count(prefSet.Contains);
                if (score >= bestScore) { bestScore = score; chosen = inst; }
            }
        }

        // Joint slot of each (object, joint) in the chosen instance: the first object with a name owns it
        var index = new Dictionary<string, int>();
        var slots = new Dictionary<int, int[]>();
        foreach (int o in chosen)
        {
            var names = objJoints[o];
            var s = new int[names.Count];
            for (int j = 0; j < names.Count; j++)
            {
                if (index.TryGetValue(names[j], out int k)) { s[j] = -1; continue; }
                index[names[j]] = s[j] = cap.Names.Count;
                cap.Names.Add(names[j]);
            }
            slots[o] = s;
        }

        Matrix4x4[]? cur = null;
        var parts = Directory.GetFiles(Path.GetDirectoryName(prefix)!, Path.GetFileName(prefix) + "_part*.txt").Order(StringComparer.Ordinal);
        foreach (var file in parts)
            foreach (var line in File.ReadLines(file))
            {
                if (line.StartsWith("F ")) { cur = new Matrix4x4[cap.Names.Count]; cap.Frames.Add(cur); cap.Times.Add(float.Parse(line.Split(' ')[2], CultureInfo.InvariantCulture)); continue; }
                if (!line.StartsWith("P ") || cur is null) continue;
                var f = line.Split(' ');
                if (!slots.TryGetValue(int.Parse(f[1]), out var s)) continue;
                for (int j = 0; j < s.Length && 2 + j * 7 + 6 < f.Length; j++)
                {
                    if (s[j] < 0) continue;
                    int b = 2 + j * 7;
                    float V(int k) => float.Parse(f[b + k], CultureInfo.InvariantCulture);
                    var q = Quaternion.Normalize(new Quaternion(V(3), V(4), V(5), V(6)));
                    cur[s[j]] = Matrix4x4.CreateFromQuaternion(q) * Matrix4x4.CreateTranslation(V(0), V(1), V(2));
                }
            }
        return cap;
    }
}

/// <summary>--physcmp: drives the viewer's skeleton with a game capture and measures how far its physics bones are from the game's.</summary>
public static partial class PhysicsCompare
{
    /// <summary>Runs the comparison once per knob set ("a=1;b=2" each) and prints one line per set (fitting).</summary>
    public static void Sweep(Skeleton sk, PhysicsCapture cap, IEnumerable<string> specs)
    {
        foreach (var spec in specs)
        {
            Skeleton.Tune = new Skeleton.PhysTune().With(spec);
            var (err, tip, groups) = Measure(sk, cap, 1f, 30);
            Console.WriteLine($"{err,6:F2} deg dyn {LastDynamics,5:F1} {tip * 100,6:F2} cm clip g{LastClip.game:F1}% v{LastClip.view:F1}% | {groups} | {spec}");
        }
        Skeleton.Tune = new();
    }

    /// <summary>
    /// Coordinate descent over the knobs: each round tries every knob a step up and down, keeps what lowers the mean error
    /// over all captures, and halves the steps when nothing helps.
    /// </summary>
    public static void Fit(List<(string label, Skeleton sk, PhysicsCapture cap)> sets, string start, (string knob, float step, float min, float max)[] knobs, int rounds = 8)
    {
        var cur = knobs.ToDictionary(k => k.knob, k => (float)typeof(Skeleton.PhysTune).GetField(k.knob)!.GetValue(new Skeleton.PhysTune().With(start))!);
        var steps = knobs.ToDictionary(k => k.knob, k => k.step);
        string Spec(Dictionary<string, float> v) => start + ";" + string.Join(";", v.Select(kv => $"{kv.Key}={kv.Value.ToString(CultureInfo.InvariantCulture)}"));
        double Eval(Dictionary<string, float> v)
        {
            Skeleton.Tune = new Skeleton.PhysTune().With(Spec(v));
            return sets.Average(s => { var m = Measure(s.sk, s.cap, 1f, 30); return m.err + DynWeight * LastDynamics; });
        }
        double best = Eval(cur);
        Console.WriteLine($"start {best:F2} | {Spec(cur)}");
        for (int r = 0; r < rounds; r++)
        {
            bool any = false;
            foreach (var (knob, _, min, max) in knobs)
                foreach (int sign in new[] { 1, -1 })
                {
                    var trial = new Dictionary<string, float>(cur) { [knob] = Math.Clamp(cur[knob] + sign * steps[knob], min, max) };
                    if (trial[knob] == cur[knob]) continue;
                    double e = Eval(trial);
                    if (e < best - 0.01) { best = e; cur = trial; any = true; Console.WriteLine($"  {best:F2} | {knob}={cur[knob]}"); break; }
                }
            if (!any) foreach (var k in steps.Keys.ToList()) steps[k] *= 0.5f;
            Console.WriteLine($"round {r + 1}: {best:F2} | {Spec(cur)}");
        }
        Skeleton.Tune = new Skeleton.PhysTune().With(Spec(cur));
        foreach (var (label, sk, cap) in sets) { var m = Measure(sk, cap, 1f, 30); Console.WriteLine($"{label}: {m.err:F2} deg, dyn {LastDynamics:F1}, {m.tip * 100:F2} cm, inside body game {LastClip.game:F1}% viewer {LastClip.view:F1}% | {m.groups}"); }
        Skeleton.Tune = new();
    }

    /// <summary>Last Measure: % of segment samples whose tail is inside the body (game, viewer)</summary>
    public static (double game, double view) LastClip;
    /// <summary>Last Measure: mean over groups of |swing difference| + 4·|angular speed difference| (degrees)</summary>
    public static double LastDynamics;
    private static readonly double DynWeight = double.Parse(Environment.GetEnvironmentVariable("SF6_DYNW") ?? "0.5", CultureInfo.InvariantCulture);
    public static bool Diag = Environment.GetEnvironmentVariable("SF6_COLDIAG") is not null;

    /// <summary>Mean angle error over all segments, mean tip error (m), and the worst groups.</summary>
    public static (double err, double tip, string groups) Measure(Skeleton sk, PhysicsCapture cap, float amount, int warmup)
    {
        var capIndex = cap.Names.Select((n, i) => (n, i)).ToDictionary(x => x.n, x => x.i);
        var filter = Environment.GetEnvironmentVariable("SF6_FILTER") is { } fl ? new Regex(fl, RegexOptions.IgnoreCase) : null;
        var segments = sk.PhysicsSegments().Where(s => capIndex.ContainsKey(sk.Names[s.head]) && capIndex.ContainsKey(sk.Names[s.tail])
                                                      && (filter is null || filter.IsMatch(sk.Names[s.head]))).ToList();
        var byGroup = new Dictionary<string, (double e, int n)>();
        // Per group: [game swing from static, viewer swing, game angular speed, viewer angular speed, samples]
        var dyn = new Dictionary<string, double[]>();
        var prevGame = new Vector3[sk.Count]; var prevView = new Vector3[sk.Count]; var stat = new Vector3[sk.Count];
        double err = 0, tip = 0; int n = 0;
        int gameIn = 0, viewIn = 0;
        sk.ResetPhysics();
        for (int fi = 0; fi < cap.Frames.Count; fi++)
        {
            var frame = cap.Frames[fi];
            sk.PoseFromWorld(name => capIndex.TryGetValue(name, out int k) ? frame[k] : null);
            // FrameTime 0: one 60 Hz step per captured frame; 1: the recorded clock time between frames
            float dt = Skeleton.Tune.FrameTime > 0 && fi > 0 ? Math.Clamp(cap.Times[fi] - cap.Times[fi - 1], 1e-3f, 0.1f) : 1f / 60f;
            foreach (var (h, t) in segments) stat[t] = sk.World[t].Translation - sk.World[h].Translation;
            sk.Simulate(dt, amount);
            if (fi < warmup) continue;
            foreach (var (h, t) in segments)
            {
                var gh = frame[capIndex[sk.Names[h]]].Translation; var gt = frame[capIndex[sk.Names[t]]].Translation;
                float a = Angle(gt - gh, sk.World[t].Translation - sk.World[h].Translation);
                err += a; tip += Vector3.Distance(gt, sk.World[t].Translation); n++;
                // Clipping: the tail more than 1 cm inside the body colliders (game's tail vs the viewer's)
                if (sk.Penetration(h, gt) > 0.01f) gameIn++;
                if (Diag) { sk.RecordHits(h, gt); sk.RecordModes(h, gt); }
                if (sk.Penetration(h, sk.World[t].Translation) > 0.01f) viewIn++;
                var key = Family(sk.Names[h]);
                var (ge, gn) = byGroup.GetValueOrDefault(key);
                byGroup[key] = (ge + a, gn + 1);
                var gd = gt - gh; var vd = sk.World[t].Translation - sk.World[h].Translation;
                if (!dyn.TryGetValue(key, out var dy)) dyn[key] = dy = new double[5];
                dy[0] += Angle(gd, stat[t]); dy[1] += Angle(vd, stat[t]);
                if (fi > warmup) { dy[2] += Angle(gd, prevGame[t]); dy[3] += Angle(vd, prevView[t]); }
                dy[4]++;
                prevGame[t] = gd; prevView[t] = vd;
            }
        }
        if (Diag)
            foreach (var (k, v) in sk.ColliderHits.OrderByDescending(kv => kv.Value.hits).Take(25))
                Console.WriteLine($"  game inside: {v.hits,5} x, mean {v.depth / v.hits * 100:F1} cm | {k}");
        if (Diag)
            for (int mode = 0; mode < 6; mode++)
                Console.WriteLine($"  offset mode {mode}: inside {sk.ModeHits[mode, 0]}, touching {sk.ModeHits[mode, 1]}");
        LastClip = (gameIn * 100.0 / Math.Max(1, n), viewIn * 100.0 / Math.Max(1, n));
        var groups = string.Join(" ", byGroup.OrderBy(kv => kv.Key).Select(kv =>
        {
            var d = dyn[kv.Key];
            return $"{kv.Key} {kv.Value.e / kv.Value.n:F0} (swing {d[0] / d[4]:F0}/{d[1] / d[4]:F0} speed {d[2] / d[4]:F1}/{d[3] / d[4]:F1})";
        }));
        // Liveliness mismatch: how differently far and fast the viewer swings than the game, averaged over groups
        LastDynamics = dyn.Count == 0 ? 0 : dyn.Values.Average(d => Math.Abs(d[0] - d[1]) / d[4] + 4 * Math.Abs(d[2] - d[3]) / d[4]);
        return (err / Math.Max(1, n), tip / Math.Max(1, n), groups);
    }

    // L_SkirtBack_CH_01_03 → SkirtBack (both sides, all strands)
    private static string Family(string bone)
    {
        var g = GroupName(bone);
        if (g.StartsWith("L_") || g.StartsWith("R_")) g = g[2..];
        return g.Replace("_CH", "");
    }

    public static void Run(Skeleton sk, PhysicsCapture cap, string? csvPath, float amount = 1f, int warmup = 30)
    {
        var capIndex = cap.Names.Select((n, i) => (n, i)).ToDictionary(x => x.n, x => x.i);
        var segments = sk.PhysicsSegments().Where(s => capIndex.ContainsKey(sk.Names[s.head]) && capIndex.ContainsKey(sk.Names[s.tail])).ToList();
        Console.WriteLine($"capture: {cap.Frames.Count} frames, {cap.Names.Count} joints; viewer: {sk.Count} bones, {segments.Count} compared segments");

        // Sanity: a non-simulated bone's captured position vs its parent's capture + bind offset (checks conventions)
        var sim = sk.SimulatedSet();
        double sanity = 0; int sanityN = 0;
        var f0 = cap.Frames[cap.Frames.Count / 2];
        for (int i = 0; i < sk.Count; i++)
        {
            int p = sk.Parent(i);
            if (p < 0 || sim[i] || !capIndex.TryGetValue(sk.Names[i], out int ci) || !capIndex.TryGetValue(sk.Names[p], out int cp)) continue;
            var predicted = (sk.BindLocal(i) * f0[cp]).Translation;
            sanity += Vector3.Distance(predicted, f0[ci].Translation); sanityN++;
        }
        Console.WriteLine($"convention check: mean |bind offset - capture| over {sanityN} bones = {sanity / Math.Max(1, sanityN) * 100:F2} cm");

        var groups = segments.GroupBy(s => GroupName(sk.Names[s.head])).ToList();
        // Per group: angle game↔viewer, game↔static (how far the game swings), viewer↔static (how far the viewer swings), tip distance
        var acc = new Dictionary<string, double[]>();
        foreach (var g in groups) acc[g.Key] = new double[5];
        var csv = csvPath is null ? null : new StringBuilder("frame,bone,gameX,gameY,gameZ,viewX,viewY,viewZ,staticX,staticY,staticZ\n");
        var staticDir = new Vector3[sk.Count];
        var staticTail = new Vector3[sk.Count];

        sk.ResetPhysics();
        for (int fi = 0; fi < cap.Frames.Count; fi++)
        {
            var frame = cap.Frames[fi];
            sk.PoseFromWorld(name => capIndex.TryGetValue(name, out int k) ? frame[k] : null);
            foreach (var (h, t) in segments) { staticDir[t] = sk.World[t].Translation - sk.World[h].Translation; staticTail[t] = sk.World[t].Translation; }
            sk.Simulate(1f / 60f, amount);
            if (fi < warmup) continue;
            foreach (var g in groups)
            {
                var a = acc[g.Key];
                foreach (var (h, t) in g)
                {
                    var gh = frame[capIndex[sk.Names[h]]].Translation; var gt = frame[capIndex[sk.Names[t]]].Translation;
                    var vh = sk.World[h].Translation; var vt = sk.World[t].Translation;
                    a[0] += Angle(gt - gh, vt - vh); a[1] += Angle(gt - gh, staticDir[t]); a[2] += Angle(vt - vh, staticDir[t]);
                    a[3] += Vector3.Distance(gt, vt); a[4]++;
                    csv?.Append(CultureInfo.InvariantCulture, $"{fi},{sk.Names[t]},{gt.X:F4},{gt.Y:F4},{gt.Z:F4},{vt.X:F4},{vt.Y:F4},{vt.Z:F4},{staticTail[t].X:F4},{staticTail[t].Y:F4},{staticTail[t].Z:F4}\n");
                }
            }
        }

        Console.WriteLine($"{"group",-28} {"segs",4} {"err deg",8} {"game swing",10} {"view swing",10} {"tip err cm",10}");
        var tot = new double[5];
        foreach (var g in groups.OrderBy(g => g.Key))
        {
            var a = acc[g.Key];
            Console.WriteLine($"{g.Key,-28} {g.Count(),4} {a[0] / a[4],8:F1} {a[1] / a[4],10:F1} {a[2] / a[4],10:F1} {a[3] / a[4] * 100,10:F2}");
            for (int k = 0; k < 5; k++) tot[k] += a[k];
        }
        Console.WriteLine($"{"ALL",-28} {segments.Count,4} {tot[0] / tot[4],8:F1} {tot[1] / tot[4],10:F1} {tot[2] / tot[4],10:F1} {tot[3] / tot[4] * 100,10:F2}");
        if (csv is not null) File.WriteAllText(csvPath!, csv.ToString());
    }

    private static float Angle(Vector3 a, Vector3 b)
    {
        float la = a.Length(), lb = b.Length();
        if (la < 1e-6f || lb < 1e-6f) return 0;
        return MathF.Acos(Math.Clamp(Vector3.Dot(a, b) / (la * lb), -1f, 1f)) * 180f / MathF.PI;
    }

    // L_Hair_CH_00_01 → L_Hair_CH_00
    private static string GroupName(string bone) => GroupRegex().Replace(bone, "");

    [GeneratedRegex(@"(_\d+|_end)+$", RegexOptions.IgnoreCase)]
    private static partial Regex GroupRegex();
}
