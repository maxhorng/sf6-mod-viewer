using System.Security.Cryptography;
using SF6Viewer.App.Editing;
using SF6Viewer.Formats.Mdf;
using SF6Viewer.Formats.Motion;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App.RealMode;

/// <summary>
/// The files the game needs on disk to show one costume the way the viewer has it. Everything the costume's scene leads
/// to is followed (meshes, materials, physics, color presets); the small files are always written, also the game's own,
/// because the game's loose-file loader decides once per run whether a path is on disk: from then on it can only be
/// overwritten. Textures of mods get a path of their own, named after their content, so another mod's texture is
/// never taken for one the game has already loaded.
/// </summary>
public sealed record RealModeFiles(string Scene, Dictionary<string, byte[]> Files, Dictionary<uint, string> MotionLists, int ModFiles, List<string> Notes, HashSet<string> MissingTextures, List<string> Outdated)
{
    private const string TextureFolder = "product/model/sf6mv/";

    /// <summary>Extension → file version; the bool: written even when it is the game's own</summary>
    private static readonly Dictionary<string, (string[] versions, bool always)> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".scn"] = (["20"], true), [".pfb"] = (["17"], true), [".user"] = (["2"], true), [".mesh"] = (["230110883"], true), [".mdf2"] = (["31"], true),
        [".jcns"] = (["22"], true), [".chain"] = (["52"], true), [".clsp"] = (["3"], true), [".rcol"] = (["25"], true), [".gpbf"] = (["2"], true),
        [".havokcloth"] = (["1.x64"], true), [".fbxskel"] = (["5"], true), [".jmap"] = (["19"], true),
        [".motbank"] = (["3"], false), [".motlist"] = (["653"], false), [".mot"] = (["603"], false), [".mmtr"] = (["250109895"], false),
        [".tex"] = ([Sf6Paths.TexVersions[0]], false),
    };

    /// <param name="written">Paths real mode already wrote in this run of the game: always part of the result when the costume uses them</param>
    public static RealModeFiles Collect(GameFileSystem vfs, int character, int costume, Func<string, bool> written)
    {
        var scene = RecolorExporter.FindScene(vfs, character, costume) ?? throw new InvalidDataException(Ui.Loc.T("The game has no scene for this costume, so it can't be shown in the in-game view"));
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var lists = new Dictionary<uint, string>();
        var notes = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { scene };
        var todo = new Queue<string>();
        todo.Enqueue(scene);
        using var game = vfs.CreateVanillaView();
        var crc = new RszCrcFix(game);
        var outdated = new List<string>();
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int mods = 0;
        while (todo.TryDequeue(out var path))
        {
            if (vfs.Locate(path) is not { } loc || Kind(path) is not { } kind) continue;
            bool mod = vfs.IsModFile(loc);
            if (mod) mods++;
            bool ownFolder = path.Contains("/esf", StringComparison.OrdinalIgnoreCase)
                && (path.Contains("/product/model/", StringComparison.OrdinalIgnoreCase) || path.Contains("/product/charparam/", StringComparison.OrdinalIgnoreCase) || path.Contains("/product/animation/", StringComparison.OrdinalIgnoreCase));
            bool write = mod || (kind.always && ownFolder) || written(path);
            var ext = kind.ext;
            bool follow = ext is ".scn" or ".pfb" or ".user" or ".mdf2" or ".jcns" or ".chain" or ".havokcloth" or ".motbank";
            if (!write && !follow) continue;
            if (vfs.ReadFile(path) is not { } data) continue;
            if (ext == ".tex")
            {
                files[path] = data;   // one a file other than a material names: at its own path
                if ((data.Length > 0x1D ? data[0x1C] & 1 : 0) != 0)
                {
                    var s = Sf6Paths.Prefix + "streaming/" + path[Sf6Paths.Prefix.Length..];
                    if (vfs.Locate(s) is { } sl && vfs.IsModFile(sl) && vfs.ReadFile(s) is { } sd) files[s] = sd;
                }
                continue;
            }
            // Made before a game update: the game would load forever (or go black in a match)
            if (mod && ext is ".scn" or ".pfb" or ".user" && crc.Check(path, data) is { Stale.Count: > 0 } old)
            {
                if (old.Fixable && crc.Fix(path, data) is { } current) { data = current; outdated.Add(path); }
                else notes.Add(Ui.Loc.F("{0} is from an older version of the game", Path.GetFileName(path)));
            }
            if (ext == ".mdf2") data = OwnTextures(vfs, path, data, files, ref mods, notes, missing);
            if (path.EndsWith("_motionbank.motbank.3", StringComparison.OrdinalIgnoreCase)) foreach (var (id, list) in MotionCatalog.ReadBank(data)) lists.TryAdd(id, list);
            if (write) files[path] = data;
            if (!follow) continue;
            foreach (var s in RecolorExporter.Utf16Strings(data))
            {
                int dot = s.LastIndexOf('.');
                if (dot < 0 || s.IndexOf('/') < 0 || !Types.TryGetValue(s[dot..], out var t)) continue;
                bool shape = s.EndsWith(".gpbf", StringComparison.OrdinalIgnoreCase);
                if (ext == ".mdf2" && !shape && !s.EndsWith(".mmtr", StringComparison.OrdinalIgnoreCase)) continue;   // its textures were handled
                if (shape && !vfs.Exists(Sf6Paths.ToNatives(s) + ".2") && MissingTextureFix.SameNameInGame(s) is { } home && vfs.ReadFile(Sf6Paths.ToNatives(home) + ".2") is { } gpbf)
                {
                    missing.Add(s);
                    files[Sf6Paths.ToNatives(s).ToLowerInvariant() + ".2"] = gpbf;
                    continue;
                }
                foreach (var v in t.versions)
                {
                    var p = Sf6Paths.ToNatives(s.TrimStart('@')).ToLowerInvariant() + "." + v;
                    if (seen.Add(p)) todo.Enqueue(p);
                }
            }
        }
        return new(Path.GetFileName(scene).Split('.')[0], files, lists, mods, notes, missing, outdated);
    }

    /// <summary>Number of a motion list in the costume's motion bank (0, the basic moves, when it isn't in there)</summary>
    public uint BankOf(string? motlistPath) =>
        motlistPath is null ? 0 : MotionLists.FirstOrDefault(m => motlistPath.StartsWith(Sf6Paths.ToNatives(m.Value), StringComparison.OrdinalIgnoreCase)).Key;

    private static (string ext, bool always)? Kind(string path)
    {
        foreach (var (ext, t) in Types)
            foreach (var v in t.versions)
                if (path.EndsWith(ext + "." + v, StringComparison.OrdinalIgnoreCase)) return (ext, t.always);
        return null;
    }

    /// <summary>The material file with every mod texture moved to its own path; the textures go into <paramref name="files"/></summary>
    private static byte[] OwnTextures(GameFileSystem vfs, string path, byte[] mdf, Dictionary<string, byte[]> files, ref int mods, List<string> notes, HashSet<string> missing)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        List<MdfMaterial> mats;
        try { mats = Mdf2File.Read(mdf); }
        catch (Exception ex) { notes.Add($"{Path.GetFileName(path)}: {ex.Message}"); return mdf; }
        foreach (var t in mats.SelectMany(m => m.Textures).Select(t => t.Path).Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var found = Sf6Paths.ResolveTexture(vfs, t);
            if (found is null && MissingTextureFix.SameNameInGame(t) is { } home && Sf6Paths.ResolveTexture(vfs, home) is { } hloc)
            {
                missing.Add(t);
                if (!vfs.IsModFile(hloc)) { map[t] = home; continue; }
                found = hloc;
            }
            if (found is null && t.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)) 
            {
                // The game would load forever: a blank one instead, so the rest can be seen (and the note says what's wrong)
                missing.Add(t);
                map[t] = MissingTextureFix.Blank(t);
                continue;
            }
            if (found is not { } loc || !vfs.IsModFile(loc)) continue;
            // the game doesn't read textures of the older version, so real mode shows what the game would
            if (!loc.Path.EndsWith("." + Sf6Paths.TexVersions[0], StringComparison.OrdinalIgnoreCase)) { notes.Add(Ui.Loc.F("Texture in an old format, which the game doesn't read: {0}", Path.GetFileName(t))); continue; }
            if (vfs.ReadFile(loc.Path) is not { Length: > 0x20 } data) continue;
            data = (byte[])data.Clone();
            data[0x1C] = (byte)(data[0x1C] & ~1);   // complete in itself, no streaming copy
            var res = TextureFolder + Convert.ToHexString(SHA256.HashData(data))[..24].ToLowerInvariant() + ".tex";
            files[Sf6Paths.ToNatives(res) + "." + Sf6Paths.TexVersions[0]] = data;
            map[t] = res;
            mods++;
        }
        return map.Count == 0 ? mdf : Mdf2Patcher.ReplaceTextures(mdf, map).data;
    }
}
