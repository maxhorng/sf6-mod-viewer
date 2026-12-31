using System.IO.Compression;
using System.Text.RegularExpressions;
using SF6Viewer.Formats.Mesh;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App.Editing;

/// <summary>
/// Repairs a mod made before <see cref="HavokClothFix"/> was part of the export: a costume part Outfit Fusion rebuilt
/// (its vertex count differs from the game's, its costume has an mvfusion folder) while the slot's Havok cloth is still on. The cloth gets switched off in
/// the part's havok.user and the pieces only the cloth moved are re-skinned to the body, as a new export does. The source
/// mod is not changed: the result is a copy named "... (fixed)" (folder and Fluffy zip) in the exports folder.
/// </summary>
public static class ExportRepair
{
    /// <param name="Needs">Other mods that hold textures this one uses: it only works with them installed</param>
    public sealed record Result(bool Repaired, string? Folder, string? Zip, bool AlreadyDone = false, string? Needs = null);

    private static readonly Regex MeshRx = new(@"^natives/stm/product/model/esf/esf(\d{3})/(\d{3})/(\d{2})/esf\1_\2_\3\.mesh\.\d+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private const string ExportMarker = ".sf6modviewer_export";

    /// <summary>
    /// The mods in a folder, for repairing many at once: the folder itself when it is one mod, else its archives and its
    /// sub-folders (Fluffy's Mods folder, an exports folder)
    /// </summary>
    public static List<string> ModsIn(string folder)
    {
        if (Directory.Exists(Path.Combine(folder, "natives")) || File.Exists(Path.Combine(folder, "modinfo.ini"))) return [folder];
        return Directory.EnumerateFiles(folder).Where(ModArchive.IsArchive)
            .Concat(Directory.EnumerateDirectories(folder))
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public sealed record BatchResult(int Checked, int Repaired, int AlreadyDone, int Failed, List<string> Zips);

    /// <summary>Repairs every mod in a folder (<see cref="ModsIn"/>). Only mods that get repaired or fail are logged; a mod
    /// whose "(fixed)" copy is already in <paramref name="exportsDir"/> is skipped.</summary>
    public static BatchResult RepairAll(GameFileSystem vfs, string folder, string exportsDir, Action<string> log, Func<string, string> loc,
        Action<double>? progress = null, CancellationToken ct = default)
    {
        var mods = ModsIn(folder);
        log(string.Format(loc("Checking {0} mods in {1}..."), mods.Count, folder));
        using var game = vfs.CreateVanillaView();
        var crc = new RszCrcFix(game);
        // First pass: which classes only changed their CRC (proven by files that match the game's but for it), so an
        // edited scene in another mod can be fixed whatever the order
        for (int i = 0; i < mods.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke(0.3 * i / mods.Count);
            try { MayNeedRepair(mods[i], crc); } catch { }
        }
        var others = OtherMods(mods);
        int repaired = 0, done = 0, failed = 0;
        var zips = new List<string>();
        for (int i = 0; i < mods.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke(0.3 + 0.7 * i / mods.Count);
            string name = Path.GetFileName(mods[i].TrimEnd('/', '\\'));
            var lines = new List<string>();
            try
            {
                var r = Repair(vfs, mods[i], exportsDir, lines.Add, loc, skipDone: true, crc: crc, others: others);
                if (r is { Repaired: true, Zip: { } z }) { repaired++; zips.Add(z); log(name + ": " + lines.LastOrDefault()); }
                else if (r.AlreadyDone) done++;
                if (r.Needs is { } needs) log(name + ": " + string.Format(loc("uses textures of another mod; install it together with {0}"), needs));
            }
            catch (Exception ex) { failed++; log(name + ": " + string.Format(loc("Failed: {0}"), ex.GetBaseException().Message)); }
        }
        progress?.Invoke(1);
        return new(mods.Count, repaired, done, failed, zips);
    }

    /// <summary>Game path of a texture → the mod that has it, for the mods that lie together in one folder</summary>
    private static Dictionary<string, string> OtherMods(IEnumerable<string> mods)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in mods)
            try
            {
                foreach (var f in FilesOf(m))
                    if ((f.Contains(".tex.", StringComparison.OrdinalIgnoreCase) || f.Contains(".gpbf.", StringComparison.OrdinalIgnoreCase)) && Natives(f) is { } n)
                        map.TryAdd(n, Path.GetFileName(m.TrimEnd('/', '\\')));
            }
            catch { }   // not readable: reported when it is checked itself
        return map;
    }

    private static List<string> FilesOf(string source) => Directory.Exists(source)
        ? Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(source, f).Replace(Path.DirectorySeparatorChar, '/')).ToList()
        : ModArchive.List(source);

    /// <summary>Whether a mod can need a repair at all: Outfit Fusion pieces and a mesh (from its file list), or a .scn /
    /// .user / .pfb with a class version from before a game update, or a material with a missing texture (only those files are read). Most mods are ruled out
    /// without unpacking them.</summary>
    public static bool MayNeedRepair(string source, RszCrcFix crc)
    {
        bool isDir = Directory.Exists(source);
        var files = FilesOf(source);
        bool fusion = false, mesh = false, rsz = false, mdf = false;
        bool pak = files.Any(f => f.EndsWith(".pak", StringComparison.OrdinalIgnoreCase));   // what's in it isn't known, so nothing counts as missing
        foreach (var f in files)
        {
            fusion |= f.Contains("/mvfusion/", StringComparison.OrdinalIgnoreCase);
            mesh |= f.Contains(".mesh.", StringComparison.OrdinalIgnoreCase);
            rsz |= RszCrcFix.RszPath.IsMatch(f) && Natives(f) is not null;
            mdf |= !pak && IsMdf(f);
            if (fusion && mesh) return true;
        }
        if (!rsz && !mdf) return false;
        bool Wanted(string p) => Natives(p) is not null && (RszCrcFix.RszPath.IsMatch(p) || !pak && IsMdf(p));
        var rszFiles = isDir
            ? Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
                .Select(f => (Path: Path.GetRelativePath(source, f).Replace(Path.DirectorySeparatorChar, '/'), File: f))
                .Where(x => Wanted(x.Path))
                .Select(x => (x.Path, Data: File.ReadAllBytes(x.File)))
            : ModArchive.Read(source, Wanted);
        bool any = false;
        var use = new MissingTextureFix.Sources(crc.Game, MissingTextureFix.OwnFiles(files));
        foreach (var (path, data) in rszFiles)   // all of them: Check learns safe classes
            any |= IsMdf(path) ? MissingTextureFix.Check(data, use).Any : crc.Check(Natives(path)!, data).Fixable;
        return any;
    }

    private static bool IsMdf(string path) => path.Contains(".mdf2.", StringComparison.OrdinalIgnoreCase);

    /// <summary>The natives/... game path of a file in a mod (any folders before natives dropped), or null</summary>
    internal static string? Natives(string path)
    {
        string p = "/" + path.Replace('\\', '/');
        int i = p.IndexOf("/natives/", StringComparison.OrdinalIgnoreCase);
        return i < 0 ? null : p[(i + 1)..];
    }

    /// <summary>Checks a mod folder or archive and, when it needs it, writes the repaired copy under <paramref name="exportsDir"/>.
    /// With <paramref name="skipDone"/> a mod whose earlier "(fixed)" copy is there and checks out by its content is left alone.</summary>
    public static Result Repair(GameFileSystem vfs, string source, string exportsDir, Action<string> log, Func<string, string> loc, bool skipDone = false,
        RszCrcFix? crc = null, IReadOnlyDictionary<string, string>? others = null)
    {
        using var ownGame = crc is null ? vfs.CreateVanillaView() : null;
        crc ??= new RszCrcFix(ownGame!);
        string? temp = null;
        string? outDir = null;
        bool keep = false;
        try
        {
            string src = source.TrimEnd('/', '\\');
            if ((File.Exists(src) || Directory.Exists(src)) && !MayNeedRepair(src, crc))
            {
                log(loc("Nothing to repair: no Havok cloth left on over a fused mesh, no file with class versions from before a game update, and no missing textures."));
                return new(false, null, null);
            }
            if (File.Exists(src) && ModArchive.IsArchive(src))
            {
                temp = Path.Combine(Path.GetTempPath(), "sf6viewer_repair_" + Guid.NewGuid().ToString("N"));
                log(loc("Unpacking the archive..."));
                ModArchive.Extract(src, temp);
                src = temp;
            }
            else if (!Directory.Exists(src)) throw new DirectoryNotFoundException(source);

            // A Fluffy zip holds one folder named after the mod: start inside it
            string content = src;
            while (!Directory.Exists(Path.Combine(content, "natives")) && !Directory.EnumerateFiles(content).Any()
                   && Directory.GetDirectories(content) is { Length: 1 } only)
                content = only[0];

            string baseName = ModInfoName(Path.Combine(content, "modinfo.ini"))
                ?? (temp is not null ? Path.GetFileNameWithoutExtension(source) : Path.GetFileName(source.TrimEnd('/', '\\')));
            string fixedName = FixedName(baseName);
            string folderName = string.Concat(fixedName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
            Directory.CreateDirectory(exportsDir);
            outDir = Path.Combine(exportsDir, folderName);
            var earlierCopies = new List<string>();
            for (int n = 2; Directory.Exists(outDir) || File.Exists(outDir + ".zip"); n++)
            {
                earlierCopies.Add(outDir);
                outDir = Path.Combine(exportsDir, $"{folderName} ({n})");   // never over an earlier result
            }
            CopyTree(content, outDir);

            // Textures of the mod's other options, of the mods next to it and of installed ones are not missing
            string ownName = Path.GetFileName(source.TrimEnd('/', '\\'));
            others ??= !SamePath(source, outDir) && Path.GetDirectoryName(Path.GetFullPath(source.TrimEnd('/', '\\'))) is { } around ? OtherMods(ModsIn(around)) : null;
            var use = Directory.EnumerateFiles(outDir, "*.pak", SearchOption.AllDirectories).Any() ? null
                : new MissingTextureFix.Sources(crc.Game, MissingTextureFix.OwnFiles(FilesOf(outDir)),
                    p => others?.GetValueOrDefault(p) is { } o && o != ownName ? o : vfs.Locate(p) is { } l && vfs.IsModFile(l) ? loc("a mod installed in the game") : null);
            var needs = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

            int repaired = 0;
            foreach (var root in ModPatch.Options(outDir))
            {
                if (!Directory.Exists(Path.Combine(root, "natives")))
                {
                    log(string.Format(loc("{0}: files inside a .pak can't be checked."), Rel(outDir, root)));
                    continue;
                }
                repaired += RepairRoot(vfs, root, s => log(Rel(outDir, root) is { Length: > 0 } r ? r + ": " + s : s), loc, crc: crc, use: use, needs: needs);
            }
            string? need = needs.Count > 0 ? string.Join(", ", needs) : null;
            if (need is not null) log(string.Format(loc("uses textures of another mod; install it together with {0}"), need));
            if (repaired == 0)
            {
                log(loc("Nothing to repair: no Havok cloth left on over a fused mesh, no file with class versions from before a game update, and no missing textures."));
                return new(false, null, null, Needs: need);
            }
            // Repairing many again: an earlier "(fixed)" copy that checks out (by its content, not its name) is kept and
            // this one dropped. The mod being checked is never its own earlier copy.
            if (skipDone && earlierCopies.FirstOrDefault(e => !SamePath(e, source) && !SamePath(e + ".zip", source) && IsRepairedCopy(vfs, e, loc, crc, use)) is { } earlier)
            {
                log(string.Format(loc("Already repaired earlier: {0}"), earlier + ".zip"));
                return new(false, earlier, earlier + ".zip", AlreadyDone: true, Needs: need);   // the finally removes this run's copy
            }

            foreach (var ini in Directory.EnumerateFiles(outDir, "modinfo.ini", SearchOption.AllDirectories))
                RenameModInfo(ini);
            if (File.Exists(Path.Combine(outDir, ExportMarker))) File.Delete(Path.Combine(outDir, ExportMarker));   // not this viewer's export
            string zip = outDir + ".zip";
            ZipFile.CreateFromDirectory(outDir, zip, CompressionLevel.Optimal, includeBaseDirectory: true);
            keep = true;
            log(string.Format(loc("Repaired {0} part(s): {1}"), repaired, zip));
            return new(true, outDir, zip, Needs: need);
        }
        finally
        {
            if (temp is not null) try { Directory.Delete(temp, true); } catch { }
            if (!keep && outDir is not null && Directory.Exists(outDir)) try { Directory.Delete(outDir, true); } catch { }   // the copy made above
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('/', '\\'), Path.GetFullPath(b).TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>An earlier "(fixed)" copy (folder, else its zip) that exists and needs no repair by its content</summary>
    private static bool IsRepairedCopy(GameFileSystem vfs, string earlier, Func<string, string> loc, RszCrcFix crc, MissingTextureFix.Sources? use)
    {
        string? temp = null;
        try
        {
            string dir = earlier;
            if (!Directory.Exists(dir))
            {
                if (!File.Exists(earlier + ".zip")) return false;
                temp = Path.Combine(Path.GetTempPath(), "sf6viewer_repair_" + Guid.NewGuid().ToString("N"));
                ModArchive.Extract(earlier + ".zip", temp);
                dir = temp;
            }
            var roots = ModPatch.Options(dir).Where(r => Directory.Exists(Path.Combine(r, "natives"))).ToList();
            var own = use is null ? null : use with { Own = MissingTextureFix.OwnFiles(FilesOf(dir)) };
            return roots.Count > 0 && roots.All(r => RepairRoot(vfs, r, _ => { }, loc, write: false, crc: crc, use: own) == 0);
        }
        catch { return false; }
        finally { if (temp is not null) try { Directory.Delete(temp, true); } catch { } }
    }

    /// <summary>Repairs one mod folder (the one holding natives) in place. Returns the number of parts repaired (with
    /// <paramref name="write"/> false: that would be repaired; nothing is written).</summary>
    public static int RepairRoot(GameFileSystem vfs, string root, Action<string> log, Func<string, string> loc, bool write = true,
        RszCrcFix? crc = null, MissingTextureFix.Sources? use = null, ISet<string>? needs = null)
    {
        using var game = vfs.CreateVanillaView();
        crc ??= new RszCrcFix(game);
        using var view = vfs.CreateOverlayView([root], vanillaBase: true);
        string natives = Path.Combine(root, "natives");
        int repaired = 0;
        foreach (var file in Directory.EnumerateFiles(natives, "*.mesh.*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
        {
            string rel = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            var m = MeshRx.Match(rel);
            if (!m.Success) continue;
            int ch = int.Parse(m.Groups[1].Value), co = int.Parse(m.Groups[2].Value), pn = int.Parse(m.Groups[3].Value);
            string label = $"esf{ch:000} {co:000} part {pn:00}";

            // Rebuilt: not the game's vertices any more (erasing only hides triangles and keeps them)
            if (game.ReadFile(rel) is not { } orig) continue;   // not an official part
            int modVerts, gameVerts;
            try { modVerts = MeshFile.Read(File.ReadAllBytes(file)).VertexCount; gameVerts = MeshFile.Read(orig).VertexCount; }
            catch (Exception ex) { log(string.Format(loc("{0}: mesh could not be read ({1})"), label, ex.Message)); continue; }
            if (modVerts == gameVerts) continue;
            // Made by Outfit Fusion (it puts the pieces' textures in the costume's mvfusion folder). Another author's body
            // with the game's cloth still on is how many working mods ship (the cloth bones kept as the author weighted
            // them); only fused pieces break under it
            if (!Directory.Exists(Path.Combine(root, "natives", "stm", "product", "model", "esf", $"esf{ch:000}", $"{co:000}", "mvfusion"))) continue;

            // The cloth that's on for this part (the mod's havok.user, else the game's)
            var turnOff = new List<(string path, byte[] data)>();
            byte[]? clothUser = null;
            foreach (var up in HavokClothFix.UserPaths(ch, co, pn))
            {
                if (view.ReadFile(up) is not { } user) continue;
                if (HavokClothFix.Disabled(user) is not { } d) { log(string.Format(loc("{0}: unknown havok.user layout, left as it is"), label)); continue; }
                if (d.AsSpan().SequenceEqual(user)) continue;   // already off
                turnOff.Add((up, d));
                clothUser ??= user;
            }
            if (turnOff.Count == 0) continue;

            // Only a mesh with vertices on bones only the cloth moves breaks (stretches, or the fighter doesn't show);
            // a rebuilt mesh with none (another author's body that leaves the cloth pieces out) works as it is
            var clothNames = new HashSet<string>(StringComparer.Ordinal);
            string clothPath = HavokClothFix.ClothPath(clothUser!) ?? $"natives/stm/product/model/esf/esf{ch:000}/{co:000}/esf{ch:000}_{co:000}_{pn:00}.havokcloth.1.x64";
            if (view.ReadFile(clothPath) is not { } cloth) continue;
            // A mod with a cloth of its own (made for its mesh by the body's author) works as it is: only the game's
            // cloth under a rebuilt mesh is wrong
            string ownCloth = Path.Combine(root, clothPath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(ownCloth) && (game.ReadFile(clothPath) is not { } gameCloth || !gameCloth.AsSpan().SequenceEqual(cloth))) continue;
            clothNames.UnionWith(HavokClothFix.Names(cloth));
            if (clothNames.Count == 0) continue;
            var part = OutfitFusion.LoadPart(view, ch, co, pn, out var err);   // the mod's own mesh: same path
            if (part is null) { log(label + ": " + (err ?? "")); continue; }
            if (!part.MeshPath.Equals(rel, StringComparison.OrdinalIgnoreCase)) continue;   // another mesh version than the game's
            var alive = HavokClothFix.FighterJoints(view, ch);
            if (alive.Count == 0) continue;   // without the skeleton every costume bone would look cloth-only
            alive.UnionWith(OutfitFusion.ChainBoneNames(view, part));
            alive.UnionWith(HavokClothFix.DriverTargets(view, part.MeshPath));
            var deadBones = HavokClothFix.ClothParticles(part.Mesh, clothNames, alive);
            int dead = deadBones.Count;
            int moved = HavokClothFix.FollowNearest(part.Mesh, deadBones);
            if (moved == 0) continue;
            if (!write) { repaired++; continue; }

            File.WriteAllBytes(file, MeshWriter.Write(part.Mesh));
            foreach (var (up, d) in turnOff)
            {
                string dst = Path.Combine(root, up.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.WriteAllBytes(dst, d);
            }
            log(string.Format(loc("{0}: rebuilt mesh ({1:N0} vertices, the game's has {2:N0}); Havok cloth switched off, {3} cloth-only bones, {4:N0} vertices re-skinned."),
                label, modVerts, gameVerts, dead, moved));
            repaired++;
        }

        // .scn / .user / .pfb with class versions (CRCs) from before a game update: the game black-screens on them
        foreach (var file in Directory.EnumerateFiles(natives, "*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
        {
            string rel = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            if (!RszCrcFix.RszPath.IsMatch(rel)) continue;
            var data = File.ReadAllBytes(file);
            var (stale, fixable) = crc.Check(rel, data);
            if (stale.Count == 0) continue;
            if (!fixable)
            {
                log(string.Format(loc("{0}: made for an older game version with a different layout; left as it is (it may need an update from its author)."), Path.GetFileName(rel)));
                continue;
            }
            if (write && crc.Fix(rel, data) is { } fixedData) File.WriteAllBytes(file, fixedData);
            log(string.Format(loc("{0}: class versions updated to the current game ({1})."), Path.GetFileName(rel), string.Join(", ", stale.Select(t => t.ToString("x8")))));
            repaired++;
        }

        // Materials with a texture nobody has: the game waits for it without end
        if (use is not null) repaired += MissingTextureFix.Run(root, use, log, loc, write, needs);
        return repaired;
    }

    private static string? ModInfoName(string ini)
    {
        if (!File.Exists(ini)) return null;
        foreach (var line in File.ReadLines(ini))
        {
            int eq = line.IndexOf('=');
            if (eq > 0 && line[..eq].Trim().Equals("name", StringComparison.OrdinalIgnoreCase) && line[(eq + 1)..].Trim() is { Length: > 0 } v) return v;
        }
        return null;
    }

    private static readonly Regex FixedSuffix = new(@"\s*\(fixed(?:\s+(\d+))?\)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The repaired mod's name: "X" -> "X (fixed)", "X (fixed)" -> "X (fixed 2)", "X (fixed 2)" -> "X (fixed 3)",
    /// so it never has the name of the mod it repairs (in Fluffy both can be told apart)</summary>
    public static string FixedName(string name)
    {
        var m = FixedSuffix.Match(name);
        if (!m.Success) return name + " (fixed)";
        int n = m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : 1;
        return name[..m.Index] + $" (fixed {n + 1})";
    }

    private static void RenameModInfo(string ini)
    {
        var lines = File.ReadAllLines(ini);
        bool changed = false;
        for (int i = 0; i < lines.Length; i++)
        {
            int eq = lines[i].IndexOf('=');
            if (eq <= 0 || !lines[i][..eq].Trim().Equals("name", StringComparison.OrdinalIgnoreCase)) continue;
            string v = lines[i][(eq + 1)..].Trim();
            if (v.Length == 0) continue;
            lines[i] = lines[i][..(eq + 1)] + FixedName(v);
            changed = true;
        }
        if (changed) File.WriteAllLines(ini, lines);
    }

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var d in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, d)));
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(f, Path.Combine(to, Path.GetRelativePath(from, f)));
    }

    private static string Rel(string outDir, string root) =>
        Path.GetRelativePath(outDir, root) is "." ? "" : Path.GetRelativePath(outDir, root).Replace(Path.DirectorySeparatorChar, '/');
}
