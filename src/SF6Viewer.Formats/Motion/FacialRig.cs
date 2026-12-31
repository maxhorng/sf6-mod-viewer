using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.Formats.Motion;

/// <summary>
/// SF6 facial animation. Facial clips (FCE_*) animate 210 control channels CBFA_000..CBFA_209: the weight of a
/// channel is its position Z x 100. The fighter's pose library "FCE_ROM" (in the *_rom motlist listed by
/// FCE_Init.motbank) holds, at frame i, how every face bone moves at full weight of channel CBFA_i (frame 0 is the
/// neutral face). The face is the bind pose plus the weighted sum of those offsets.
/// Facial clips are paired with body clips by name (esf001_DEM_WIN_01 ↔ FCE_DEM_WIN_01).
/// </summary>
public sealed partial class FacialRig
{
    private const int MaxChannels = 256;
    private static readonly Dictionary<uint, int> ChannelByHash = BuildChannels();

    /// <summary>Face bones moved by the rig (murmur3 name hashes)</summary>
    public uint[] BoneHashes { get; private set; } = [];
    private (int ch, Vector3 t, Quaternion r, Vector3 s)[][] _poses = [];
    private readonly List<MotionClip> _clips = [];
    private readonly Dictionary<string, MotionClip?> _match = new(StringComparer.Ordinal);
    private readonly Dictionary<MotionClip, (int ch, BoneAnim anim)[]> _channels = [];
    private MotionClip? _idle, _attack, _damage;

    public int ClipCount => _clips.Count;

    private static Dictionary<uint, int> BuildChannels()
    {
        var d = new Dictionary<uint, int>();
        for (int i = 0; i < MaxChannels; i++) d[MotlistFile.BoneHash($"CBFA_{i:000}")] = i;
        return d;
    }

    [GeneratedRegex(@"Product/[A-Za-z0-9_/]+\.motlist", RegexOptions.IgnoreCase)]
    private static partial Regex MotlistPath();

    private static IEnumerable<string> MotlistsIn(byte[] motbank) =>
        MotlistPath().Matches(Encoding.Unicode.GetString(motbank)).Select(m => $"natives/stm/{m.Value.ToLowerInvariant()}.{MotionCatalog.MotlistVersion}");

    /// <summary>Loads the fighter's facial rig and facial clips; null when the fighter has none.</summary>
    public static FacialRig? Load(GameFileSystem vfs, int character)
    {
        string c = character.ToString("000");
        string dir = $"natives/stm/product/animation/esf/esf{c}/v00/";
        var init = vfs.ReadFile(dir + "fce_init.motbank.3");
        if (init is null) return null;
        // The pose library: the clip "FCE_ROM" in this fighter's *_rom / FCE_RangeOfMotion motlist
        // (prefer the battle one over the World Tour "raid_" variant)
        MotionClip? rom = null;
        foreach (var path in MotlistsIn(init).Where(p => p.Contains($"/esf{c}/")).OrderBy(p => p.Contains("raid_") ? 1 : 0))
        {
            if (vfs.ReadFile(path) is not { } data) continue;
            try { rom = MotlistFile.Read(data).FirstOrDefault(cl => cl.Name.Equals("FCE_ROM", StringComparison.OrdinalIgnoreCase) && cl.Bones.Count > 0); }
            catch { /* try the next */ }
            if (rom is not null) break;
        }
        if (rom is null || rom.Bones.Count == 0) return null;

        var rig = new FacialRig();
        var hashes = new List<uint>();
        var poses = new List<(int, Vector3, Quaternion, Vector3)[]>();
        foreach (var b in rom.Bones)
        {
            int frames = Math.Max(b.Position?.Values.Length ?? 0, Math.Max(b.Rotation?.Values.Length ?? 0, b.Scale?.Values.Length ?? 0));
            var list = new List<(int, Vector3, Quaternion, Vector3)>();
            for (int f = 1; f < Math.Min(frames, MaxChannels); f++)
            {
                var t = b.Position is { } P && f < P.Values.Length ? P.Values[f] : Vector3.Zero;
                var r = b.Rotation is { } R && f < R.Values.Length ? R.Values[f] : Quaternion.Identity;
                var s = b.Scale is { } S && f < S.Values.Length ? S.Values[f] : Vector3.One;
                if (r.W < 0) r = -r;
                if (t.LengthSquared() < 1e-12f && Math.Abs(r.W - 1) < 1e-7f && (s - Vector3.One).LengthSquared() < 1e-10f) continue;
                list.Add((f, t, r, s));
            }
            if (list.Count == 0) continue;
            hashes.Add(b.BoneHash);
            poses.Add([.. list]);
        }
        rig.BoneHashes = [.. hashes];
        rig._poses = [.. poses];

        // Facial clips the game plays in battle and on the win / lose screens (the _En banks are English lip sync)
        var seen = new HashSet<string>();
        foreach (var bank in new[] { "fce_battle", "fce_winlose" })
        {
            if (vfs.ReadFile(dir + bank + ".motbank.3") is not { } data) continue;
            foreach (var (id, list) in MotionCatalog.ReadBank(data))
            {
                var path = $"natives/stm/{list.ToLowerInvariant()}.{MotionCatalog.MotlistVersion}";
                if (path.Contains("rom.motlist") || path.Contains("rangeofmotion") || !seen.Add(path) || vfs.ReadFile(path) is not { } ml) continue;
                try { foreach (var cl in MotlistFile.Read(ml).Where(cl => cl.Bones.Count > 0)) { cl.Bank = id; rig._clips.Add(cl); } }
                catch { /* skip a list we can't read */ }
            }
        }
        rig._idle = rig.ByCore("BAS_IDLE_LOOP") ?? rig.ByCore("STD_IDLING_LOOP")
                    ?? rig._clips.FirstOrDefault(cl => Core(cl.Name) is var k && k.Contains("IDL") && k.EndsWith("LOOP"));
        rig._attack = rig.ByCore("ATK");
        rig._damage = rig.ByCore("DMG_L");
        return rig;
    }

    private static string Core(string name)
    {
        var n = name.ToUpperInvariant();
        n = Regex.Replace(n, @"^(ESF\d{3}_|FCE_)", "");
        n = Regex.Replace(n, @"^\d{4}_", "");
        return n;
    }

    private MotionClip? ByCore(string core) => _clips.FirstOrDefault(c => Core(c.Name) == core);

    /// <summary>The facial clip for a body clip and the frame to sample it at.</summary>
    public (MotionClip? clip, float frame) Match(MotionClip body, float frame)
    {
        if (!_match.TryGetValue(body.Name, out var face))
        {
            string core = Core(body.Name), noBas = core.Replace("BAS_", "");
            face = _clips.FirstOrDefault(c => Core(c.Name) == core) ?? _clips.FirstOrDefault(c => Core(c.Name).Replace("BAS_", "") == noBas)
                // A variant of a move with a facial clip of its own (SPA_HADOSHO_L → FCE_SPA_HADOSHO): the longest prefix
                ?? _clips.Where(c => Core(c.Name) is { Length: >= 6 } fc && core.StartsWith(fc + "_", StringComparison.Ordinal))
                         .OrderByDescending(c => c.Name.Length).FirstOrDefault();
            _match[body.Name] = face;
        }
        if (face is not null) return (face, frame);
        // No facial clip of its own: a generic face for the kind of move, the idle face otherwise
        string u = body.Name.ToUpperInvariant();
        var generic = u.Contains("DMG") || u.Contains("DRD") || u.Contains("STUN") ? _damage
                    : u.Contains("_ATK_") || u.Contains("_SPA_") || u.Contains("_SAA_") || u.Contains("_THW_") ? _attack
                    : null;
        if (generic is not null) return (generic, Math.Min(frame, generic.FrameCount));
        return _idle is null ? (null, 0) : (_idle, frame % Math.Max(_idle.FrameCount, 1));
    }

    /// <summary>Channel weights of a facial clip at a frame (accumulated into <paramref name="w"/> scaled by <paramref name="scale"/>).</summary>
    public void Weights(MotionClip face, float frame, float[] w, float scale = 1)
    {
        if (!_channels.TryGetValue(face, out var ch))
        {
            ch = [.. face.Bones.Where(b => ChannelByHash.ContainsKey(b.BoneHash)).Select(b => (ChannelByHash[b.BoneHash], b))];
            _channels[face] = ch;
        }
        foreach (var (i, anim) in ch)
            if (anim.SamplePosition(frame) is { } p) w[i] += p.Z * 100f * scale;
    }

    public static float[] NewWeights() => new float[MaxChannels];

    /// <summary>Adds the face offsets of rig bone <paramref name="k"/> for the channel weights to a local transform.</summary>
    public void Apply(int k, float[] w, ref Vector3 s, ref Quaternion r, ref Vector3 t)
    {
        var dt = Vector3.Zero; var ds = Vector3.Zero; var dq = Quaternion.Identity;
        foreach (var (ch, pt, pr, ps) in _poses[k])
        {
            float a = w[ch];
            if (a == 0) continue;
            dt += pt * a;
            ds += (ps - Vector3.One) * a;
            dq = Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, pr, a)) * dq;
        }
        t += dt;
        s *= Vector3.One + ds;
        r = Quaternion.Normalize(r * dq);   // offset in the bone's own space
    }
}
