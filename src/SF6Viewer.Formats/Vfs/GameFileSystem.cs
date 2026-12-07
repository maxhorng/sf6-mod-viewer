using SF6Viewer.Formats.Hashing;
using SF6Viewer.Formats.Pak;
using System.Text.RegularExpressions;

namespace SF6Viewer.Formats.Vfs;

public enum FileOrigin { Loose, Pak }

public sealed record FileLocation(string Path, FileOrigin Origin, string Container, DateTime TimestampUtc);

/// <summary>
/// RE Engine virtual file system. Lookup order matches the game:
///   1. Paks: patch paks, highest patch number first (re_chunk_000.pak.patch_012.pak > patch_011 > ...), then base paks
///   2. Loose files under {root}/natives/...  (where Fluffy Mod Manager writes mods)
/// The engine reads a loose file only when no pak has the path. Fluffy Mod Manager installs a mod by writing it
/// loose and invalidating that path's pak entry; a loose file whose pak entry is still valid (left over from an
/// uninstalled mod) is never seen by the game. With REFramework's LooseFileLoader on, loose files win instead.
/// Loose files are read from disk on every call, so a reload always sees the newest mod.
/// </summary>
public sealed partial class GameFileSystem : IDisposable
{
    private readonly PakKeys? _keys;
    private List<PakFile> _paks = [];

    public string GameRoot { get; }
    public IReadOnlyList<PakFile> Paks => _paks;
    public List<string> Warnings { get; } = [];

    private GameFileSystem(string root, PakKeys? keys) { GameRoot = root; _keys = keys; }

    public static GameFileSystem Open(string gameRoot, PakKeys? keys = null)
    {
        if (!Directory.Exists(gameRoot)) throw new DirectoryNotFoundException(gameRoot);
        var vfs = new GameFileSystem(Path.GetFullPath(gameRoot), keys);
        vfs.LoadPaks();
        return vfs;
    }

    /// <summary>Reopens paks whose timestamp changed, or that are new (Fluffy may write patch paks), and drops removed ones.</summary>
    public bool RefreshPaks()
    {
        var current = DiscoverPakPaths();
        bool changed = current.Count != _paks.Count
            || current.Where((p, i) => !string.Equals(p, _paks[i].FilePath, StringComparison.OrdinalIgnoreCase)
                                      || File.GetLastWriteTimeUtc(p) != _paks[i].LastWriteTimeUtc).Any();
        if (changed) LoadPaks();
        return changed;
    }

    private void LoadPaks()
    {
        foreach (var p in _paks) p.Dispose();
        Warnings.Clear();
        var list = new List<PakFile>();
        foreach (var path in DiscoverPakPaths())
        {
            try { list.Add(PakFile.Open(path, _keys)); }
            catch (Exception ex) { Warnings.Add($"{Path.GetFileName(path)}: {ex.Message}"); }
        }
        _paks = list;
    }

    /// <summary>Lists paks from highest to lowest priority.</summary>
    private List<string> DiscoverPakPaths()
    {
        var files = Directory.EnumerateFiles(GameRoot, "*.pak", SearchOption.TopDirectoryOnly).ToList();
        foreach (var sub in new[] { "dlc", "pdlc" })
        {
            var dir = Path.Combine(GameRoot, sub);
            if (Directory.Exists(dir)) files.AddRange(Directory.EnumerateFiles(dir, "*.pak", SearchOption.AllDirectories));
        }

        return files
            .OrderByDescending(PatchNumber)
            .ThenByDescending(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int PatchNumber(string path)
    {
        var m = PatchRegex().Match(Path.GetFileName(path));
        return m.Success ? int.Parse(m.Groups[1].Value) : -1;
    }

    [GeneratedRegex(@"\.patch_(\d+)\.pak$", RegexOptions.IgnoreCase)]
    private static partial Regex PatchRegex();

    private string LoosePath(string vpath) => Path.Combine(GameRoot, vpath.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>REFramework's LooseFileLoader (re2_fw_config.txt) makes the game prefer loose files over paks.</summary>
    public bool LooseFirst
    {
        get
        {
            try
            {
                var cfg = Path.Combine(GameRoot, "re2_fw_config.txt");
                var stamp = File.Exists(cfg) ? File.GetLastWriteTimeUtc(cfg) : DateTime.MinValue;
                if (stamp != _looseCfgStamp)
                {
                    _looseCfgStamp = stamp;
                    _looseFirst = stamp != DateTime.MinValue && File.ReadLines(cfg).Any(l =>
                        l.Replace(" ", "").Equals("LooseFileLoader_Enabled=true", StringComparison.OrdinalIgnoreCase));
                }
            }
            catch (IOException) { }
            return _looseFirst;
        }
    }
    private bool _looseFirst;
    private DateTime _looseCfgStamp = DateTime.MaxValue;

    private PakFile? PakWith(ulong hash)
    {
        foreach (var pak in _paks)
            if (pak.Contains(hash)) return pak;
        return null;
    }

    // ------------------------------------------------------------ imported mod (not installed)

    private List<string> _overlayDirs = [];
    private List<PakFile> _overlayPaks = [];

    /// <summary>Folders of an imported mod (each holding natives/ and/or .pak files), read before the game's files</summary>
    public IReadOnlyList<string> OverlayDirs => _overlayDirs;

    /// <summary>
    /// Shows a mod without installing it: its loose files and paks win over everything else, as if it were the
    /// last mod installed. Several folders = several options of one mod; the first wins. Empty / null removes it.
    /// </summary>
    public void SetOverlay(IEnumerable<string>? dirs)
    {
        foreach (var p in _overlayPaks) p.Dispose();
        _overlayPaks = [];
        _overlayDirs = (dirs ?? []).Where(Directory.Exists).Select(Path.GetFullPath).ToList();
        foreach (var dir in _overlayDirs)
            foreach (var path in Directory.EnumerateFiles(dir, "*.pak", SearchOption.TopDirectoryOnly).OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase))
            {
                try { _overlayPaks.Add(PakFile.Open(path, _keys)); }
                catch (Exception ex) { Warnings.Add($"{Path.GetFileName(path)}: {ex.Message}"); }
            }
    }

    private string? OverlayFile(string vpath)
    {
        foreach (var dir in _overlayDirs)
        {
            var f = Path.Combine(dir, vpath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(f)) return f;
        }
        return null;
    }

    private PakFile? OverlayPakWith(ulong hash) => _overlayPaks.FirstOrDefault(p => p.Contains(hash));

    public FileLocation? Locate(string vpath)
    {
        vpath = PathUtil.Normalize(vpath);
        if (OverlayFile(vpath) is { } of) return new FileLocation(vpath, FileOrigin.Loose, of, File.GetLastWriteTimeUtc(of));
        if (_overlayPaks.Count > 0 && OverlayPakWith(Murmur3.PathHash(vpath)) is { } op) return new FileLocation(vpath, FileOrigin.Pak, op.FilePath, op.LastWriteTimeUtc);
        var loose = LoosePath(vpath);
        var pak = LooseFirst && File.Exists(loose) ? null : PakWith(Murmur3.PathHash(vpath));
        if (pak is not null) return new FileLocation(vpath, FileOrigin.Pak, pak.FilePath, pak.LastWriteTimeUtc);
        if (File.Exists(loose)) return new FileLocation(vpath, FileOrigin.Loose, loose, File.GetLastWriteTimeUtc(loose));
        return null;
    }

    /// <summary>
    /// Where a file comes from a mod rather than the game: a loose file (Fluffy's usual install), an imported mod, or a
    /// mod pak. Fluffy installs pak mods as the next re_chunk_000.pak.patch_NNN.pak, just like game updates; a mod pak
    /// holds a few hundred files at most, while the game's own paks hold thousands.
    /// </summary>
    public bool IsModFile(FileLocation loc)
    {
        if (loc.Origin == FileOrigin.Loose) return true;
        if (_overlayPaks.Any(p => p.FilePath == loc.Container)) return true;
        var pak = _paks.FirstOrDefault(p => p.FilePath == loc.Container);
        if (pak is null) return false;
        // Official DLC paks under dlc/ or pdlc/ are never mods (even small pdlc paks with < 3000 entries)
        if (!string.Equals(Path.GetDirectoryName(pak.FilePath), GameRoot, StringComparison.OrdinalIgnoreCase)) return false;
        return pak.Entries.Count < ModPakMaxEntries && !Path.GetFileName(pak.FilePath).Equals("re_chunk_000.pak", StringComparison.OrdinalIgnoreCase);
    }

    private const int ModPakMaxEntries = 3000;

    /// <summary>A loose file the game never reads, because a pak still has a valid entry for its path.</summary>
    public bool IsShadowedLoose(string vpath)
    {
        vpath = PathUtil.Normalize(vpath);
        return !LooseFirst && File.Exists(LoosePath(vpath)) && PakWith(Murmur3.PathHash(vpath)) is not null;
    }

    public bool Exists(string vpath) => Locate(vpath) is not null;

    /// <summary>
    /// Mod files (imported mod and loose files) directly in a virtual folder whose names end with <paramref name="suffix"/>,
    /// as virtual paths. Pak contents can't be listed by folder, so only mods are found.
    /// </summary>
    public List<string> ListModFiles(string vdir, string suffix)
    {
        vdir = PathUtil.Normalize(vdir).TrimEnd('/');
        var found = new List<string>();
        foreach (var root in _overlayDirs.Append(GameRoot))
        {
            var dir = Path.Combine(root, vdir.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var f in Directory.EnumerateFiles(dir))
                    if (f.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    {
                        var v = vdir + "/" + Path.GetFileName(f);
                        if (!found.Contains(v, StringComparer.OrdinalIgnoreCase)) found.Add(v);
                    }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return found;
    }

    /// <summary>
    /// Told about every file read from a mod (a loose file, an imported mod, or a mod pak) before it is read, with
    /// "path (where)". Lets the viewer name the mod when a file makes it crash. Any thread.
    /// </summary>
    public Action<string>? ModFileRead { get; set; }

    public byte[]? ReadFile(string vpath)
    {
        vpath = PathUtil.Normalize(vpath);
        if (OverlayFile(vpath) is { } of) { ModFileRead?.Invoke($"{vpath} (imported mod)"); return File.ReadAllBytes(of); }
        if (_overlayPaks.Count > 0)
        {
            ulong h = Murmur3.PathHash(vpath);
            foreach (var pak in _overlayPaks)
                if (pak.Entries.TryGetValue(h, out var entry)) { ModFileRead?.Invoke($"{vpath} ({Path.GetFileName(pak.FilePath)}, imported mod)"); return pak.Read(entry); }
        }
        var loose = LoosePath(vpath);
        bool hasLoose = File.Exists(loose);
        if (!(hasLoose && LooseFirst))
        {
            ulong hash = Murmur3.PathHash(vpath);
            foreach (var pak in _paks)
                if (pak.Entries.TryGetValue(hash, out var entry))
                {
                    if (ModFileRead is { } note && pak.Entries.Count < ModPakMaxEntries && !Path.GetFileName(pak.FilePath).Equals("re_chunk_000.pak", StringComparison.OrdinalIgnoreCase))
                        note($"{vpath} (mod pak {Path.GetFileName(pak.FilePath)})");
                    return pak.Read(entry);
                }
        }
        if (hasLoose)
        {
            ModFileRead?.Invoke($"{vpath} (loose file)");
            using var fs = new FileStream(loose, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buf = new byte[fs.Length];
            fs.ReadExactly(buf);
            return buf;
        }
        return null;
    }

    public void Dispose()
    {
        foreach (var p in _overlayPaks) p.Dispose();
        _overlayPaks.Clear();
        foreach (var p in _paks) p.Dispose();
        _paks.Clear();
    }
}
