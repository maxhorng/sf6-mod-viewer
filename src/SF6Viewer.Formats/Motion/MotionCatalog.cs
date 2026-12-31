using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.Formats.Motion;

/// <param name="Label">Short name shown in the UI, e.g. "basic/idle"</param>
public sealed record MotlistEntry(string Label, string Path, FileLocation Location);

/// <summary>
/// Finds a character's motion lists. Paks store only hashes, so names come from a pattern list
/// (taken from the SF6 release file list) and each candidate is checked for existence.
/// Facial motion lists are left out (they drive the face rig, not the body).
/// </summary>
public static class MotionCatalog
{
    public const string MotlistVersion = "653";

    private static readonly Lazy<string[]> Patterns = new(() =>
    {
        using var s = typeof(MotionCatalog).Assembly.GetManifestResourceStream("motlist_patterns.txt")
            ?? throw new InvalidOperationException("Embedded motlist pattern list not found");
        using var reader = new StreamReader(s);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                     .Where(l => !l.StartsWith('#')).ToArray();
    });

    public static List<MotlistEntry> Find(GameFileSystem vfs, int character)
    {
        var c = character.ToString("000");
        var list = new List<MotlistEntry>();
        foreach (var pattern in Patterns.Value)
        {
            var rel = pattern.Replace("{C}", c);
            var path = $"natives/stm/product/animation/esf/esf{c}/v00/motionlist/{rel}.motlist.{MotlistVersion}";
            if (vfs.Locate(path) is { } loc)
                list.Add(new MotlistEntry(rel.Replace($"esf{c}v00_", "").Replace($"esf{c}_", ""), path, loc));
        }
        // Idle first: it's the natural default
        return list.OrderBy(e => e.Label.StartsWith("basic/idle") ? 0 : e.Label.StartsWith("etc/") ? 1 : e.Label.StartsWith("basic/") ? 2 : 3)
                   .ThenBy(e => e.Label, StringComparer.Ordinal).ToList();
    }

    /// <summary>Bank number → motion list of a .motbank.3</summary>
    public static List<(uint id, string list)> ReadBank(byte[] d)
    {
        var r = new List<(uint, string)>();
        if (d.Length < 0x34 || !d.AsSpan(4, 4).SequenceEqual("mbnk"u8)) return r;
        long table = BitConverter.ToInt64(d, 0x10);
        int count = BitConverter.ToInt32(d, 0x28);
        for (int i = 0; i < count && table > 0 && table + i * 24L + 24 <= d.Length; i++)
        {
            int at = (int)table + i * 24;
            long s = BitConverter.ToInt64(d, at);
            if (s <= 0 || s >= d.Length) continue;
            int e = (int)s;
            while (e + 1 < d.Length && (d[e] | d[e + 1]) != 0) e += 2;
            r.Add((BitConverter.ToUInt32(d, at + 8), System.Text.Encoding.Unicode.GetString(d, (int)s, e - (int)s)));
        }
        return r;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GameFileSystem, Dictionary<int, HashSet<uint>?>> BodyCache = new();

    /// <summary>The bones the fighter's own motions move: every bone of its idle motion list (null when it has none)</summary>
    public static HashSet<uint>? BodyBones(GameFileSystem vfs, int character)
    {
        var cache = BodyCache.GetOrCreateValue(vfs);
        lock (cache)
        {
            if (cache.TryGetValue(character, out var known)) return known;
            HashSet<uint>? bones = null;
            if (Find(vfs, character).FirstOrDefault(e => e.Label.StartsWith("basic/idle")) is { } idle)
            {
                try
                {
                    bones = MotlistFile.Read(vfs.ReadFile(idle.Path) ?? []).SelectMany(c => c.Bones).Select(b => b.BoneHash).ToHashSet();
                    if (bones.Count == 0) bones = null;
                }
                catch { bones = null; }
            }
            return cache[character] = bones;
        }
    }

    /// <summary>
    /// Whether a clip moves the fighter, not something else in the same motion list: a pet, a mount, a fairy, a prop
    /// (Cammy's cat "DEM_WIN_02_cat", a horse, a pen, a bomb...). Those animate a handful of bones, or bones the fighter
    /// doesn't have, and played on the fighter they make it twitch or stand still. Partial body layers (the hand poses)
    /// use only the fighter's bones and stay.
    /// </summary>
    public static bool IsFighterClip(MotionClip clip, HashSet<uint>? body)
    {
        if (body is null) return true;
        if (clip.Bones.Count < 10) return false;
        int hits = clip.Bones.Count(b => body.Contains(b.BoneHash));
        return hits == clip.Bones.Count || hits * 2 >= body.Count;
    }

    /// <summary>The fighter's own clips of a motion list (see <see cref="IsFighterClip"/>)</summary>
    public static List<MotionClip> ReadFighterClips(GameFileSystem vfs, int character, MotlistEntry entry)
    {
        var clips = MotlistFile.Read(vfs.ReadFile(entry.Path) ?? throw new FileNotFoundException(entry.Path));
        var body = BodyBones(vfs, character);
        return clips.Where(c => IsFighterClip(c, body)).ToList();
    }
}
