using System.Text.Json;
using SF6Viewer.Formats.Mesh;

namespace SF6Viewer.App.Editing;

/// <summary>
/// Erase mode's removed triangles per costume and part: "esf016_003[@mod]" → ("01 Body" → mesh fingerprint + triangles).
/// Kept in erase_edits.json next to the program. A part's triangles only apply while its mesh is the same one (the
/// fingerprint). On another build of the same costume (a fusion rebuilt after a piece was turned on or off, or with the
/// body's skin weights) the triangles are found again per material: each material's own triangles keep their order, so a
/// material with the same triangle count gets the same holes. A material that changed shape gets none.
/// </summary>
public sealed class EraseStore
{
    public sealed class PartErase
    {
        public string Mesh { get; set; } = "";
        public List<int> Triangles { get; set; } = [];
        /// <summary>The same triangles per material ("name#n": the n-th submesh of that material): triangle count and the
        /// erased ones counted from the material's first triangle</summary>
        public Dictionary<string, MaterialErase>? ByMaterial { get; set; }
    }

    public sealed class MaterialErase
    {
        public int Count { get; set; }
        public List<int> Triangles { get; set; } = [];
    }

    /// <summary>The mesh's submeshes as ("material#n", first triangle, triangle count)</summary>
    private static List<(string key, int first, int count)> Groups(MeshData m)
    {
        var list = new List<(string, int, int)>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var s in m.SubMeshes)
        {
            string name = s.MaterialIndex >= 0 && s.MaterialIndex < m.MaterialNames.Count ? m.MaterialNames[s.MaterialIndex] : $"material_{s.MaterialIndex}";
            int n = seen.GetValueOrDefault(name);
            seen[name] = n + 1;
            list.Add(($"{name}#{n}", s.IndexStart / 3, s.IndexCount / 3));
        }
        return list;
    }

    private static string FilePath => Environment.GetEnvironmentVariable("SF6_ERASE_FILE") ?? Path.Combine(AppContext.BaseDirectory, "erase_edits.json");   // env: tests
    private Dictionary<string, Dictionary<string, PartErase>> _all = [];
    private bool _dirty;
    /// <summary>Counts the changes of this run (real mode follows them)</summary>
    public int Revision { get; private set; }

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

    /// <summary>The part's erased triangles: as saved on this same mesh, else found again per material (another build of it).</summary>
    public IReadOnlyList<int>? Get(string costumeKey, string part, MeshData mesh)
    {
        if (!_all.TryGetValue(costumeKey, out var parts) || !parts.TryGetValue(part, out var e)) return null;
        if (e.Mesh == Fingerprint(mesh)) return e.Triangles;
        if (e.ByMaterial is null) return null;
        var list = new List<int>();
        foreach (var (key, first, count) in Groups(mesh))
            if (e.ByMaterial.TryGetValue(key, out var me) && me.Count == count)
                foreach (int t in me.Triangles) if (t < count) list.Add(first + t);
        return list;
    }

    public void Set(string costumeKey, string part, MeshData mesh, IEnumerable<int> triangles)
    {
        var list = triangles.Order().ToList();
        if (!_all.TryGetValue(costumeKey, out var parts)) _all[costumeKey] = parts = [];
        if (list.Count == 0) parts.Remove(part);
        else
        {
            var byMat = new Dictionary<string, MaterialErase>(StringComparer.Ordinal);
            var groups = Groups(mesh);
            foreach (int t in list)
                foreach (var (key, first, count) in groups)
                    if (t >= first && t < first + count)
                    {
                        if (!byMat.TryGetValue(key, out var me)) byMat[key] = me = new MaterialErase { Count = count };
                        me.Triangles.Add(t - first);
                        break;
                    }
            parts[part] = new PartErase { Mesh = Fingerprint(mesh), Triangles = list, ByMaterial = byMat };
        }
        if (parts.Count == 0) _all.Remove(costumeKey);
        _dirty = true;
        Revision++;
    }

    /// <summary>Another build of the costume (its fingerprint changed): it gets the erased triangles of the build before,
    /// found again per material when it loads. The newest build's state always wins, also when that is nothing erased.</summary>
    public void Carry(string fromCostumeKey, string toCostumeKey)
    {
        if (fromCostumeKey == toCostumeKey) return;
        if (_all.TryGetValue(fromCostumeKey, out var parts))
            _all[toCostumeKey] = parts.ToDictionary(kv => kv.Key, kv => new PartErase
            {
                Mesh = kv.Value.Mesh, Triangles = [.. kv.Value.Triangles],
                ByMaterial = kv.Value.ByMaterial?.ToDictionary(m => m.Key, m => new MaterialErase { Count = m.Value.Count, Triangles = [.. m.Value.Triangles] }),
            });
        else if (!_all.Remove(toCostumeKey)) return;
        _dirty = true;
        SaveIfChanged();
    }

    // ------------------------------------------------------------------ locked materials

    private static string LockPath => Environment.GetEnvironmentVariable("SF6_LOCK_FILE") ?? Path.Combine(AppContext.BaseDirectory, "erase_locks.json");   // env: tests
    /// <summary>"esf016_001" → material keys ("01 Body|esf_ClothA_Belt") the eraser leaves alone. Per costume, not per
    /// mod: a fusion rebuild or another mod version keeps them (same material names).</summary>
    private Dictionary<string, HashSet<string>>? _locks;
    private bool _locksDirty;

    private Dictionary<string, HashSet<string>> Locks
    {
        get
        {
            if (_locks is not null) return _locks;
            try
            {
                _locks = File.Exists(LockPath)
                    ? (JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(LockPath)) ?? [])
                        .ToDictionary(kv => kv.Key, kv => new HashSet<string>(kv.Value, StringComparer.Ordinal))
                    : [];
            }
            catch { _locks = []; }
            return _locks;
        }
    }

    public bool IsLocked(string costume, string materialKey) => Locks.TryGetValue(costume, out var s) && s.Contains(materialKey);

    public int LockedCount(string costume) => Locks.TryGetValue(costume, out var s) ? s.Count : 0;

    public void SetLocked(string costume, string materialKey, bool locked)
    {
        if (!Locks.TryGetValue(costume, out var s)) Locks[costume] = s = new HashSet<string>(StringComparer.Ordinal);
        if (locked ? !s.Add(materialKey) : !s.Remove(materialKey)) return;
        if (s.Count == 0) Locks.Remove(costume);
        _locksDirty = true;
        SaveLocks();
    }

    public void UnlockAll(string costume)
    {
        if (Locks.Remove(costume)) { _locksDirty = true; SaveLocks(); }
    }

    private void SaveLocks()
    {
        if (!_locksDirty || _locks is null) return;
        _locksDirty = false;
        try
        {
            var tmp = LockPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_locks.ToDictionary(kv => kv.Key, kv => kv.Value.Order().ToList())));
            File.Move(tmp, LockPath, overwrite: true);
        }
        catch { _locksDirty = true; }
    }

    public void SaveIfChanged()
    {
        SaveLocks();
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
