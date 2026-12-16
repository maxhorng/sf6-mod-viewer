using System.Numerics;
using ImGuiNET;
using Silk.NET.OpenGL;
using SF6Viewer.App.Editing;
using SF6Viewer.App.Rendering;
using SF6Viewer.App.Ui;

namespace SF6Viewer.App;

/// <summary>
/// Paint mode (Edit tab): an airbrush that sprays color onto the model, like a spray can. Left drag sprays (holding
/// still builds the color up), Shift + left drag takes paint away, Alt + left drag still turns the camera. The paint is
/// kept per costume and material (paint_edits folder) and the export paints it into the color maps.
/// </summary>
public sealed partial class ViewerApp
{
    private readonly PaintStore _paintStore = PaintStore.Load();
    private readonly Dictionary<string, PaintLayer> _paintLayers = [];
    private bool _paintMode;
    private Vector3 _paintColor = new(0.9f, 0.1f, 0.15f);
    private float _paintRadius = 30f, _paintFlow = 0.5f, _paintOpacity = 1f, _paintHardness = 0.3f, _paintDepthCm = 3f;
    private bool _paintClothesOnly;
    private bool _paintStroke;
    /// <summary>The stroke being sprayed: each touched layer's pixels before it, and the area it changed</summary>
    private Dictionary<string, (byte[] before, (int x0, int y0, int x1, int y1) rect)>? _paintCurrent;
    private readonly List<List<(string key, int x0, int y0, int w, int h, byte[] before)>> _paintUndo = [];
    private Vector2 _paintLastDab = new(float.NaN);
    private bool _paintModeForTest;

    private static readonly Vector3[] PaintSwatches =
    [
        new(0.02f, 0.02f, 0.02f), new(1f, 1f, 1f), new(0.85f, 0.05f, 0.1f), new(1f, 0.45f, 0.75f),
        new(1f, 0.55f, 0.05f), new(1f, 0.85f, 0.1f), new(0.1f, 0.7f, 0.25f), new(0.1f, 0.35f, 0.95f),
        new(0.5f, 0.15f, 0.8f), new(0.45f, 0.28f, 0.15f), new(0.95f, 0.75f, 0.6f), new(0.5f, 0.5f, 0.5f),
    ];

    /// <summary>Erase or paint mode: the pose holds still and the left mouse button is the brush</summary>
    private bool BrushMode => _eraseMode || _paintMode;

    private int PaintedCount => _paintLayers.Count;

    /// <summary>Tests (--uishot mod with SF6_UI_MULTISLOT="1,2,3"): several export slots ticked</summary>
    public void MultiSlotForTest(string slots)
    {
        _exportMulti = true;
        _exportSlotFor = _settings.LastCharacter * 1000 + _settings.LastCostume;
        foreach (var s in slots.Split(',')) _exportSlots.Add(int.Parse(s));
        _modName = "Test mod";
    }

    /// <summary>Tests (--uishot with SF6_UI_PAINT): open the Edit tab in paint mode.</summary>
    public void StartPaintModeForTest() => _paintModeForTest = true;

    private bool CanPaint(GpuPart p, CpuMaterial m) => _source == Source.Costume && !IsEraseLocked(p, m);

    /// <summary>The layer of a material; a new empty one when <paramref name="create"/> (spraying), else only an existing one</summary>
    private PaintLayer? PaintLayerFor(string key, bool create)
    {
        if (_paintLayers.TryGetValue(key, out var l)) return l;
        if (!create) return null;
        l = new PaintLayer();
        _paintLayers[key] = l;
        return l;
    }

    /// <summary>After a load: the remembered paint of this costume's materials, if the meshes are the same.</summary>
    private void ApplyStoredPaint()
    {
        ClearPaintTextures();
        _paintLayers.Clear();
        _paintUndo.Clear();
        _paintCurrent = null;
        _paintStroke = false;
        if (_source != Source.Costume) return;
        foreach (var p in _model.Parts)
        {
            string fp = EraseStore.Fingerprint(p.Mesh);
            foreach (var mat in p.Draws.Select(d => d.mat).Distinct())
            {
                string key = MaterialEditStore.MaterialKey(p.Label, mat.Name);
                if (_paintLayers.ContainsKey(key) || _paintStore.Get(EraseCostumeKey, key, fp) is not { } layer) continue;
                _paintLayers[key] = layer;
                layer.Dirty = (0, 0, layer.Size - 1, layer.Size - 1);
            }
        }
        UploadPaint();
    }

    private void ClearPaintTextures()
    {
        foreach (var t in _model.PaintTextures.Values) _gl.DeleteTexture(t);
        _model.PaintTextures.Clear();
    }

    /// <summary>Copies the changed parts of the layers to their GL textures (made on first use).</summary>
    private unsafe void UploadPaint()
    {
        foreach (var (key, layer) in _paintLayers)
        {
            bool fresh = !_model.PaintTextures.TryGetValue(key, out uint tex);
            if (!fresh && layer.Dirty is null) continue;
            _gl.ActiveTexture(TextureUnit.Texture7);
            if (fresh)
            {
                tex = _gl.GenTexture();
                _gl.BindTexture(TextureTarget.Texture2D, tex);
                // No mipmaps: averaging painted with unpainted texels would put a dark rim around the paint at a distance
                _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
                _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
                _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
                _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
                fixed (byte* p = layer.Rgba)
                    _gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Srgb8Alpha8, (uint)layer.Size, (uint)layer.Size, 0, PixelFormat.Rgba, PixelType.UnsignedByte, p);
                _model.PaintTextures[key] = tex;
            }
            else if (layer.Dirty is { } d)
            {
                _gl.BindTexture(TextureTarget.Texture2D, tex);
                _gl.PixelStore(PixelStoreParameter.UnpackRowLength, layer.Size);
                _gl.PixelStore(PixelStoreParameter.UnpackSkipPixels, d.x0);
                _gl.PixelStore(PixelStoreParameter.UnpackSkipRows, d.y0);
                _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
                fixed (byte* p = layer.Rgba)
                    _gl.TexSubImage2D(TextureTarget.Texture2D, 0, d.x0, d.y0, (uint)(d.x1 - d.x0 + 1), (uint)(d.y1 - d.y0 + 1), PixelFormat.Rgba, PixelType.UnsignedByte, p);
                _gl.PixelStore(PixelStoreParameter.UnpackRowLength, 0);
                _gl.PixelStore(PixelStoreParameter.UnpackSkipPixels, 0);
                _gl.PixelStore(PixelStoreParameter.UnpackSkipRows, 0);
                _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
            }
            layer.Dirty = null;
        }
        // Layers that were removed (cleared, undone to nothing)
        foreach (var key in _model.PaintTextures.Keys.Where(k => !_paintLayers.ContainsKey(k)).ToList())
        {
            _gl.DeleteTexture(_model.PaintTextures[key]);
            _model.PaintTextures.Remove(key);
        }
        _gl.BindTexture(TextureTarget.Texture2D, 0);
        _gl.ActiveTexture(TextureUnit.Texture0);
    }

    private void SavePaint(string key)
    {
        string label = key[..key.IndexOf('|')];
        if (_model.Parts.FirstOrDefault(p => p.Label == label) is not { } part) return;
        var layer = _paintLayers.GetValueOrDefault(key);
        if (layer is not null && layer.IsEmpty())
        {
            _paintLayers.Remove(key);
            layer = null;
        }
        _paintStore.Set(EraseCostumeKey, key, EraseStore.Fingerprint(part.Mesh), layer);
    }

    private PaintBrush.Spray CurrentSpray(bool erase, float strength) =>
        new(_paintColor, strength, _paintOpacity, _paintHardness, erase, _paintDepthCm / 100f, _paintClothesOnly);

    /// <summary>One dab of the brush; the layers' pixels are remembered for undo the first time a stroke touches them.</summary>
    private void PaintDab(Vector2 mouse, Vector2 screen, bool erase, float strength)
    {
        var before = new Dictionary<string, byte[]>();
        var changed = PaintBrush.Dab(_model, _lastViewProj, mouse, screen, _paintRadius, CurrentSpray(erase, strength),
            CanPaint, (key, create) =>
            {
                bool existed = _paintLayers.ContainsKey(key);
                var l = PaintLayerFor(key, create);
                if (l is not null && _paintCurrent is not null && !_paintCurrent.ContainsKey(key))
                    before[key] = existed ? (byte[])l.Rgba.Clone() : new byte[l.Rgba.Length];
                return l;
            });
        if (_paintCurrent is null) return;
        foreach (var (k, b) in before) _paintCurrent[k] = (b, (int.MaxValue, int.MaxValue, -1, -1));
        foreach (var key in changed)
        {
            if (!_paintCurrent.TryGetValue(key, out var cur) || _paintLayers[key].Dirty is not { } d) continue;
            var r = cur.rect;
            _paintCurrent[key] = (cur.before, (Math.Min(r.x0, d.x0), Math.Min(r.y0, d.y0), Math.Max(r.x1, d.x1), Math.Max(r.y1, d.y1)));
        }
    }

    /// <summary>Called every frame: the brush circle, spraying while the mouse is held, Ctrl+Z.</summary>
    private void UpdatePaint(float dt)
    {
        if (!_paintMode) { _paintStroke = false; return; }
        if (_source != Source.Costume || _model.Parts.Count == 0) return;
        var io = ImGui.GetIO();
        if (!io.WantTextInput)
        {
            if (io.KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.Z)) UndoPaint();
            if (ImGui.IsKeyPressed(ImGuiKey.LeftBracket)) _paintRadius = MathF.Max(3, _paintRadius / 1.2f);
            if (ImGui.IsKeyPressed(ImGuiKey.RightBracket)) _paintRadius = MathF.Min(300, _paintRadius * 1.2f);
        }
        bool overScene = !io.WantCaptureMouse || _paintStroke;
        bool erase = io.KeyShift;
        var mouse = io.MousePos;
        if (overScene && !io.KeyAlt)
        {
            var dl = ImGui.GetForegroundDrawList();
            var c = erase ? new Vector4(0.45f, 0.9f, 0.5f, 0.95f) : new Vector4(_paintColor, 0.95f);
            dl.AddCircle(mouse, _paintRadius, ImGui.GetColorU32(new Vector4(0, 0, 0, 0.6f)), 48, 3.5f);
            dl.AddCircle(mouse, _paintRadius, ImGui.GetColorU32(c), 48, 2f);
            if (_paintHardness < 0.95f) dl.AddCircle(mouse, _paintRadius * Math.Clamp(_paintHardness, 0.05f, 1f), ImGui.GetColorU32(c with { W = 0.45f }), 48, 1f);
        }

        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && !io.WantCaptureMouse && !io.KeyAlt)
        {
            _paintStroke = true;
            _paintCurrent = [];
            _paintLastDab = new Vector2(float.NaN);
        }
        if (_paintStroke && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            // Airbrush: the color builds up with time where the brush stays, and evenly along a fast stroke (dabs at
            // a quarter of the brush apart in between)
            float perSecond = 1f - MathF.Pow(1f - Math.Clamp(_paintFlow, 0.01f, 1f), 8f);
            float k = Math.Clamp(1f - MathF.Pow(1f - perSecond, Math.Clamp(dt, 0.001f, 0.1f) * 4f), 0.005f, 1f);
            var from = float.IsNaN(_paintLastDab.X) ? mouse : _paintLastDab;
            float dist = Vector2.Distance(from, mouse), step = MathF.Max(1f, _paintRadius * 0.25f);
            int n = Math.Clamp((int)(dist / step), 0, 64);
            float kStep = n > 0 ? MathF.Max(k, Math.Clamp(_paintFlow, 0.01f, 1f) * 0.25f) : k;
            for (int i = 1; i <= n; i++) PaintDab(Vector2.Lerp(from, mouse, i / (float)n), io.DisplaySize, erase, kStep);
            if (n == 0) PaintDab(mouse, io.DisplaySize, erase, k);
            _paintLastDab = n > 0 || float.IsNaN(_paintLastDab.X) ? mouse : _paintLastDab;
            UploadPaint();
        }
        if (_paintStroke && !ImGui.IsMouseDown(ImGuiMouseButton.Left)) EndPaintStroke();
    }

    private void EndPaintStroke()
    {
        _paintStroke = false;
        if (_paintCurrent is { Count: > 0 })
        {
            var stroke = new List<(string key, int x0, int y0, int w, int h, byte[] before)>();
            foreach (var (key, (before, r)) in _paintCurrent)
            {
                if (r.x1 < 0 || !_paintLayers.TryGetValue(key, out var layer)) continue;
                int w = r.x1 - r.x0 + 1, h = r.y1 - r.y0 + 1, n = layer.Size;
                var crop = new byte[w * h * 4];
                for (int y = 0; y < h; y++) System.Buffer.BlockCopy(before, ((r.y0 + y) * n + r.x0) * 4, crop, y * w * 4, w * 4);
                stroke.Add((key, r.x0, r.y0, w, h, crop));
                SavePaint(key);
            }
            if (stroke.Count > 0)
            {
                _paintUndo.Add(stroke);
                if (_paintUndo.Count > 40) _paintUndo.RemoveAt(0);
            }
            // Layers that were only looked at (spray on, nothing changed): don't keep empty ones
            foreach (var key in _paintCurrent.Keys.Where(k => _paintLayers.TryGetValue(k, out var l) && l.IsEmpty()).ToList())
                _paintLayers.Remove(key);
            UploadPaint();
        }
        _paintCurrent = null;
    }

    private void UndoPaint()
    {
        if (_paintStroke || _paintUndo.Count == 0) return;
        var stroke = _paintUndo[^1];
        _paintUndo.RemoveAt(_paintUndo.Count - 1);
        foreach (var (key, x0, y0, w, h, before) in stroke)
        {
            var layer = PaintLayerFor(key, true)!;
            int n = layer.Size;
            for (int y = 0; y < h; y++) System.Buffer.BlockCopy(before, y * w * 4, layer.Rgba, ((y0 + y) * n + x0) * 4, w * 4);
            layer.MarkDirty(x0, y0, x0 + w - 1, y0 + h - 1);
            SavePaint(key);
        }
        UploadPaint();
    }

    private void ClearPaint()
    {
        foreach (var key in _paintLayers.Keys.ToList())
        {
            _paintLayers.Remove(key);
            SavePaint(key);
        }
        _paintUndo.Clear();
        UploadPaint();
    }

    /// <summary>Paint mode's section of the Edit tab (under erase mode).</summary>
    private void DrawPaintSection()
    {
        ImGui.SeparatorText(Loc.T("Airbrush"));
        if (_paintModeForTest) { _paintMode = true; _eraseMode = false; _paintModeForTest = false; }
        if (_paintMode)
        {
            if (Theme.PrimaryButton(Loc.T("Stop painting") + "##painttoggle", new Vector2(-1, 30))) { EndPaintStroke(); _paintMode = false; }
        }
        else if (ImGui.Button(Loc.T("Spray paint on the model...") + "##painttoggle", new Vector2(-1, 30))) { _paintMode = true; _eraseMode = false; }
        Theme.HelpTip(Loc.T("Spray color onto the model with the mouse, like an airbrush: logos, dirt, gradients, tattoos. The export paints it into the textures."));

        int count = PaintedCount;
        if (!_paintMode)
        {
            if (count > 0) ImGui.TextColored(Theme.Mod, Loc.F("{0} materials painted", count));
            return;
        }

        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(Theme.TextDim, Loc.T("Left drag: spray (hold still to build up). Shift + left drag: take paint away. Alt + left drag: turn the camera. [ and ]: brush size. Ctrl+Z: undo."));
        ImGui.PopTextWrapPos();

        ImGui.SetNextItemWidth(-1);
        ImGui.ColorEdit3("##paintcol", ref _paintColor, ImGuiColorEditFlags.DisplayHex);
        float sw = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X * 5) / 6f;
        for (int i = 0; i < PaintSwatches.Length; i++)
        {
            if (i % 6 != 0) ImGui.SameLine();
            var c = PaintSwatches[i];
            if (ImGui.ColorButton($"##psw{i}", new Vector4(c, 1), ImGuiColorEditFlags.NoTooltip, new Vector2(sw, 22))) _paintColor = c;
        }

        Theme.Row(Loc.T("Brush size"), 110); ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("##prad", ref _paintRadius, 3f, 300f, "%.0f px");
        Theme.Row(Loc.T("Flow"), 110); ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("##pflow", ref _paintFlow, 0.02f, 1f, "%.2f");
        Theme.HelpTip(Loc.T("How fast the color builds up while spraying. Low: soft layers you build up slowly."));
        Theme.Row(Loc.T("Opacity"), 110); ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("##popa", ref _paintOpacity, 0.05f, 1f, "%.2f");
        Theme.HelpTip(Loc.T("The most the paint covers what is under it, however long you spray. Below 1 the original texture shows through."));
        Theme.Row(Loc.T("Hardness"), 110); ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("##phard", ref _paintHardness, 0f, 1f, "%.2f");
        Theme.HelpTip(Loc.T("0: a soft, misty edge like a spray can. 1: a hard edge like a marker."));
        Theme.Row(Loc.T("Depth"), 110); ImGui.SetNextItemWidth(-1);
        ImGui.SliderFloat("##pdep", ref _paintDepthCm, 0.5f, 40f, "%.1f cm");
        Theme.HelpTip(Loc.T("How far behind the surface under the mouse the spray still reaches. Small: only the outer layer."));
        ImGui.Checkbox(Loc.T("Clothes only (keep the skin)") + "##pclothes", ref _paintClothesOnly);
        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(Theme.TextDim, Loc.T("Locked materials (Lock button below) are not painted either."));
        ImGui.PopTextWrapPos();

        ImGui.TextColored(count > 0 ? Theme.Mod : Theme.TextDim, Loc.F("{0} materials painted", count));
        float w = ImGui.GetContentRegionAvail().X * 0.5f - 4;
        ImGui.BeginDisabled(_paintUndo.Count == 0);
        if (ImGui.Button(Loc.T("Undo") + "##pundo", new Vector2(w, 0))) UndoPaint();
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(count == 0);
        if (ImGui.Button(Loc.T("Remove all paint") + "##pclear", new Vector2(-1, 0))) ClearPaint();
        ImGui.EndDisabled();
        ImGui.Spacing();
    }

    /// <summary>The paint for the export (copies: painting may go on while it runs)</summary>
    private Dictionary<string, PaintLayer> PaintForExport() =>
        _paintLayers.Where(kv => !kv.Value.IsEmpty()).ToDictionary(kv => kv.Key, kv => kv.Value.Clone());

    /// <summary>
    /// Tests (--snapshot with SF6_PAINT_BRUSH="x,y,radiusPx,r,g,b[,hardness[,erase]]", x/y as 0..1 of the picture, color 0..1):
    /// one full-strength dab, saved like a real stroke.
    /// </summary>
    public void PaintForSnapshot(string spec, int width, int height)
    {
        var a = spec.Split(',');
        float F(int i) => float.Parse(a[i], System.Globalization.CultureInfo.InvariantCulture);
        _paintMode = true;
        var screen = new Vector2(width, height);
        _lastViewProj = Camera.View * Camera.Projection(width / (float)height);
        _paintRadius = F(2);
        _paintColor = new Vector3(F(3), F(4), F(5));
        if (a.Length > 6) _paintHardness = F(6);
        _paintCurrent = [];
        PaintDab(new Vector2(F(0), F(1)) * screen, screen, a.Length > 7, 1f);
        foreach (var key in _paintCurrent.Keys) Console.WriteLine($"paint: {key}");
        EndPaintStroke();
    }
}
