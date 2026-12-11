using System.Text.Json;
using SF6Viewer.Formats.Mesh;

namespace SF6Viewer.App.Editing;

/// <summary>
/// Erase mode's removed triangles per costume and part: "esf016_003[@mod]" → ("01 Body" → mesh fingerprint + triangles).
/// Kept in erase_edits.json next to the program. A part's triangles only apply while its mesh is the same one (the
/// fingerprint), so a changed mod or a rebuilt fusion never gets holes in the wrong places.
/// </summary>
public sealed class EraseStore
{
    public sealed class PartErase
    {
        public string Mesh { get; set; } = "";
        public List<int> Triangles { get; set; } = [];
    }

    private static string FilePath => Environment.GetEnvironmentVariable("SF6_ERASE_FILE") ?? Path.Combine(AppContext.BaseDirectory, "erase_edits.json");   // env: tests
    private Dictionary<string, Dictionary<string, PartErase>> _all = [];
    private bool _dirty;

    public static EraseStore Load()
    {
        var s = new EraseStore();
        try
        {
            if (File.Exists(FilePath))
                s._all = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, PartErase>>>(File.ReadAllText(FilePath)) ?? [];
        }
        catch { s._all = []; }   // a damaged file: start empty (it is replaced on the next save)
        return s;
    }

    public static string Fingerprint(MeshData m)
    {
        ulong h = 14695981039346656037UL;
        void Add(ulong v) { h ^= v; h *= 1099511628211UL; }
        Add((ulong)m.VertexCount);
        Add((ulong)m.Indices.Length);
        foreach (var i in m.Indices) Add(i);
        for (int i = 0; i < m.Positions.Length; i += 97) Add(BitConverter.SingleToUInt32Bits(m.Positions[i]));
        return h.ToString("x16");
    }

    /// <summary>The part's erased triangles, when they were made on this same mesh.</summary>
    public IReadOnlyList<int>? Get(string costumeKey, string part, string meshFingerprint) =>
        _all.TryGetValue(costumeKey, out var parts) && parts.TryGetValue(part, out var e) && e.Mesh == meshFingerprint ? e.Triangles : null;

    public void Set(string costumeKey, string part, string meshFingerprint, IEnumerable<int> triangles)
    {
        var list = triangles.Order().ToList();
        if (!_all.TryGetValue(costumeKey, out var parts)) _all[costumeKey] = parts = [];
        if (list.Count == 0) parts.Remove(part);
        else parts[part] = new PartErase { Mesh = meshFingerprint, Triangles = list };
        if (parts.Count == 0) _all.Remove(costumeKey);
        _dirty = true;
    }

    public void SaveIfChanged()
    {
        if (!_dirty) return;
        _dirty = false;
        try
        {
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_all));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { _dirty = true; }
    }
}
