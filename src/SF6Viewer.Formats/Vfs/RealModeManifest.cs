using System.Text.Json;

namespace SF6Viewer.Formats.Vfs;

/// <summary>
/// What real mode put into the game folder, kept in {game}/sf6mv_realmode/ (next to the files it moved aside), so any
/// copy of the viewer can undo it, also after a crash. While it exists <see cref="GameFileSystem"/> reads the game folder
/// as it was before: real mode's own files are not mistaken for installed mods.
/// </summary>
public sealed class RealModeManifest
{
    public const string FolderName = "sf6mv_realmode";

    public sealed class Entry
    {
        /// <summary>Path in the game folder, with /</summary>
        public string Path { get; set; } = "";
        /// <summary>The user's own file was moved to {FolderName}/backup/{Path}</summary>
        public bool HadFile { get; set; }
        /// <summary>The game rewrites this file itself (settings, logs): put back whatever is there now</summary>
        public bool Always { get; set; }
        /// <summary>What we wrote (0 = not written yet). A file that no longer matches belongs to someone else (a mod manager)</summary>
        public long Length { get; set; }
        public DateTime WrittenUtc { get; set; }
    }

    public List<Entry> Entries { get; set; } = [];
    /// <summary>Folders that weren't there before, with /</summary>
    public List<string> Folders { get; set; } = [];
    /// <summary>LooseFileLoader_Enabled as the user had it</summary>
    public bool LooseFirst { get; set; }

    public static string Dir(string root) => System.IO.Path.Combine(root, FolderName);
    public static string FilePath(string root) => System.IO.Path.Combine(Dir(root), "manifest.json");
    public static string Full(string root, string rel) => System.IO.Path.Combine(root, rel.Replace('/', System.IO.Path.DirectorySeparatorChar));
    public static string BackupPath(string root, string rel) => Full(System.IO.Path.Combine(Dir(root), "backup"), rel);

    private Dictionary<string, Entry>? _index;
    public Entry? Find(string rel) => (_index ??= Entries.ToDictionary(e => e.Path, StringComparer.OrdinalIgnoreCase)).GetValueOrDefault(rel);
    public Entry Add(Entry e) { Find(e.Path); Entries.Add(e); _index![e.Path] = e; return e; }

    /// <summary>The file at the entry's path is still the one real mode wrote</summary>
    public static bool IsOurs(string root, Entry e)
    {
        var f = new FileInfo(Full(root, e.Path));
        return f.Exists && f.Length == e.Length && f.LastWriteTimeUtc == e.WrittenUtc;
    }

    /// <summary>Where the user's own file for that path is now, or null when they have none</summary>
    public string? UserFile(string root, string rel)
    {
        var full = Full(root, rel);
        if (Find(rel) is not { } e) return File.Exists(full) ? full : null;
        var backup = BackupPath(root, rel);
        if (e.WrittenUtc == default) return e.HadFile ? File.Exists(backup) ? backup : File.Exists(full) ? full : null : null;
        if (File.Exists(full) && !IsOurs(root, e)) return full;
        return e.HadFile && File.Exists(full) && File.Exists(backup) ? backup : null;
    }

    public static RealModeManifest? Load(string root)
    {
        var f = FilePath(root);
        for (int i = 0; File.Exists(f); i++)
            try { return JsonSerializer.Deserialize<RealModeManifest>(File.ReadAllText(f)); }
            catch (IOException) when (i < 20) { Thread.Sleep(20); }   // being replaced just now
            catch (UnauthorizedAccessException) when (i < 20) { Thread.Sleep(20); }
        return null;
    }

    public void Save(string root)
    {
        Directory.CreateDirectory(Dir(root));
        var f = FilePath(root);
        File.WriteAllText(f + ".tmp", JsonSerializer.Serialize(this));
        for (int i = 0; ; i++)
            try { File.Move(f + ".tmp", f, true); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && i < 20) { Thread.Sleep(20); }
    }
}
