using System.IO.Compression;
using SF6Viewer.Formats.Hashing;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App.Editing;

/// <summary>
/// A fingerprint of every game file, so the next SF6 update shows which files Capcom changed (and which mods replace them).
/// It costs no file reading: each pak entry already carries a checksum of its unpacked content (two entries with the same
/// content have the same checksum however they are compressed), so the official paks' tables are the fingerprint.
/// Kept next to the program: game_fingerprint.bin (the game as it is now) and game_fingerprint_prev.bin (before the last
/// change of content). A new one is taken only when the official paks change; a Steam file check that rewrites the paks
/// with the same content updates the stamp but keeps the previous fingerprint.
/// </summary>
public static class GameFingerprint
{
    private const string Magic = "SF6FP1";
    public static string CurrentPath => Path.Combine(AppContext.BaseDirectory, "game_fingerprint.bin");
    public static string PreviousPath => Path.Combine(AppContext.BaseDirectory, "game_fingerprint_prev.bin");

    public sealed class Snapshot
    {
        public DateTime TakenUtc { get; init; }
        /// <summary>The official paks' names, sizes and times: a changed one means a new snapshot is due</summary>
        public string Stamp { get; set; } = "";
        public required Dictionary<ulong, (ulong checksum, long size)> Files { get; init; }
    }

    public sealed class Change
    {
        public List<ulong> Changed { get; } = [];
        public List<ulong> Added { get; } = [];
        public List<ulong> Removed { get; } = [];
        public bool Any => Changed.Count + Added.Count + Removed.Count > 0;
    }

    private static List<Formats.Pak.PakFile> Official(GameFileSystem vfs) => vfs.Paks.Where(vfs.IsOfficialPak).ToList();

    public static string StampOf(GameFileSystem vfs) =>
        string.Join("|", Official(vfs).Select(p => $"{Path.GetRelativePath(vfs.GameRoot, p.FilePath)}:{new FileInfo(p.FilePath).Length}:{p.LastWriteTimeUtc.Ticks}"));

    /// <summary>The game's files as the game reads them (the first official pak that has a file wins, as in the game)</summary>
    public static Snapshot Take(GameFileSystem vfs)
    {
        var files = new Dictionary<ulong, (ulong, long)>();
        foreach (var pak in Official(vfs))
            foreach (var (hash, e) in pak.Entries)
                files.TryAdd(hash, (e.Checksum, e.DecompressedSize));
        return new Snapshot { TakenUtc = DateTime.UtcNow, Stamp = StampOf(vfs), Files = files };
    }

    /// <summary>Takes a fingerprint when the official paks changed since the last one. Returns true when the content changed
    /// (the old fingerprint became the previous one).</summary>
    public static bool Update(GameFileSystem vfs)
    {
        var cur = Load(CurrentPath);
        string stamp = StampOf(vfs);
        if (cur is not null && cur.Stamp == stamp) return false;
        var now = Take(vfs);
        if (cur is not null && !Compare(cur, now).Any)
        {
            cur.Stamp = stamp;   // same content (a file check rewrote the paks): keep the date and the previous fingerprint
            Save(cur, CurrentPath);
            return false;
        }
        if (cur is not null) File.Copy(CurrentPath, PreviousPath, overwrite: true);
        Save(now, CurrentPath);
        return cur is not null;
    }

    public static Change Compare(Snapshot before, Snapshot after)
    {
        var c = new Change();
        foreach (var (h, a) in after.Files)
        {
            if (!before.Files.TryGetValue(h, out var b)) c.Added.Add(h);
            else if (a != b) c.Changed.Add(h);
        }
        foreach (var h in before.Files.Keys) if (!after.Files.ContainsKey(h)) c.Removed.Add(h);
        return c;
    }

    public static void Save(Snapshot s, string path)
    {
        var tmp = path + ".tmp";
        using (var fs = File.Create(tmp))
        using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
        using (var w = new BinaryWriter(gz))
        {
            w.Write(Magic);
            w.Write(s.TakenUtc.Ticks);
            w.Write(s.Stamp);
            w.Write(s.Files.Count);
            foreach (var (h, (ck, size)) in s.Files) { w.Write(h); w.Write(ck); w.Write(size); }
        }
        File.Move(tmp, path, overwrite: true);
    }

    public static Snapshot? Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var fs = File.OpenRead(path);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var r = new BinaryReader(gz);
            if (r.ReadString() != Magic) return null;
            var taken = new DateTime(r.ReadInt64(), DateTimeKind.Utc);
            var stamp = r.ReadString();
            int n = r.ReadInt32();
            var files = new Dictionary<ulong, (ulong, long)>(n);
            for (int i = 0; i < n; i++) files[r.ReadUInt64()] = (r.ReadUInt64(), r.ReadInt64());
            return new Snapshot { TakenUtc = taken, Stamp = stamp, Files = files };
        }
        catch { return null; }
    }

    /// <summary>A mod that replaces game files Capcom changed in the update: those files of the mod may be out of date</summary>
    public sealed record ModHit(string Mod, List<string> Changed, List<string> Removed);

    /// <summary>Which of these mods replace files that changed (or are gone) between the two fingerprints</summary>
    public static List<ModHit> ModsHit(Change change, IEnumerable<(string name, IEnumerable<string> files)> mods)
    {
        var changed = change.Changed.ToHashSet();
        var removed = change.Removed.ToHashSet();
        var hits = new List<ModHit>();
        foreach (var (name, files) in mods)
        {
            var c = new List<string>(); var r = new List<string>();
            foreach (var f in files.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ulong h = Murmur3.PathHash(f);
                if (changed.Contains(h)) c.Add(f); else if (removed.Contains(h)) r.Add(f);
            }
            if (c.Count + r.Count > 0) hits.Add(new ModHit(name, c, r));
        }
        return hits;
    }
}
