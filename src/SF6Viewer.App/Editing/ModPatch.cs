using System.Text.Json;
using SF6Viewer.Formats.Hashing;
using SF6Viewer.Formats.Pak;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App.Editing;

/// <summary>
/// Mods without Fluffy's pak edits. Fluffy Mod Manager installs a mod by writing its files loose and switching off
/// ("invalidating") those paths in the game's own pak. A game update or Steam's file check puts the original pak back,
/// so the game reads its own files again and ignores the mods, while Fluffy still lists them as installed.
/// Here the mods go into one extra patch pak instead (re_chunk_000.pak.patch_NNN.pak, the way the game's own updates and
/// Fluffy's pak mods are added): the game reads it over its own files, nothing of the game is changed, and deleting the
/// pak brings the game back as it was. A marker file next to it (<see cref="GameFileSystem.ModPakMarker"/>) names it.
/// </summary>
public static class ModPatch
{
    /// <summary>One mod in the list: installed by Fluffy (its files are the loose ones Fluffy wrote, with the options
    /// chosen there) or only in Fluffy's Mods folder (read from there, first option unless another is picked)</summary>
    public sealed class ModItem
    {
        public required string Name { get; init; }
        public bool Installed { get; init; }
        public List<string> Files { get; init; } = [];   // installed: natives/... paths
        public string? Source { get; init; }             // Mods folder entry (folder or archive)
    }

    public sealed class Marker
    {
        public string Pak { get; set; } = "";
        public DateTime BuiltUtc { get; set; }
        public List<string> Mods { get; set; } = [];
        public long Files { get; set; }
    }

    /// <summary>Fluffy's SF6 folder (holds installed.ini and Mods) from the folder the user picked: Fluffy's own folder,
    /// its Games/SF6, or its Mods folder</summary>
    public static string? FluffyGameDir(string? picked)
    {
        if (string.IsNullOrWhiteSpace(picked) || !Directory.Exists(picked)) return null;
        foreach (var d in new[] { picked, Path.Combine(picked, "Games", "SF6"), Path.GetDirectoryName(picked) ?? "" })
            if (d.Length > 0 && (File.Exists(Path.Combine(d, "installed.ini")) || Directory.Exists(Path.Combine(d, "Mods"))) && Directory.Exists(Path.Combine(d, "Mods")))
                return d;
        return null;
    }

    /// <summary>Looks for Fluffy's SF6 folder on the fixed drives (a few folders deep)</summary>
    public static string? FindFluffy()
    {
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Windows", "Program Files", "Program Files (x86)", "ProgramData", "$Recycle.Bin", "System Volume Information", "SteamLibrary" };
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
        {
            var level = new List<string> { drive.RootDirectory.FullName };
            for (int depth = 0; depth < 4 && level.Count > 0; depth++)
            {
                var next = new List<string>();
                foreach (var dir in level)
                {
                    IEnumerable<string> subs;
                    try { subs = Directory.EnumerateDirectories(dir).ToList(); } catch { continue; }
                    foreach (var s in subs)
                    {
                        var name = Path.GetFileName(s);
                        if (skip.Contains(name) || name.StartsWith('.')) continue;
                        if (name.Contains("Fluffy", StringComparison.OrdinalIgnoreCase) && FluffyGameDir(s) is { } g) return g;
                        next.Add(s);
                    }
                }
                level = next.Count > 4000 ? next.Take(4000).ToList() : next;
            }
        }
        return null;
    }

    /// <summary>The mods Fluffy installed (installed.ini, in install order) and the other entries of its Mods folder</summary>
    public static List<ModItem> List(string fluffyGameDir)
    {
        var list = new List<ModItem>();
        var ini = Path.Combine(fluffyGameDir, "installed.ini");
        if (File.Exists(ini))
        {
            string? name = null;
            List<string>? files = null;
            foreach (var raw in File.ReadLines(ini))
            {
                var line = raw.Trim();
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    if (name is not null) list.Add(new ModItem { Name = name, Installed = true, Files = files! });
                    name = line[1..^1]; files = [];
                }
                else if (name is not null && line.StartsWith("file=", StringComparison.OrdinalIgnoreCase))
                    files!.Add(line[5..].Replace('\\', '/'));
            }
            if (name is not null) list.Add(new ModItem { Name = name, Installed = true, Files = files! });
        }
        var installed = new HashSet<string>(list.Select(m => m.Name), StringComparer.OrdinalIgnoreCase);
        var mods = Path.Combine(fluffyGameDir, "Mods");
        if (Directory.Exists(mods))
        {
            foreach (var d in Directory.EnumerateDirectories(mods).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                if (!installed.Contains(Path.GetFileName(d))) list.Add(new ModItem { Name = Path.GetFileName(d), Source = d });
            foreach (var f in Directory.EnumerateFiles(mods).Where(ModArchive.IsArchive).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                if (!installed.Contains(Path.GetFileNameWithoutExtension(f))) list.Add(new ModItem { Name = Path.GetFileNameWithoutExtension(f), Source = f });
        }
        return list;
    }

    /// <summary>A Mods-folder mod's choices: the folders in it that hold natives/ or .pak files (Fluffy shows several as options)</summary>
    public static List<string> Options(string root) =>
        Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).Prepend(root)
            .Where(d => Directory.Exists(Path.Combine(d, "natives")) || Directory.EnumerateFiles(d, "*.pak").Any())
            .ToList();

    /// <summary>The game paths (natives/...) a mod replaces: Fluffy's list for an installed mod, else every loose file in
    /// the folder or archive (all its options). Files inside a mod's own .pak are not listed.</summary>
    public static List<string> GamePaths(ModItem mod)
    {
        IEnumerable<string> raw = mod.Installed ? mod.Files
            : mod.Source is null ? []
            : Directory.Exists(mod.Source) ? Directory.EnumerateFiles(mod.Source, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(mod.Source, f).Replace(Path.DirectorySeparatorChar, '/'))
            : File.Exists(mod.Source) ? ModArchive.List(mod.Source) : [];
        var list = new List<string>();
        foreach (var f in raw)
        {
            int i = f.StartsWith("natives/", StringComparison.OrdinalIgnoreCase) ? 0 : f.IndexOf("/natives/", StringComparison.OrdinalIgnoreCase) + 1;
            if (i < 0 || (i == 0 && !f.StartsWith("natives/", StringComparison.OrdinalIgnoreCase))) continue;
            list.Add(f[i..]);
        }
        return list;
    }

    /// <summary>A Mods-folder entry as a folder (an archive is unpacked once into the viewer's mod_cache)</summary>
    public static string Unpacked(string source)
    {
        if (Directory.Exists(source)) return source;
        var safe = string.Concat(Path.GetFileNameWithoutExtension(source).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var dir = Path.Combine(AppContext.BaseDirectory, "mod_cache", safe);
        var stamp = Path.Combine(dir, ".source_stamp");
        string want = $"{new FileInfo(source).Length}|{File.GetLastWriteTimeUtc(source).Ticks}";
        if (File.Exists(stamp) && File.ReadAllText(stamp) == want) return dir;
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        ModArchive.Extract(source, dir);
        File.WriteAllText(stamp, want);
        return dir;
    }

    public static Marker? ReadMarker(string gameRoot)
    {
        try
        {
            var p = Path.Combine(gameRoot, GameFileSystem.ModPakMarker);
            return File.Exists(p) ? JsonSerializer.Deserialize<Marker>(File.ReadAllText(p)) : null;
        }
        catch { return null; }
    }

    /// <summary>The pak name to write: the one written before (same place in the load order), else the first patch number
    /// after the game's (and Fluffy's) patch paks. The game reads patch paks 001, 002, ... up to the first gap.</summary>
    private static string PakName(string gameRoot, Marker? old)
    {
        if (old is not null && old.Pak.Length > 0 && File.Exists(Path.Combine(gameRoot, old.Pak))) return old.Pak;
        int n = 1;
        while (File.Exists(Path.Combine(gameRoot, $"re_chunk_000.pak.patch_{n:000}.pak"))) n++;
        return $"re_chunk_000.pak.patch_{n:000}.pak";
    }

    /// <summary>Writes the mod pak from the ticked mods (later ones win where two have the same file). Returns a summary.</summary>
    /// <param name="options">Mods-folder mod name → option folder index (default 0)</param>
    public static string Build(string gameRoot, IReadOnlyList<ModItem> mods, IReadOnlyDictionary<string, int> options,
        Action<string> log, Action<double> progress, CancellationToken cancel)
    {
        var entries = new Dictionary<ulong, (string path, Func<Stream> open, long size)>();
        var openPaks = new List<PakFile>();
        int skipped = 0;
        try
        {
            foreach (var mod in mods)
            {
                cancel.ThrowIfCancellationRequested();
                int before = entries.Count;
                if (mod.Installed)
                {
                    foreach (var rel in mod.Files)
                    {
                        if (!rel.StartsWith("natives/", StringComparison.OrdinalIgnoreCase)) continue;
                        var file = Path.Combine(gameRoot, rel.Replace('/', Path.DirectorySeparatorChar));
                        if (!File.Exists(file)) { skipped++; continue; }
                        entries[Murmur3.PathHash(rel.ToLowerInvariant())] = (rel, () => File.OpenRead(file), new FileInfo(file).Length);
                    }
                }
                else if (mod.Source is not null)
                {
                    log(Loc("Unpacking {0}...", mod.Name));
                    var root = Unpacked(mod.Source);
                    var opts = Options(root);
                    if (opts.Count == 0) { log(Loc("{0}: no natives folder or .pak in it, skipped", mod.Name)); continue; }
                    var dir = opts[Math.Clamp(options.GetValueOrDefault(mod.Name), 0, opts.Count - 1)];
                    var nat = Path.Combine(dir, "natives");
                    if (Directory.Exists(nat))
                        foreach (var file in Directory.EnumerateFiles(nat, "*", SearchOption.AllDirectories))
                        {
                            var rel = Path.GetRelativePath(dir, file).Replace('\\', '/');
                            string f = file;
                            entries[Murmur3.PathHash(rel.ToLowerInvariant())] = (rel, () => File.OpenRead(f), new FileInfo(f).Length);
                        }
                    foreach (var pakPath in Directory.EnumerateFiles(dir, "*.pak").Order(StringComparer.OrdinalIgnoreCase))
                    {
                        var pak = PakFile.Open(pakPath, PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
                        openPaks.Add(pak);
                        foreach (var e in pak.Entries.Values)
                        {
                            var entry = e;
                            entries[entry.Hash] = ($"{Path.GetFileName(pakPath)}#{entry.Hash:x16}", () => new MemoryStream(pak.Read(entry)), entry.DecompressedSize);
                        }
                    }
                }
                log(Loc("{0}: {1} files", mod.Name, entries.Count - before));
            }
            if (entries.Count == 0) throw new InvalidOperationException(Loc("No mod files to put in the pak."));

            var old = ReadMarker(gameRoot);
            string name = PakName(gameRoot, old);
            long total = entries.Values.Sum(e => e.size);
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(gameRoot))!);
            if (drive.AvailableFreeSpace < total + (512L << 20))
                throw new IOException(Loc("Not enough free space on {0}: {1:F1} GB needed.", drive.Name, total / 1e9));
            log(Loc("Writing {0} ({1:N0} files, {2:F1} GB)...", name, entries.Count, total / 1e9));
            var tmp = Path.Combine(gameRoot, name + ".sf6mv_tmp");
            var list = entries.Select(kv => (kv.Key, kv.Value.open)).ToList();
            PakWriter.Write(tmp, list, w => progress(total > 0 ? (double)w / total : 1), cancel);
            File.Move(tmp, Path.Combine(gameRoot, name), overwrite: true);
            var marker = new Marker { Pak = name, BuiltUtc = DateTime.UtcNow, Mods = mods.Select(m => m.Name).ToList(), Files = entries.Count };
            File.WriteAllText(Path.Combine(gameRoot, GameFileSystem.ModPakMarker), JsonSerializer.Serialize(marker, new JsonSerializerOptions { WriteIndented = true }));
            if (skipped > 0) log(Loc("{0} files Fluffy lists were not on disk and were left out.", skipped));
            return Loc("Done: {0} mods, {1:N0} files in {2}. Start the game.", mods.Count, entries.Count, name);
        }
        finally
        {
            foreach (var p in openPaks) p.Dispose();
            foreach (var f in Directory.EnumerateFiles(gameRoot, "*.sf6mv_tmp")) try { File.Delete(f); } catch { }
        }
    }

    /// <summary>Deletes the viewer's mod pak and its marker: the game reads its own files (and Fluffy's edits) again</summary>
    public static bool Remove(string gameRoot)
    {
        var m = ReadMarker(gameRoot);
        if (m is null) return false;
        if (m.Pak.Length > 0)
        {
            var pak = Path.Combine(gameRoot, m.Pak);
            // A later patch pak (a game update or Fluffy's) would be cut off by the gap: leave an empty pak in its place
            int n = int.TryParse(System.Text.RegularExpressions.Regex.Match(m.Pak, @"patch_(\d+)\.pak$").Groups[1].Value, out var k) ? k : 0;
            bool later = n > 0 && File.Exists(Path.Combine(gameRoot, $"re_chunk_000.pak.patch_{n + 1:000}.pak"));
            if (File.Exists(pak))
            {
                if (later) PakWriter.Write(pak, Array.Empty<(ulong, Func<Stream>)>());
                else File.Delete(pak);
            }
        }
        File.Delete(Path.Combine(gameRoot, GameFileSystem.ModPakMarker));
        return true;
    }

    private static string Loc(string s, params object[] args) => args.Length == 0 ? Ui.Loc.T(s) : string.Format(Ui.Loc.T(s), args);
}
