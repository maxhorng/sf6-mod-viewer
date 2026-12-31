using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using SF6Viewer.App.Rendering;
using SF6Viewer.App.Ui;
using SF6Viewer.Formats.Mesh;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App;

/// <summary>
/// Body shape (Edit tab): sliders for the bust, waist, hips, thighs, calves, arms and shoulders, both sides alike. The
/// costume's meshes (body and clothes together) are reshaped by their bones, see <see cref="BodyShaper"/>; the shape is
/// remembered per costume (body_shape.json) and the export writes the reshaped meshes.
/// </summary>
public sealed partial class ViewerApp
{
    private static string BodyShapePath => Environment.GetEnvironmentVariable("SF6_BODY_FILE") ?? Path.Combine(AppContext.BaseDirectory, "body_shape.json");   // env: tests
    private Dictionary<string, float[]>? _bodyShapes;
    private BodyShape _bodyShape = new();
    private BodyShape? _bodyShapeShown;
    private DateTime _bodyShapeApplied;

    private Dictionary<string, float[]> BodyShapes
    {
        get
        {
            if (_bodyShapes is not null) return _bodyShapes;
            try { _bodyShapes = File.Exists(BodyShapePath) ? JsonSerializer.Deserialize<Dictionary<string, float[]>>(File.ReadAllText(BodyShapePath)) : null; }
            catch { }
            return _bodyShapes ??= [];
        }
    }

    private int _bodyShapeRevision;

    private void SaveBodyShape()
    {
        _bodyShapeRevision++;
        if (_bodyShape.IsNeutral) BodyShapes.Remove(EraseCostumeKey);
        else BodyShapes[EraseCostumeKey] = _bodyShape.ToArray();
        try
        {
            var tmp = BodyShapePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(BodyShapes));
            File.Move(tmp, BodyShapePath, overwrite: true);
        }
        catch { }
    }

    /// <summary>After a load: this costume's remembered shape.</summary>
    private void ApplyStoredBodyShape()
    {
        _bodyShape = _source == Source.Costume && BodyShapes.TryGetValue(EraseCostumeKey, out var a) ? BodyShape.FromArray(a) : new BodyShape();
        _bodyShapeShown = null;
        ShowBodyShape();
    }

    /// <summary>The parts the shape is applied to: the costume's own meshes (a shared head is used by other costumes too).</summary>
    private bool CanShape(GpuPart p) => CanErase(p) && p.Mesh.BoneIndices is not null;

    private void ShowBodyShape()
    {
        if (_bodyShapeShown == _bodyShape) return;
        _bodyShapeShown = _bodyShape;
        _bodyShapeApplied = DateTime.UtcNow;
        foreach (var p in _model.Parts)
        {
            var shaped = CanShape(p) ? BodyShaper.Shape(p.Mesh, _bodyShape) : null;
            if (shaped is null && p.ShapedPositions is null) continue;
            p.ShapedPositions = shaped;
            _model.UploadPositions(p);
        }
    }

    private static readonly (string label, string tip)[] BodyShapeRows =
    [
        ("Bust", "Bigger or smaller chest (pushed forward from the ribs)."),
        ("Waist", "Thicker or thinner waist and belly."),
        ("Hips", "Wider or narrower hips and bottom."),
        ("Thighs", "Thicker or thinner thighs."),
        ("Calves", "Thicker or thinner lower legs."),
        ("Arms", "Thicker or thinner arms (they keep their length)."),
        ("Shoulders", "Broader or narrower shoulders."),
    ];

    /// <summary>The Body shape section of the Edit tab.</summary>
    private void DrawBodyShapeSection()
    {
        ImGui.SeparatorText(Loc.T("Body shape"));
        if (_source != Source.Costume || _model.Parts.Count == 0) { ImGui.TextDisabled(Loc.T("Load a costume first.")); return; }
        if (!_model.Parts.Any(CanShape)) { ImGui.TextDisabled(Loc.T("This costume has no meshes of its own to reshape.")); return; }
        Theme.HelpTip(Loc.T("Changes the body's proportions. The body and the clothes on it change together, both sides alike, and the export writes the reshaped meshes (the same vertices, so cloth physics still works). Ctrl + click a slider to type a value."));

        var values = _bodyShape.ToArray();
        bool changed = false, released = false;
        for (int i = 0; i < BodyShapeRows.Length; i++)
        {
            Theme.Row(Loc.T(BodyShapeRows[i].label), 110);
            float pct = values[i] * 100f;
            ImGui.SetNextItemWidth(-30);
            if (ImGui.SliderFloat($"##bshape{i}", ref pct, 60f, 160f, "%.0f %%")) { values[i] = Math.Clamp(pct, 30f, 300f) / 100f; changed = true; }
            released |= ImGui.IsItemDeactivatedAfterEdit();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(Loc.T(BodyShapeRows[i].tip));
            ImGui.SameLine();
            ImGui.BeginDisabled(MathF.Abs(values[i] - 1) < 0.001f);
            if (ImGui.SmallButton($"x##bshapereset{i}")) { values[i] = 1; changed = true; released = true; }
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(Loc.T("Reset"));
        }
        if (changed) _bodyShape = BodyShape.FromArray(values);
        // while dragging: at most ten times a second (each update reshapes and uploads the whole costume)
        if (released || (changed && (DateTime.UtcNow - _bodyShapeApplied).TotalMilliseconds > 100)) ShowBodyShape();
        if (released) SaveBodyShape();
        if (!changed && _bodyShapeShown != _bodyShape && (DateTime.UtcNow - _bodyShapeApplied).TotalMilliseconds > 100) ShowBodyShape();

        ImGui.BeginDisabled(_bodyShape.IsNeutral);
        if (ImGui.Button(Loc.T("Reset the body shape") + "##bshapeall", new Vector2(-1, 0)))
        {
            _bodyShape = new BodyShape();
            ShowBodyShape();
            SaveBodyShape();
        }
        ImGui.EndDisabled();
        if (_model.Parts.Any(p => !CanShape(p) && p.Mesh.BoneIndices is not null))
        {
            ImGui.PushTextWrapPos(0);
            ImGui.TextDisabled(Loc.F("Not reshaped (shared with other costumes): {0}", string.Join(", ", _model.Parts.Where(p => !CanShape(p) && p.Mesh.BoneIndices is not null).Select(p => p.Label))));
            ImGui.PopTextWrapPos();
        }
        ImGui.Spacing();
    }

    /// <summary>For the export: the costume's meshes reshaped, over <paramref name="files"/> (the erased meshes, if any).</summary>
    private void AddBodyShapedMeshFiles(GameFileSystem vfs, Dictionary<string, byte[]> files, List<string> log)
    {
        if (_bodyShape.IsNeutral || _source != Source.Costume) return;
        foreach (var p in _model.Parts)
        {
            if (!CanShape(p)) continue;
            var bytes = files.TryGetValue(p.MeshPath, out var e) ? e : vfs.ReadFile(p.MeshPath);
            if (bytes is null) { log.Add(Loc.F("Could not read {0}", p.MeshPath)); continue; }
            try
            {
                if (BodyShaper.Apply(bytes, _bodyShape) is not { } r) continue;
                files[p.MeshPath] = r.Data;
                log.Add(Loc.F("{0}: body shape changed ({1} vertices moved)", p.Label, r.Moved.ToString("N0")));
            }
            catch (Exception ex) { log.Add(Loc.F("{0}: could not change the body shape ({1})", p.Label, ex.Message)); }
        }
    }

    /// <summary>
    /// Tests (--snapshot with SF6_BODY_SHAPE="bust,waist,hips,thighs,calves,arms,shoulders" as sizes, 1 = unchanged):
    /// the shape shown; SF6_BODY_DUMP=dir also writes the reshaped meshes there.
    /// </summary>
    public void BodyShapeForSnapshot(string spec)
    {
        _bodyShape = BodyShape.FromArray(spec.Split(',').Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray());
        ShowBodyShape();
        Console.WriteLine($"body shape: {string.Join(", ", _model.Parts.Where(p => p.ShapedPositions is not null).Select(p => p.Label))}");
        if (Environment.GetEnvironmentVariable("SF6_BODY_DUMP") is { } dump && _vfs is not null)
        {
            var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var log = new List<string>();
            AddBodyShapedMeshFiles(ActiveVfs ?? _vfs, files, log);
            foreach (var (path, data) in files)
            {
                var file = Path.Combine(dump, path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, data);
            }
            foreach (var l in log) Console.WriteLine("dump: " + l);
        }
    }
}
