using SF6Viewer.Formats.Mdf;
using SF6Viewer.Formats.Rsz;

namespace SF6Viewer.Formats.Vfs;

/// <param name="MdfPath">Material file. For a shared part this may come from another folder; null means the default next to the mesh.</param>
/// <param name="SourcePresetPath">For a part borrowed from another costume: that costume's color preset. Slots the costume's own preset
/// leaves disabled take their color from here (Ryu 005 borrows 001's head and keeps its black hair).</param>
public sealed record CostumePart(string Label, string MeshPath, FileLocation Location, string? MdfPath = null, string? SourcePresetPath = null);

/// <summary>
/// Finds character costumes by convention. Paks store only hashes, so instead of listing folders we
/// generate candidate paths and check whether each exists (loose file or any pak). That also finds costumes
/// the account doesn't own: if the files are on disk, they show up.
///
/// SF6 layout: natives/stm/product/model/esf/esf{CCC}/{SSS}/{PP}/esf{CCC}_{SSS}_{PP}.mesh.230110883
///   PP 00 = head/face, 01 = body and costume, 02 = hair; costume 000 holds the shared head (000/00) and a proxy (000/10)
/// </summary>
public static class CostumeScanner
{
    public const int MaxCharacter = 120;
    public const int MaxCostume = 40;
    public const int MaxPart = 9;

    public static string MeshPath(int character, int costume, int part) =>
        $"natives/stm/product/model/esf/esf{character:000}/{costume:000}/{part:00}/esf{character:000}_{costume:000}_{part:00}.mesh.{Sf6Paths.MeshVersion}";

    /// <summary>Character ID → costume IDs. A costume counts as present when its body mesh (part 01) exists.</summary>
    public static SortedDictionary<int, List<int>> Scan(GameFileSystem vfs)
    {
        var result = new SortedDictionary<int, List<int>>();
        for (int ch = 0; ch <= MaxCharacter; ch++)
        {
            List<int>? list = null;
            for (int c = 0; c <= MaxCostume; c++)
                if (vfs.Exists(MeshPath(ch, c, 1)))
                    (list ??= []).Add(c);
            if (list is not null) result[ch] = list;
        }
        return result;
    }

    /// <summary>
    /// A part the costume doesn't have is borrowed from another costume. Which one: the costume's color preset names the
    /// materials it colors for each part (head / hair), so the borrowed part is the one whose materials match those names best
    /// (e.g. Ryu 005 uses 001's head with hair, not the bald 000 head). Without a preset it falls back to 000.
    /// Part 10 (a low-poly proxy) is never loaded.
    /// </summary>
    public static List<CostumePart> Resolve(GameFileSystem vfs, int character, int costume)
    {
        var parts = new List<CostumePart>();
        CostumeColorPreset? preset = null;
        foreach (int n in CostumeColorPreset.Available(vfs, character, costume).OrderBy(n => n == 1 ? 0 : 1))
        {
            try { preset = CostumeColorPreset.Read(vfs.ReadFile(CostumeColorPreset.PresetPath(character, costume, n))!); break; }
            catch (Exception) { }
        }

        for (int p = 0; p <= MaxPart; p++)
        {
            var path = MeshPath(character, costume, p);
            if (vfs.Locate(path) is { } loc)
            {
                parts.Add(new CostumePart(PartLabel(p), path, loc));
                continue;
            }
            if (costume == 0) continue;

            // The costume's scene names the meshes the game loads: a borrowed part is the one it names, never a guess
            if (SceneMesh(vfs, character, costume, p) is var (smesh, smdf) && vfs.Locate(smesh) is { } scLoc)
            {
                int scSource = int.Parse(smesh.Split('/')[^3]);
                var scPreset = CostumeColorPreset.PresetPath(character, scSource, 1);
                parts.Add(new CostumePart($"{PartLabel(p)} (from {scSource:000})", smesh, scLoc,
                    smdf ?? FindSharedMdf(vfs, character, costume, p, scSource),
                    scSource != 0 && vfs.Exists(scPreset) ? scPreset : null));
                continue;
            }

            var wanted = preset?.MaterialsFor(p) ?? [];
            int source = -1;
            if (wanted.Count > 0)
            {
                // Extra materials the preset doesn't color count against a candidate (Ryu 002 takes 003's beardless head,
                // not 000's with esf_Beard), except mouth parts no preset ever colors: Kimberly 001/002 otherwise took
                // 003's head (no teeth, no lower face: made for a masked outfit) over 000's for its esf_Teeth00.
                // On a tie the earlier candidate, 000, stays.
                double best = 0;
                foreach (int c in new[] { 0 }.Concat(Enumerable.Range(1, MaxCostume)))
                {
                    if (c == costume || !vfs.Exists(MeshPath(character, c, p))) continue;
                    var names = MaterialNames(vfs, character, c, p);
                    if (names is null) continue;
                    int hit = names.Count(wanted.Contains);
                    int extra = names.Count(n => !wanted.Contains(n) && !NeverColored.IsMatch(n));
                    double score = hit - 0.25 * extra;
                    if (hit > 0 && score > best) { best = score; source = c; }
                }
            }
            else if (preset is null || p > 2)
            {
                source = vfs.Exists(MeshPath(character, 0, p)) ? 0 : -1;   // no preset to go by: the shared 000 part
            }
            else if (p != 2 && vfs.Exists(MeshPath(character, 0, p)))
            {
                source = 0;   // the preset colors no head materials: still show the shared head
            }
            if (source < 0) continue;

            var spath = MeshPath(character, source, p);
            if (vfs.Locate(spath) is { } sloc)
            {
                var srcPreset = CostumeColorPreset.PresetPath(character, source, 1);
                parts.Add(new CostumePart($"{PartLabel(p)} (from {source:000})", spath, sloc, FindSharedMdf(vfs, character, costume, p, source),
                    source != 0 && vfs.Exists(srcPreset) ? srcPreset : null));
            }
        }
        return parts;
    }

    /// <summary>
    /// The mesh (and material) the costume's scene loads for part <paramref name="part"/> when it lives in another costume's
    /// folder, or null. Scene esfCCCv(NN-1).scn.20, used only when it names this costume's body mesh.
    /// </summary>
    private static (string mesh, string? mdf)? SceneMesh(GameFileSystem vfs, int character, int costume, int part)
    {
        if (vfs.ReadFile($"natives/stm/product/charparam/esf/esf{character:000}/esf{character:000}v{costume - 1:00}.scn.20") is not { } scene) return null;
        var strings = Utf16Strings(scene);
        string body = $"/esf{character:000}/{costume:000}/01/esf{character:000}_{costume:000}_01.mesh";
        if (!strings.Any(s => s.EndsWith(body, StringComparison.OrdinalIgnoreCase))) return null;
        var rx = new System.Text.RegularExpressions.Regex($@"^@?product/model/esf/esf{character:000}/(\d{{3}})/{part:00}/esf{character:000}_\1_{part:00}\.mesh$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        for (int i = 0; i < strings.Count; i++)
        {
            var m = rx.Match(strings[i]);
            if (!m.Success || int.Parse(m.Groups[1].Value) == costume) continue;
            string mesh = $"natives/stm/{strings[i].TrimStart('@')}.{Sf6Paths.MeshVersion}".ToLowerInvariant();
            // The material the scene gives that mesh: the next .mdf2 named after it
            string? mdf = null;
            for (int j = i + 1; j < strings.Count && j <= i + 3; j++)
                if (strings[j].EndsWith(".mdf2", StringComparison.OrdinalIgnoreCase))
                {
                    var cand = $"natives/stm/{strings[j]}.{Sf6Paths.Mdf2Version}".ToLowerInvariant();
                    if (vfs.Exists(cand)) mdf = cand;
                    break;
                }
            return (mesh, mdf);
        }
        return null;
    }

    private static List<string> Utf16Strings(byte[] d)
    {
        var list = new List<string>();
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i + 1 < d.Length; i += 2)
        {
            char c = (char)(d[i] | d[i + 1] << 8);
            if (c >= 0x20 && c < 0x7F) { sb.Append(c); continue; }
            if (sb.Length >= 5) list.Add(sb.ToString());
            sb.Clear();
        }
        return list;
    }

    private static readonly System.Text.RegularExpressions.Regex NeverColored =
        new("teeth|tooth|tongue|mouth", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static List<string>? MaterialNames(GameFileSystem vfs, int character, int costume, int part)
    {
        var mdf = costume == 0 ? FindSharedMdf(vfs, character, 0, part, 0) : MdfPath(character, costume, part);
        if (mdf is null || vfs.ReadFile(mdf) is not { } bytes) return null;
        try { return Mdf2File.Read(bytes).Select(m => m.Name).ToList(); }
        catch (Exception) { return null; }
    }

    public static string MdfPath(int character, int costume, int part) =>
        $"natives/stm/product/model/esf/esf{character:000}/{costume:000}/{part:00}/esf{character:000}_{costume:000}_{part:00}_v00.mdf2.{Sf6Paths.Mdf2Version}";

    /// <summary>
    /// Material for a shared part (the mesh lives in 000). Order:
    ///   1. the costume's own folder (it often has just the mdf2, no mesh): {SSS}/{PP}/esf_SSS_PP_v00.mdf2
    ///   2. the default in 000: 000/{PP}/esf_000_PP.mdf2 (no _v00), then _v00
    ///   3. the same part from another costume (the mesh is the same, so material names match)
    /// </summary>
    private static string? FindSharedMdf(GameFileSystem vfs, int character, int costume, int part, int source = 0)
    {
        var candidates = new List<string>
        {
            MdfPath(character, costume, part),
            MdfPath(character, source, part),
            $"natives/stm/product/model/esf/esf{character:000}/000/{part:00}/esf{character:000}_000_{part:00}.mdf2.{Sf6Paths.Mdf2Version}",
            MdfPath(character, 0, part),
        };
        candidates.AddRange(Enumerable.Range(1, MaxCostume).Select(c => MdfPath(character, c, part)));
        return candidates.FirstOrDefault(vfs.Exists);
    }

    private static string PartLabel(int p) => p switch
    {
        0 => "00 Head",
        1 => "01 Body",
        2 => "02 Hair",
        _ => $"{p:00}",
    };
}
