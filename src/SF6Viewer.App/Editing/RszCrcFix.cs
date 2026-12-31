using System.Buffers.Binary;
using System.Text.RegularExpressions;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App.Editing;

/// <summary>
/// A game update can change the version (CRC) of a class the RSZ data in .scn / .user / .pfb files uses. Every such file
/// lists its classes as (type hash, CRC) pairs, and the game refuses one whose CRC is not the current one: a mod that
/// carries a copy from before the update (a costume's scene, made before the SF6 update of 2026-12-17) then black-screens
/// the game when the fighter loads. When the class's data didn't change (only its CRC did), writing the current CRC
/// makes the file load again. The current CRCs are read from the game's own files (the same file in any slot).
/// </summary>
public sealed class RszCrcFix(GameFileSystem game)
{
    public static readonly Regex RszPath = new(@"\.(scn\.20|user\.2|pfb\.\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SlotRx = new(@"(esf\d{3})/(\d{3})/|(esf\d{3})_(\d{3})_|(esf\d{3})[vw](\d{2})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public GameFileSystem Game => game;

    private readonly Dictionary<uint, uint> _current = [];
    private readonly Dictionary<string, (uint[] Types, int Length)?> _read = new(StringComparer.OrdinalIgnoreCase);
    private bool _seeded;
    private readonly HashSet<uint> _proven = [];   // classes seen with only their CRC changed (same data as the game's)

    /// <summary>The (type hash, CRC, offset of the CRC) of every class entry of every RSZ block in a file</summary>
    public static List<(uint Type, uint Crc, int At)> Infos(byte[] d)
    {
        var res = new List<(uint, uint, int)>();
        var s = d.AsSpan();
        for (int p = s.IndexOf("RSZ\0"u8); p >= 0;)
        {
            if (p + 48 <= d.Length)
            {
                int obj = BinaryPrimitives.ReadInt32LittleEndian(s[(p + 8)..]), inst = BinaryPrimitives.ReadInt32LittleEndian(s[(p + 12)..]);
                long info = BinaryPrimitives.ReadInt64LittleEndian(s[(p + 24)..]);
                if (inst > 0 && inst < 1_000_000 && obj >= 0 && obj <= inst && info > 0 && p + info + inst * 8L <= d.Length)
                    for (int i = 1; i < inst; i++)
                    {
                        int at = p + (int)info + i * 8;
                        res.Add((BinaryPrimitives.ReadUInt32LittleEndian(s[at..]), BinaryPrimitives.ReadUInt32LittleEndian(s[(at + 4)..]), at + 4));
                    }
            }
            int n = s[(p + 4)..].IndexOf("RSZ\0"u8);
            p = n < 0 ? -1 : p + 4 + n;
        }
        return res;
    }

    private (uint[] Types, int Length)? Learn(string path)
    {
        if (_read.TryGetValue(path, out var known)) return known;
        (uint[], int)? shape = null;
        if (game.ReadFile(path) is { } b)
        {
            var infos = Infos(b);
            foreach (var (t, c, _) in infos) _current[t] = c;
            shape = (infos.Select(x => x.Type).ToArray(), b.Length);
        }
        _read[path] = shape;
        return shape;
    }

    /// <summary>The game's own copies of a file: the same path, and the same file in every slot of the fighter (a
    /// slot-moved mod's file has its counterpart in another slot, a costume's own prefab esf###w## in the fighter's esf###v00); once, every fighter's costume scenes for the CRCs</summary>
    private List<(uint[] Types, int Length)> LearnFor(string natives)
    {
        if (!_seeded)
        {
            _seeded = true;
            for (int ch = 1; ch <= 60; ch++)
            {
                Learn($"natives/stm/product/charparam/esf/esf{ch:000}/prefab/esf{ch:000}v00.pfb.17");
                for (int v = 0; v <= 12; v++) Learn($"natives/stm/product/charparam/esf/esf{ch:000}/esf{ch:000}v{v:00}.scn.20");
            }
        }
        string rel = natives.ToLowerInvariant();
        var forms = new List<string> { rel };
        for (int c = 0; c <= 12; c++)
            forms.Add(SlotRx.Replace(rel, m => m.Groups[1].Success ? $"{m.Groups[1].Value}/{c:000}/"
                : m.Groups[3].Success ? $"{m.Groups[3].Value}_{c:000}_" : $"{m.Groups[5].Value}v{c:00}"));
        return forms.Distinct().Select(Learn).Where(x => x is not null).Select(x => x!.Value).ToList();
    }

    /// <summary>
    /// The classes of a file whose CRC is not the game's current one, and whether the file can be fixed safely: the game
    /// has a copy of it (any slot) with the same classes in the same order and the same length, so only the CRCs changed,
    /// not the data; those classes then count as safe in other files too (a mod's edited scene). A file from an older
    /// game version whose data is laid out differently is left alone.
    /// </summary>
    public (List<uint> Stale, bool Fixable) Check(string natives, byte[] data)
    {
        var copies = LearnFor(natives);
        var infos = Infos(data);
        var stale = infos.Where(x => _current.TryGetValue(x.Type, out var c) && c != x.Crc).Select(x => x.Type).Distinct().ToList();
        if (stale.Count == 0) return (stale, false);
        var types = infos.Select(x => x.Type).ToArray();
        if (copies.Any(c => c.Length == data.Length && c.Types.AsSpan().SequenceEqual(types)))
        {
            _proven.UnionWith(stale);
            return (stale, true);
        }
        return (stale, stale.All(_proven.Contains));
    }

    /// <summary>A copy of the file with the current CRCs, or null when nothing is stale or it can't be fixed safely</summary>
    public byte[]? Fix(string natives, byte[] data)
    {
        if (Check(natives, data) is not { Fixable: true }) return null;
        var copy = (byte[])data.Clone();
        foreach (var (t, crc, at) in Infos(data))
            if (_current.TryGetValue(t, out var c) && c != crc) BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(at), c);
        return copy;
    }
}
