using System.IO.Compression;
using System.Text.Json;

namespace SF6Viewer.App.Editing;

/// <summary>
/// Paint mode's color over one material: a square image in the material's UV space (the color map's space), straight
/// sRGB color and coverage (alpha). Drawn over the material in the preview; the export paints it into the color map.
/// </summary>
public sealed class PaintLayer
{
    public const int DefaultSize = 2048;
    public int Size { get; }
    /// <summary>RGBA8, row 0 = v 0 (the top of the texture, as the color map is stored)</summary>
    public byte[] Rgba { get; }
    /// <summary>Texels changed since the GPU copy was last updated (x0, y0, x1, y1 inclusive); null when none</summary>
    public (int x0, int y0, int x1, int y1)? Dirty;

    public PaintLayer(int size = DefaultSize, byte[]? rgba = null)
    {
        Size = size;
        Rgba = rgba ?? new byte[size * size * 4];
    }

    public bool IsEmpty()
    {
        for (int i = 3; i < Rgba.Length; i += 4) if (Rgba[i] != 0) return false;
        return true;
    }

    public void MarkDirty(int x0, int y0, int x1, int y1) =>
        Dirty = Dirty is { } d ? (Math.Min(d.x0, x0), Math.Min(d.y0, y0), Math.Max(d.x1, x1), Math.Max(d.y1, y1)) : (x0, y0, x1, y1);

    public PaintLayer Clone() => new(Size, (byte[])Rgba.Clone());

    /// <summary>Bilinear coverage and color at (u, v), wrapped. Color is straight sRGB 0..1.</summary>
    public (float r, float g, float b, float a) Sample(float u, float v)
    {
        u -= MathF.Floor(u); v -= MathF.Floor(v);
        float fx = u * Size - 0.5f, fy = v * Size - 0.5f;
        int x0 = (int)MathF.Floor(fx), y0 = (int)MathF.Floor(fy);
        float tx = fx - x0, ty = fy - y0;
        float r = 0, g = 0, b = 0, a = 0;
        for (int k = 0; k < 4; k++)
        {
            int x = ((x0 + (k & 1)) % Size + Size) % Size, y = ((y0 + (k >> 1)) % Size + Size) % Size;
            float w = ((k & 1) == 1 ? tx : 1 - tx) * ((k >> 1) == 1 ? ty : 1 - ty);
            int i = (y * Size + x) * 4;
            float aa = Rgba[i + 3] / 255f * w;   // color weighted by coverage, so unpainted texels don't darken the edge
            r += Rgba[i] / 255f * aa; g += Rgba[i + 1] / 255f * aa; b += Rgba[i + 2] / 255f * aa; a += aa;
        }
        return a > 1e-6f ? (r / a, g / a, b / a, a) : (0, 0, 0, 0);
    }
}

/// <summary>
/// Paint mode's layers per costume and material: "esf016_003[@mod]" → ("01 Body|esf_ClothA" → mesh fingerprint + file).
/// The images are kept in a paint_edits folder next to the program (compressed RGBA); a layer only applies while its
/// part's mesh is the same one, so a changed mod never gets paint in the wrong places.
/// </summary>
public sealed class PaintStore
{
    public sealed class Entry
    {
        public string Mesh { get; set; } = "";
        public string File { get; set; } = "";
        public int Size { get; set; }
    }

    private static string Folder => Environment.GetEnvironmentVariable("SF6_PAINT_DIR") ?? Path.Combine(AppContext.BaseDirectory, "paint_edits");   // env: tests
    private static string IndexPath => Path.Combine(Folder, "index.json");
    private Dictionary<string, Dictionary<string, Entry>> _all = [];

    public static PaintStore Load()
    {
        var s = new PaintStore();
        try
        {
            if (System.IO.File.Exists(IndexPath))
                s._all = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, Entry>>>(System.IO.File.ReadAllText(IndexPath)) ?? [];
        }
        catch { s._all = []; }
        return s;
    }

    public PaintLayer? Get(string costumeKey, string materialKey, string meshFingerprint)
    {
        if (!_all.TryGetValue(costumeKey, out var mats) || !mats.TryGetValue(materialKey, out var e) || e.Mesh.Length > 0 && e.Mesh != meshFingerprint) return null;
        try
        {
            using var fs = System.IO.File.OpenRead(Path.Combine(Folder, e.File));
            using var z = new ZLibStream(fs, CompressionMode.Decompress);
            var px = new byte[e.Size * e.Size * 4];
            z.ReadExactly(px);
            return new PaintLayer(e.Size, px);
        }
        catch { return null; }
    }

    /// <summary>Tests (--export): every layer saved for a costume, whatever mesh it was made on</summary>
    public Dictionary<string, PaintLayer> All(string costumeKey) =>
        (_all.GetValueOrDefault(costumeKey) ?? []).Select(kv => (kv.Key, layer: Get(costumeKey, kv.Key, kv.Value.Mesh)))
            .Where(x => x.layer is not null).ToDictionary(x => x.Key, x => x.layer!);

    /// <summary>Counts the changes of this run (real mode follows them)</summary>
    public int Revision { get; private set; }

    /// <summary>Saves the layer (or removes it when <paramref name="layer"/> is null or has no paint).</summary>
    public void Set(string costumeKey, string materialKey, string meshFingerprint, PaintLayer? layer)
    {
        Revision++;
        if (!_all.TryGetValue(costumeKey, out var mats)) _all[costumeKey] = mats = [];
        string file = FileName(costumeKey, materialKey);
        try
        {
            Directory.CreateDirectory(Folder);
            if (layer is null || layer.IsEmpty())
            {
                mats.Remove(materialKey);
                try { System.IO.File.Delete(Path.Combine(Folder, file)); } catch { }
            }
            else
            {
                var tmp = Path.Combine(Folder, file + ".tmp");
                using (var fs = System.IO.File.Create(tmp))
                using (var z = new ZLibStream(fs, CompressionLevel.Fastest))
                    z.Write(layer.Rgba);
                System.IO.File.Move(tmp, Path.Combine(Folder, file), overwrite: true);
                mats[materialKey] = new Entry { Mesh = meshFingerprint, File = file, Size = layer.Size };
            }
            if (mats.Count == 0) _all.Remove(costumeKey);
            var itmp = IndexPath + ".tmp";
            System.IO.File.WriteAllText(itmp, JsonSerializer.Serialize(_all));
            System.IO.File.Move(itmp, IndexPath, overwrite: true);
        }
        catch { }
    }

    /// <summary>Another build of the costume (a fusion rebuilt): it gets the paint of the build before. The paint is on the
    /// materials' UVs, which a rebuild doesn't change, so it applies to whatever mesh loads next (saved again on its next stroke).</summary>
    public void Carry(string fromCostumeKey, string toCostumeKey)
    {
        if (fromCostumeKey == toCostumeKey) return;
        try
        {
            Directory.CreateDirectory(Folder);
            if (_all.Remove(toCostumeKey, out var old))
                foreach (var e in old.Values) try { System.IO.File.Delete(Path.Combine(Folder, e.File)); } catch { }
            if (_all.TryGetValue(fromCostumeKey, out var mats))
            {
                var copy = new Dictionary<string, Entry>();
                foreach (var (key, e) in mats)
                {
                    string file = FileName(toCostumeKey, key);
                    System.IO.File.Copy(Path.Combine(Folder, e.File), Path.Combine(Folder, file), overwrite: true);
                    copy[key] = new Entry { Mesh = "", File = file, Size = e.Size };
                }
                _all[toCostumeKey] = copy;
            }
            var itmp = IndexPath + ".tmp";
            System.IO.File.WriteAllText(itmp, JsonSerializer.Serialize(_all));
            System.IO.File.Move(itmp, IndexPath, overwrite: true);
        }
        catch { }
    }

    private static string FileName(string costumeKey, string materialKey)
    {
        ulong h = 14695981039346656037UL;
        foreach (char c in costumeKey + "\n" + materialKey) { h ^= c; h *= 1099511628211UL; }
        return h.ToString("x16") + ".paint";
    }
}
