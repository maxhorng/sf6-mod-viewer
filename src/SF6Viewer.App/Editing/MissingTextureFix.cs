using System.Text.RegularExpressions;
using SF6Viewer.Formats.Mdf;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App.Editing;

/// <summary>
/// Materials that name a texture (or a shape file, .gpbf) neither the mod nor the game has: the game waits for it
/// without end, so the fighter never appears. Such a mod was usually made with textures from a second mod, in folders of
/// its own (esf028/C01/01/esf028_001_01_...). The material is pointed at the game's texture of the same name, else at a
/// plain one; a missing shape file is put there as a copy of the game's.
/// </summary>
public static class MissingTextureFix
{
    /// <summary>What a mod can use: the game's files, its own (natives/... paths, all options), and other mods' (path → that mod's name)</summary>
    public sealed record Sources(GameFileSystem Game, IReadOnlySet<string> Own, Func<string, string?>? Other = null);

    /// <param name="Textures">missing texture → the one used instead</param>
    /// <param name="Shapes">missing shape file → the game's path of the same name</param>
    /// <param name="FromOther">missing here, but in another mod that belongs with this one: left alone</param>
    public sealed record Found(Dictionary<string, string> Textures, Dictionary<string, string> Shapes, int Plain, SortedSet<string> FromOther)
    {
        public bool Any => Textures.Count + Shapes.Count > 0;
        public string First => Textures.Keys.Concat(Shapes.Keys).FirstOrDefault() ?? "";
    }

    private static readonly Regex NameRx = new(@"/(esf\d{3})_(\d{3})_(\d{2})_[^/]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Where the game keeps a file of that name: esf016_001_01_Body_ALBD.tex is in esf016/001/01</summary>
    public static string? SameNameInGame(string res) =>
        NameRx.Match(res) is { Success: true } m ? $"Product/Model/esf/{m.Groups[1].Value}/{m.Groups[2].Value}/{m.Groups[3].Value}{m.Value}" : null;

    /// <summary>A plain texture of the game for that kind of map</summary>
    public static string Blank(string tex) =>
        tex.Contains("ATOS", StringComparison.OrdinalIgnoreCase) || tex.Contains("ALB", StringComparison.OrdinalIgnoreCase) ? "systems/rendering/NullWhite.tex"
        : tex.Contains("NRR", StringComparison.OrdinalIgnoreCase) ? "systems/rendering/NullNormalRoughness.tex" : "systems/rendering/NullBlack.tex";

    private static IEnumerable<string> Paths(string res)
    {
        var plain = Sf6Paths.ToNatives(res);
        if (res.EndsWith(".gpbf", StringComparison.OrdinalIgnoreCase)) return [plain + ".2"];
        return Sf6Paths.TexVersions.SelectMany(v => new[] { $"{plain}.{v}", $"{Sf6Paths.Prefix}streaming/{plain[Sf6Paths.Prefix.Length..]}.{v}" });
    }

    public static Found Check(byte[] mdf, Sources s)
    {
        var found = new Found(new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase), 0, new(StringComparer.OrdinalIgnoreCase));
        List<MdfMaterial> mats;
        try { mats = Mdf2File.Read(mdf); } catch { return found; }
        bool Has(string res) => Paths(res).Any(p => s.Own.Contains(p) || s.Game.Exists(p));
        int plain = 0;
        foreach (var t in mats.SelectMany(m => m.Textures).Select(t => t.Path).Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!t.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) || t.StartsWith("systems/", StringComparison.OrdinalIgnoreCase) || Has(t)) continue;
            if (s.Other is not null && Paths(t).Select(s.Other).FirstOrDefault(o => o is not null) is { } mod) { found.FromOther.Add(mod); continue; }
            if (SameNameInGame(t) is { } home && Has(home)) found.Textures[t] = home;
            else { found.Textures[t] = Blank(t); plain++; }
        }
        foreach (var g in RecolorExporter.Utf16Strings(mdf).Where(x => x.EndsWith(".gpbf", StringComparison.OrdinalIgnoreCase) && x.Contains('/')).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Has(g) || SameNameInGame(g) is not { } home || !s.Game.Exists(Sf6Paths.ToNatives(home) + ".2")) continue;
            if (s.Other is not null && Paths(g).Select(s.Other).FirstOrDefault(o => o is not null) is { } mod) { found.FromOther.Add(mod); continue; }
            found.Shapes[g] = home;
        }
        return found with { Plain = plain };
    }

    /// <summary>The natives/... paths of the files in a mod folder, all its options together</summary>
    public static HashSet<string> OwnFiles(IEnumerable<string> files)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files) if (ExportRepair.Natives(f) is { } n) set.Add(n);
        return set;
    }

    /// <summary>Repairs every material file of one mod folder (the one holding natives). Returns how many files were (or would be) changed.</summary>
    public static int Run(string root, Sources s, Action<string> log, Func<string, string> loc, bool write = true, ISet<string>? needs = null)
    {
        int n = 0;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "natives"), "*.mdf2.*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
        {
            var data = File.ReadAllBytes(file);
            var f = Check(data, s);
            needs?.UnionWith(f.FromOther);
            if (!f.Any) continue;
            n++;
            if (write)
            {
                if (f.Textures.Count > 0) File.WriteAllBytes(file, Mdf2Patcher.ReplaceTextures(data, f.Textures).data);
                foreach (var (to, from) in f.Shapes)
                {
                    var dst = Path.Combine(root, (Sf6Paths.ToNatives(to) + ".2").Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                    File.WriteAllBytes(dst, s.Game.ReadFile(Sf6Paths.ToNatives(from) + ".2")!);
                }
            }
            log(string.Format(loc("{0}: {1} textures that neither the mod nor the game has ({2}) replaced with the game's own of the same name, {3} of them with a plain color."),
                Path.GetFileName(file), f.Textures.Count + f.Shapes.Count, Path.GetFileName(f.First), f.Plain));
        }
        return n;
    }
}
