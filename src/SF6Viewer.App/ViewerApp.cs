using System.Diagnostics;
using System.Numerics;
using ImGuiNET;
using SF6Viewer.App.Rendering;
using SF6Viewer.App.Ui;
using SF6Viewer.Formats.Pak;
using SF6Viewer.Formats.Rsz;
using SF6Viewer.Formats.Tex;
using SF6Viewer.Formats.Vfs;
using Silk.NET.OpenGL;

namespace SF6Viewer.App;

/// <summary>
/// App state and UI. Reload() follows the hot-reload contract: camera, selection, and part visibility all stay
/// in this object; only resources read from disk are rebuilt (and unchanged textures are not even re-read).
/// </summary>
public sealed partial class ViewerApp : IDisposable
{

    private readonly GL _gl;
    public OrbitCamera Camera { get; } = new();
    private readonly GridRenderer _grid;
    private readonly ModelRenderer _model;
    private readonly ViewerSettings _settings = ViewerSettings.Load();

    private GameFileSystem? _vfs;
    private string _status = Loc.T("Choose the game folder");
    private Task<string?>? _folderPick;

    // Model source and loading state
    private enum Source { None, Costume, Manual }
    private Source _source;
    private SortedDictionary<int, List<int>> _catalog = new();
    private Task<CpuModel>? _loading;
    private bool _reloadQueued, _frameOnLoad;
    private readonly Stopwatch _loadTimer = new();
    private List<string> _warnings = [];
    private List<string> _errors = [];
    private readonly MaterialEditStore _edits;
    private string? _activeModId;       // content fingerprint of the active mod on this costume (null = vanilla)
    private Vector3 _boundsMin, _boundsMax;
    private readonly PostProcess _post;
    private string _manualMeshInput;
    private List<int> _colors = [];   // color presets available for the current costume
    private readonly AnimationController _anim = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastFrameTime;

    // Crash guard: what the last run was loading when it died (see CrashGuard), and frames left before this load counts as fine
    private string[]? _previousCrash;
    private int _guardFrames;
    private bool _physicsBroken;   // the physics of this model threw; stays off until the next load

    // Texture test
    private string _texPathInput;
    private uint _texHandle;
    private TexFile? _tex;
    private FileLocation? _texLocation;

    public bool IsLoading => _loading is not null || FusionBusy;
    public string Status => _status;

    // ------------------------------------------------------------------ desktop pet
    /// <summary>Desktop pet mode: transparent background, no grid, motion driven by <see cref="Pet"/>.</summary>
    public bool PetMode { get; }
    public DesktopPet.PetAnimator? Pet { get; set; }
    public GameFileSystem? Vfs => _vfs;
    public int Character => _settings.LastCharacter;
    public ViewerSettings Settings => _settings;
    public bool HasModel => _model.Parts.Count > 0 && _loading is null;
    public (Vector3 min, Vector3 max) Bounds => (_boundsMin, _boundsMax);
    public bool Physics { get => _settings.Physics; set => _settings.Physics = value; }
    /// <summary>Model coverage (0..1) around a framebuffer pixel of the last frame (y up). Used for click-through.</summary>
    public float CoverageAt(int x, int y, int radius) => _post.CoverageAt(x, y, radius);
    public IReadOnlyList<string> Warnings => _warnings;
    public void Update() => PollLoading();
    public void SelectCostume(int character, int costume, int color = 1)
    {
        _settings.LastColor = color;
        LoadCostume(character, costume, frame: true);
    }

    /// <summary>Camera setup for --snapshot: whole body or a head close-up, rotated by yaw.</summary>
    public void FrameForSnapshot(float yawDegrees, string mode)
    {
        FrameModel(_boundsMin, _boundsMax);
        float cx = (_boundsMin.X + _boundsMax.X) * 0.5f, cz = (_boundsMin.Z + _boundsMax.Z) * 0.5f;
        if (mode == "head") { Camera.Target = new Vector3(cx, _boundsMax.Y - 0.13f, cz); Camera.Distance = 0.55f; }
        if (mode == "face" && _model.Skeleton is { } sk)
        {
            int hi = -1;
            string focus = Environment.GetEnvironmentVariable("SF6_FACE_BONE") ?? "C_Head";   // tests: frame another bone
            for (int i = 0; i < sk.Names.Count; i++) if (sk.Names[i] == focus) { hi = i; break; }
            if (hi >= 0 && hi < sk.World.Length) { Camera.Target = sk.World[hi].Translation + new Vector3(0, float.TryParse(Environment.GetEnvironmentVariable("SF6_FACE_DY"), System.Globalization.CultureInfo.InvariantCulture, out float dy) ? dy : 0.07f, 0); Camera.Distance = float.TryParse(Environment.GetEnvironmentVariable("SF6_FACE_DIST"), System.Globalization.CultureInfo.InvariantCulture, out float fd) ? fd : 0.45f; Camera.Pitch = float.TryParse(Environment.GetEnvironmentVariable("SF6_FACE_PITCH"), System.Globalization.CultureInfo.InvariantCulture, out float fp) ? fp : 0.05f; }
        }
        if (mode == "legs") { Camera.Target = new Vector3(cx, _boundsMin.Y + 0.5f, cz); Camera.Distance = 1.0f; }
        if (mode == "torso") { Camera.Target = new Vector3(cx, _boundsMax.Y - 0.45f, cz); Camera.Distance = 1.1f; }
        Camera.Yaw = yawDegrees * MathF.PI / 180f;
    }

    /// <summary>For --snapshot: pose the model with a clip (motion list label substring, clip index, frame).</summary>
    public void SetAnimationForSnapshot(string motlistLabel, int clip, float frame)
    {
        if (_vfs is not null) _anim.SelectForSnapshot(_vfs, int.TryParse(Environment.GetEnvironmentVariable("SF6_ANIM_CHAR"), out int ac) ? ac : _settings.LastCharacter, motlistLabel, clip, frame);
    }

    /// <summary>For --snapshot: play the animation (and physics) for a number of 60 fps frames before capturing.</summary>
    public void WarmUpForSnapshot(int frames)
    {
        _anim.Playing = true;
        for (int i = 0; i < frames; i++)
        {
            _anim.Update(1f / 60f, _model.Skeleton);
            if (_settings.Physics) _model.Skeleton.Simulate(1f / 60f, _settings.PhysicsAmount, _settings.PhysicsGravityScale);
        }
        _anim.Playing = false;
    }

    /// <summary>Set by Program.cs; reads the system clipboard.</summary>
    public Func<string?> GetClipboard { get; set; } = () => null;

    /// <param name="initial">Character, costume and color to open instead of the last one used</param>
    public ViewerApp(GL gl, (int character, int costume, int color)? initial = null, bool petMode = false, bool editorMode = false)
    {
        _gl = gl;
        PetMode = petMode;
        EditorMode = editorMode;
        if (petMode || editorMode) _settings.ReadOnly = true;   // the main viewer owns viewer_settings.json
        _edits = MaterialEditStore.Load(readOnly: petMode);   // the pet shows the recolors too
        if (initial is { } sel) (_settings.LastCharacter, _settings.LastCostume, _settings.LastColor) = sel;
        _grid = new GridRenderer(gl);
        _model = new ModelRenderer(gl);
        _post = new PostProcess(gl);
        _texPathInput = _settings.LastTexPath;
        _manualMeshInput = _settings.LastManualMesh;
        if (!GameLocator.IsGameRoot(_settings.GameRoot) && GameLocator.FindSf6() is { } found)
            _settings.GameRoot = found;   // first launch or wrong path: find the game automatically through Steam
        _previousCrash = CrashGuard.TakePreviousCrash();
        if (GameLocator.IsGameRoot(_settings.GameRoot)) OpenGame();
    }

    // ------------------------------------------------------------------ game folder

    private void OpenGame()
    {
        var root = GameLocator.Normalize(_settings.GameRoot);
        if (root is null)
        {
            _status = Loc.F("No SF6 game files (re_chunk_000.pak) in this folder:\n{0}", _settings.GameRoot);
            return;
        }
        if (_loading is not null) { _status = Loc.T("Still loading. Try again in a moment"); return; }

        _settings.GameRoot = root;
        RealMode.RealModeHost.CleanLeftovers(root);
        _vfs?.Dispose();
        _model.Clear();
        _source = Source.None;
        try
        {
            var keys = PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json"));
            _vfs = GameFileSystem.Open(_settings.GameRoot, keys);
            _vfs.ModFileRead = CrashGuard.NoteModFile;
            if (Environment.GetEnvironmentVariable("SF6_OVERLAY") is { } ovl) _vfs.SetOverlay(ovl.Split(';'));   // tests: an exported mod, as if installed
            if (EditorMode && Environment.GetEnvironmentVariable("SF6_IMPORT") is { } imp) { _catalog = CostumeScanner.Scan(_vfs); Import(imp); return; }   // tests
            _catalog = CostumeScanner.Scan(_vfs);
            _status = Loc.F("Loaded {0} paks, found {1} characters", _vfs.Paks.Count, _catalog.Count);
            _settings.Save();
            UpdateFingerprint();

            // The last run died showing the last costume: don't open it again by itself (the notice offers it)
            if (_previousCrash is not null) _status = Loc.T("The viewer closed unexpectedly last time. See the notice.");
            else if (_catalog.TryGetValue(_settings.LastCharacter, out var costumes))
                LoadCostume(_settings.LastCharacter, costumes.Contains(_settings.LastCostume) ? _settings.LastCostume : costumes[0], frame: true);
        }
        catch (Exception ex) { _vfs = null; _status = Loc.F("Failed to open: {0}", ex.Message); }
    }

    // ------------------------------------------------------------------ loading

    private void LoadCostume(int character, int costume, bool frame, string? carryEditsFrom = null)
    {
        if (_vfs is null) return;
        if (_fusionForKey >= 0 && _fusionForKey != character * 1000 + costume) ClearFusion(reload: false);
        var vfs = ActiveVfs!;
        _settings.LastCharacter = character;
        _settings.LastCostume = costume;
        _source = Source.Costume;
        _colors = CostumeColorPreset.Available(vfs, character, costume);
        _anim.SetCharacter(_vfs, character);
        // Keep the current color number; if this costume doesn't have it, use Color 1 (or the first one)
        if (_settings.LastColor >= 0 && !_colors.Contains(_settings.LastColor))
            _settings.LastColor = _colors.Contains(1) ? 1 : _colors.Count > 0 ? _colors[0] : -1;
        var preset = _settings.LastColor >= 0 ? CostumeColorPreset.PresetPath(character, costume, _settings.LastColor) : null;
        var parts = CostumeScanner.Resolve(vfs, character, costume);
        _activeModId = MaterialEditStore.ModFingerprint(vfs, parts);
        if (carryEditsFrom is not null) CarryEdits(carryEditsFrom);
        _model.Edits = _edits.For(MaterialEditStore.CostumeKey(character, costume, _activeModId));
        StartLoad(parts, frame, preset);
    }

    /// <summary>After the costume's files changed under it (a fusion rebuild): its edits, kept under the old fingerprint,
    /// are copied to the new one when that has none yet</summary>
    private void CarryEdits(string? oldModId)
    {
        var (ch, co) = (_settings.LastCharacter, _settings.LastCostume);
        if (oldModId == _activeModId) return;
        // Erased triangles and paint: the newest build's, found again on the new meshes (per material)
        _erase.Carry(MaterialEditStore.CostumeKey(ch, co, oldModId), MaterialEditStore.CostumeKey(ch, co, _activeModId));
        _paintStore.Carry(MaterialEditStore.CostumeKey(ch, co, oldModId), MaterialEditStore.CostumeKey(ch, co, _activeModId));
        if (!_edits.HasEdits(ch, co, oldModId) || _edits.HasEdits(ch, co, _activeModId)) return;
        _edits.CopyCostumeEdits(ch, co, oldModId, _activeModId);
        _edits.MarkChanged();
    }

    private void LoadManual(string input, bool frame)
    {
        if (_vfs is null) return;
        var vpath = ToVirtualPath(input);
        var loc = _vfs.Locate(vpath);
        if (loc is null) { _status = Loc.F("File not found: {0}", vpath); return; }
        _settings.LastManualMesh = _manualMeshInput = vpath;
        _source = Source.Manual;
        _activeModId = null;
        _model.Edits = null;
        StartLoad([new CostumePart(Path.GetFileName(vpath), vpath, loc)], frame);
    }

    private void StartLoad(List<CostumePart> parts, bool frame, string? presetPath = null)
    {
        if (_vfs is null) return;
        if (_loading is not null) { _reloadQueued = true; return; }
        if (parts.Count == 0) { _status = Loc.T("No model files for this costume"); return; }

        var vfs = ActiveVfs;
        if (vfs is null) return;
        var gpuKeys = _model.TextureKeys.ToHashSet();
        _frameOnLoad = frame;
        _loadTimer.Restart();
        CrashGuard.BeginLoad(_source == Source.Costume
            ? $"{Loc.FighterEnglish(_settings.LastCharacter)} (esf{_settings.LastCharacter:000}) costume {_settings.LastCostume:000} color {_settings.LastColor}"
            : parts[0].MeshPath);
        _guardFrames = 0;
        var presetColors = presetPath is not null && _source == Source.Costume
            ? _edits.PresetColors(_settings.LastCharacter, _settings.LastCostume, _settings.LastColor, _activeModId) : null;
        _loading = Task.Run(() => ModelLoader.Load(vfs, parts, gpuKeys, presetPath, presetColors: presetColors));
        _settings.Save();
    }

    /// <summary>Called once per frame: when the background load finishes, upload the result to the GPU.</summary>
    private void PollLoading()
    {
        if (_loading is not { IsCompleted: true } task) return;
        _loading = null;

        if (task.IsCompletedSuccessfully)
        {
            var m = task.Result;
            // tests: SF6_GUARD_TEST=hard dies like a native crash, =throw like an unhandled exception, =apply fails the upload
            switch (Environment.GetEnvironmentVariable("SF6_GUARD_TEST"))
            {
                case "hard": Environment.FailFast("guard test");  break;
                case "throw": throw new InvalidOperationException("guard test");
            }
            try { if (Environment.GetEnvironmentVariable("SF6_GUARD_TEST") == "apply") throw new InvalidDataException("guard test"); _model.Apply(m, _settings.MaxTextureSize); ApplyStoredErase(); ApplyStoredPaint(); ApplyStoredBodyShape(); }
            catch (Exception ex)
            {
                // A broken mod file got past the loader: show nothing rather than crash
                _model.Clear();
                _status = LoadFailedText(ex);
                CrashGuard.EndLoad();
                if (_reloadQueued) { _reloadQueued = false; Reload(); }
                return;
            }
            _physicsBroken = false;
            _guardFrames = 120;   // the first two seconds on screen still count as loading
            _warnings = m.Warnings;
            _errors = m.Errors;
            if (m.Parts.Count > 0) (_boundsMin, _boundsMax) = (m.BoundsMin, m.BoundsMax);
            if (_frameOnLoad && m.Parts.Count > 0) FrameModel(m.BoundsMin, m.BoundsMax);
            int tris = _model.Parts.Sum(p => p.Triangles);
            _status = Loc.F("Loaded {0} parts, {1} triangles ({2}s)", m.Parts.Count, tris.ToString("N0"), _loadTimer.Elapsed.TotalSeconds.ToString("F1"))
                      + (m.Warnings.Count > 0 ? Loc.F(", {0} warnings", m.Warnings.Count) : "");
            DebugConsole.Log($"Loaded esf{_settings.LastCharacter:000}/{_settings.LastCostume:000} col={_settings.LastColor}: {m.Parts.Count} parts, {tris:N0} tris, {m.Errors.Count} errors, {m.Warnings.Count} warnings, mod {_activeModId ?? "-"}, {_model.Edits?.Count ?? 0} edits");
        }
        else
        {
            _status = LoadFailedText(task.Exception?.GetBaseException());
            DebugConsole.Log(_status);
            CrashGuard.EndLoad();
        }

        if (_reloadQueued) { _reloadQueued = false; Reload(); }
    }

    /// <summary>"Load failed" plus the mod files the costume read, which hold the likely culprit.</summary>
    private static string LoadFailedText(Exception? ex)
    {
        var text = Loc.F("Load failed: {0}", ex?.Message ?? "");
        var mods = CrashGuard.ModFiles;
        if (mods.Count > 0) text += "\n" + Loc.T("Mod files in this costume:") + "\n" + string.Join("\n", mods.Take(6))
                                    + (mods.Count > 6 ? "\n" + Loc.F("...and {0} more", mods.Count - 6) : "");
        return text;
    }

    /// <summary>F5 / Reload button. Keeps the camera, selection, and part visibility; only changed files are re-read.</summary>
    public void Reload()
    {
        if (Exporting) return;   // the export is reading the game files
        if (_vfs is null) { OpenGame(); return; }
        if (_loading is not null) { _reloadQueued = true; return; }

        bool paksChanged = _vfs.RefreshPaks();
        if (paksChanged) UpdateFingerprint();
        _catalog = CostumeScanner.Scan(_vfs);
        if (_tex is not null && !string.IsNullOrWhiteSpace(_texPathInput)) LoadTexture(_texPathInput);

        switch (_source)
        {
            case Source.Costume: LoadCostume(_settings.LastCharacter, _settings.LastCostume, frame: false); _anim.Reload(_vfs); break;
            case Source.Manual: LoadManual(_manualMeshInput, frame: false); break;
        }
        _status = $"{Loc.T("Reloading...")} {DateTime.Now:HH:mm:ss}" + (paksChanged ? " (pak list changed)" : "");
    }

    private void FrameModel(Vector3 min, Vector3 max)
    {
        var center = (min + max) * 0.5f;
        float radius = MathF.Max(0.05f, (max - min).Length() * 0.5f);
        Camera.Target = center;
        Camera.Yaw = 0f;
        Camera.Pitch = 0.08f;
        Camera.Distance = radius / MathF.Sin(Camera.FovY * 0.5f) * 0.9f;
    }

    private string ToVirtualPath(string input)
    {
        var p = input.Trim().Trim('"');
        if (_vfs is not null && Path.IsPathRooted(p))
        {
            var full = Path.GetFullPath(p);
            if (full.StartsWith(_vfs.GameRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return Path.GetRelativePath(_vfs.GameRoot, full).Replace(Path.DirectorySeparatorChar, '/');
        }
        return p.Replace('\\', '/');
    }

    // ------------------------------------------------------------------ rendering

    public void RenderScene(int fbWidth, int fbHeight)
    {
        PollLoading();

        // The caller's framebuffer (window or --snapshot target) receives the final image
        _gl.GetInteger(GetPName.DrawFramebufferBinding, out int outFbo);
        double now = _clock.Elapsed.TotalSeconds;
        float dt = (float)Math.Min(now - _lastFrameTime, 0.1);
        _lastFrameTime = now;
        _edits.SaveIfChanged();
        TakeExportScreenshot();
        // Strict mode: no model when files have problems that commonly make the game show none
        _model.Suppressed = _settings.StrictMode && !PetMode && _errors.Count > 0 && _loading is null;
        // T-pose while editing (ticked in the Edit tab); erase mode holds the pose still, so the brush hits what's under it
        bool editTPose = _settings.EditTPose && _editTabOpen && Pet is null;
        if (editTPose) _model.Skeleton.SetBindPose();
        else if (BrushMode && Pet is null) { }
        else if (Pet is not null) Pet.Update(dt, _model.Skeleton);
        else _anim.Update(dt, _model.Skeleton);
        if (_settings.Physics && !_physicsBroken && !(BrushMode && Pet is null) && !editTPose)
        {
            try { _model.Skeleton.Simulate(dt, _settings.PhysicsAmount, _settings.PhysicsGravityScale); }
            catch (Exception ex)
            {
                _physicsBroken = true;   // likely a broken chain file in a mod; the model stays, without physics
                try { _model.Skeleton.ResetPhysics(); } catch (Exception) { }
                _status = Loc.F("Physics stopped: {0}", ex.Message);
            }
        }
        else _model.Skeleton.ResetPhysics();
        if (_guardFrames > 0 && --_guardFrames == 0) CrashGuard.EndLoad();

        float aspect = fbHeight > 0 ? fbWidth / (float)fbHeight : 1f;
        var proj = Camera.Projection(aspect);
        var vp = Camera.View * proj;
        _lastViewProj = vp;
        float ly = _settings.LightYaw, lp = _settings.LightPitch;
        if (PetMode && _settings.PetLightRelYaw is float rel) ly = Camera.Yaw + rel;   // the light keeps the angle it had to the viewer's camera
        var lightDir = Vector3.Normalize(new Vector3(MathF.Cos(lp) * MathF.Sin(ly), MathF.Sin(lp), MathF.Cos(lp) * MathF.Cos(ly)));
        var bg = new Vector3(0.11f, 0.12f, 0.14f);
        if (RealCovers && outFbo == 0)
        {
            // The game's picture is over the view: leave the graphics card to it
            _gl.ClearColor(bg.X, bg.Y, bg.Z, 1);
            _gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
            return;
        }
        bool post = (_settings.PostEffects || PetMode) && fbWidth > 0 && fbHeight > 0;

        Matrix4x4? lightVP = null;
        if (_settings.Shadows && _model.Parts.Count > 0)
        {
            lightVP = LightViewProjection(lightDir);
            _model.RenderShadowMap(lightVP.Value, 2048, (uint)outFbo, fbWidth, fbHeight);
        }

        if (post) _post.Begin(fbWidth, fbHeight, new Vector3(MathF.Pow(bg.X, 2.2f), MathF.Pow(bg.Y, 2.2f), MathF.Pow(bg.Z, 2.2f)), transparent: PetMode);
        else
        {
            _gl.Viewport(0, 0, (uint)fbWidth, (uint)fbHeight);
            _gl.ClearColor(bg.X, bg.Y, bg.Z, 1f);
            _gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
        }
        _gl.Enable(EnableCap.DepthTest);
        if (!PetMode) _grid.Draw(vp, linear: post);
        // Pet: every covered sample is fully opaque, so the resolved alpha is the model's coverage
        if (PetMode) _gl.Enable(EnableCap.SampleAlphaToOne);
        _model.Draw(vp, Camera.Position, lightDir, _settings.AmbientIntensity, _settings.Wireframe, _settings.NormalMaps, (ViewMode)_settings.ViewMode,
            specular: _settings.Specular, roughScale: _settings.RoughnessScale, lightViewProj: lightVP, hdr: post, skinBump: _settings.SkinBump);
        _gl.Disable(EnableCap.SampleAlphaToOne);
        if (post)
            _post.End((uint)outFbo, proj, new PostSettings(_settings.AmbientOcclusion, _settings.AoStrength, 0.12f, _settings.Bloom,
                _settings.Exposure, _settings.Tonemap, PetMode ? 0 : _settings.Vignette, bg, Transparent: PetMode));
    }

    /// <summary>Orthographic key-light camera that covers the model (with room for animation).</summary>
    private Matrix4x4 LightViewProjection(Vector3 lightDir)
    {
        var center = (_boundsMin + _boundsMax) * 0.5f;
        float radius = MathF.Max(0.5f, Vector3.Distance(_boundsMin, _boundsMax) * 0.5f * 1.25f);
        var up = MathF.Abs(lightDir.Y) > 0.98f ? Vector3.UnitZ : Vector3.UnitY;
        var view = Matrix4x4.CreateLookAt(center + lightDir * radius * 2f, center, up);
        var proj = Matrix4x4.CreateOrthographic(radius * 2f, radius * 2f, 0.05f, radius * 4f);
        return view * proj;
    }

    // ------------------------------------------------------------------ UI

    private const float PanelWidth = 400;
    private string _search = "";

    /// <summary>The left panel's width: the user's (dragged) or the default for the interface size, and never more
    /// than 80 % of the window so the 3D view keeps some room</summary>
    private float PanelW(float displayW)
    {
        float w = _settings.PanelWidth > 0 ? _settings.PanelWidth : PanelWidth * Theme.Scale;
        return Math.Clamp(w, MathF.Min(260, displayW * 0.5f), MathF.Max(260, displayW * 0.8f));
    }

    /// <summary>The panel's right edge: drag it to make the panel wider or narrower (double-click: default width)</summary>
    private void DrawPanelSplitter(float panelW)
    {
        var io = ImGui.GetIO();
        const float grab = 8;
        ImGui.SetNextWindowPos(new Vector2(panelW - grab / 2, 0), ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(grab, io.DisplaySize.Y), ImGuiCond.Always);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, new Vector2(1, 1));
        ImGui.Begin("##splitter", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoMove
                                  | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing);
        ImGui.InvisibleButton("##split", new Vector2(grab, io.DisplaySize.Y));
        bool hot = ImGui.IsItemHovered() || ImGui.IsItemActive();
        if (hot) ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEW);
        if (ImGui.IsItemActive() && io.MouseDelta.X != 0) _settings.PanelWidth = PanelW(io.DisplaySize.X) + io.MouseDelta.X;
        if (ImGui.IsItemDeactivated()) _settings.Save();
        if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) { _settings.PanelWidth = 0; _settings.Save(); }
        if (hot)
        {
            ImGui.SetTooltip(Loc.T("Drag to resize the panel (double-click: default width)"));
            ImGui.GetForegroundDrawList().AddLine(new Vector2(panelW, 0), new Vector2(panelW, io.DisplaySize.Y), ImGui.GetColorU32(Theme.Accent), 2);
        }
        ImGui.End();
        ImGui.PopStyleVar(2);
    }

    /// <summary>Look tab: the interface size (text and controls) and the panel width</summary>
    private void DrawInterfaceSize()
    {
        ImGui.SeparatorText(Loc.T("Interface"));
        float pct = Theme.Scale * 100;
        Theme.Row(Loc.T("Text size"), LabelW);
        if (ImGui.SliderFloat("##uiscale", ref pct, 75, 300, "%.0f%%")) Theme.SetScale(pct / 100);
        if (ImGui.IsItemDeactivatedAfterEdit()) { _settings.UiScale = Theme.Scale; _settings.Save(); }
        float bw = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X * 4) / 5;
        foreach (var v in new[] { 100, 125, 150, 200 })
        {
            if (Theme.Chip($"{v}%##uis{v}", _settings.UiScale > 0 && MathF.Abs(_settings.UiScale * 100 - v) < 1, new Vector2(bw, 0)))
            { Theme.SetScale(v / 100f); _settings.UiScale = Theme.Scale; _settings.Save(); }
            ImGui.SameLine();
        }
        // Automatic: Windows' display scaling (4K screens are usually at 150-200 %)
        if (Theme.Chip(Loc.T("Auto") + "##uisauto", _settings.UiScale <= 0, new Vector2(-1, 0)))
        { _settings.UiScale = 0; Theme.SetScale(Dpi.SystemScale); _settings.Save(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(Loc.F("Follows Windows' display scaling ({0:0}%)", Dpi.SystemScale * 100));
        if (MathF.Abs(Theme.Scale - Theme.BuiltScale) > 0.01f)
            ImGui.TextColored(Theme.Warn, Loc.T("Text is sharp at this size after restarting the program"));
        ImGui.TextDisabled(Loc.T("Panel width: drag the panel's right edge"));
        if (_settings.PanelWidth > 0 && ImGui.Button(Loc.T("Default panel width") + "##pwreset", new Vector2(-1, 0))) { _settings.PanelWidth = 0; _settings.Save(); }
    }

    /// <summary>--uishot: open this tab (char, motion, look, tools)</summary>
    public string? ForceTab { get; set; }
    private ImGuiTabItemFlags TabFlags(string id) => (ForceTab == id || _pendingTab == id) ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;

    /// <summary>Side panel (left, full height) with tabs, plus hints over the 3D view.</summary>
    public void DrawUi()
    {
        var io = ImGui.GetIO();
        float panelW = PanelW(io.DisplaySize.X);
        Camera.ShiftX = io.DisplaySize.X > 0 ? panelW / io.DisplaySize.X : 0;   // center the character in the free area

        ImGui.SetNextWindowPos(Vector2.Zero, ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(panelW, io.DisplaySize.Y), ImGuiCond.Always);
        ImGui.Begin("##panel", ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove
                               | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoScrollbar);

        DrawHeader();
        if (EditorMode) PollFusion();
        if (ImGui.BeginTabBar("tabs", ImGuiTabBarFlags.FittingPolicyResizeDown))
        {
            bool recolorOpen = false;
            bool fusionOpen = false;
            // A tab asked for while drawing a tab to its right (Fusion -> "Go to Export" opens Mod) is selected next frame:
            // only clear the request this frame's tabs already saw
            string? requested = _pendingTab;
            if (EditorMode)
            {
                // Mod editor window: the workflow tabs first
                if (Theme.Tab(Loc.T("Mod") + "##tmod", TabFlags("mod"))) { Scroll("x", DrawModTab); ImGui.EndTabItem(); }
                if (Theme.Tab(Loc.T("Fusion") + "##tfusion", TabFlags("fusion"))) { Scroll("f", DrawFusionTab); ImGui.EndTabItem(); fusionOpen = true; }
                if (Theme.Tab(Loc.T("Edit") + "##trecolor", TabFlags("recolor"))) { Scroll("r", DrawRecolorTab); ImGui.EndTabItem(); recolorOpen = true; }
                if (Theme.Tab(Loc.T("Character") + "##tchar", TabFlags("char"))) { Scroll("c", DrawCharacterTab); ImGui.EndTabItem(); }
                if (Theme.Tab(Loc.T("Look") + "##tlook", TabFlags("look"))) { Scroll("l", DrawLook); ImGui.EndTabItem(); }
            }
            else
            {
                if (Theme.Tab(Loc.T("Character") + "##tchar", TabFlags("char"))) { Scroll("c", DrawCharacterTab); ImGui.EndTabItem(); }
                if (Theme.Tab(Loc.T("Motion") + "##tmot", TabFlags("motion"))) { Scroll("m", () => { _anim.DrawUi(_vfs, _model.Skeleton); DrawPhysics(); }); ImGui.EndTabItem(); }
                if (Theme.Tab(Loc.T("Look") + "##tlook", TabFlags("look"))) { Scroll("l", DrawLook); ImGui.EndTabItem(); }
                if (Theme.Tab(Loc.T("Edit") + "##trecolor", TabFlags("recolor"))) { Scroll("r", DrawRecolorTab); ImGui.EndTabItem(); recolorOpen = true; }
                bool toolsOpen = Theme.Tab(Loc.T("Tools") + "##ttools", _vfs is null && ForceTab is null ? ImGuiTabItemFlags.SetSelected : TabFlags("tools"));
                _toolsTab = (ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), toolsOpen);
                if (toolsOpen) { Scroll("t", DrawTools); ImGui.EndTabItem(); }
            }
            if (!recolorOpen && !fusionOpen) _model.Highlight = null;
            if (!recolorOpen) _model.HighlightSlot = -1;
            if (!recolorOpen) _eraseMode = false;
            if (!recolorOpen && _paintMode) { EndPaintStroke(); _paintMode = false; }
            _editTabOpen = recolorOpen;
            if (_pendingTab == requested) _pendingTab = null;
            ImGui.EndTabBar();
        }
        // Launcher cards at the bottom: real mode, and in the main viewer the Mod Editor and Desktop Pet
        ImGui.SetCursorPosY(ImGui.GetWindowHeight() - ImGui.GetStyle().WindowPadding.Y - BottomCardsHeight);
        DrawRealModeCard();
        if (!EditorMode)
        {
            DrawEditorCard();
            DrawPetCard();
        }
        ImGui.End();

        DrawPanelSplitter(panelW);
        DrawViewportOverlay(panelW);
        DrawRealBar(panelW);
        UpdateErase();
        UpdatePaint(ImGui.GetIO().DeltaTime);
        if (!EditorMode) DrawRepairHint();
        if (!EditorMode) Updater.DrawPrompt(_settings);
        DrawCrashNotice();
        DrawRealModeConsent();
    }

    /// <summary>The last run died while showing a costume: name it and its mod files, and offer to open it anyway.</summary>
    private void DrawCrashNotice()
    {
        if (_previousCrash is not { } lines) return;
        var io = ImGui.GetIO();
        ImGui.SetNextWindowPos(io.DisplaySize * 0.5f, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSize(new Vector2(MathF.Min(640 * Theme.Scale, io.DisplaySize.X - 40), MathF.Min(440 * Theme.Scale, io.DisplaySize.Y - 40)), ImGuiCond.Appearing);
        bool open = true;
        if (ImGui.Begin(Loc.T("The viewer closed unexpectedly") + "##crash", ref open, ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings))
        {
            ImGui.TextWrapped(Loc.F("Last time it closed while showing {0}.", lines[0]));
            ImGui.Spacing();
            ImGui.TextWrapped(lines.Length > 1
                ? Loc.T("This costume reads these files from mods. One of them is most likely broken; disable its mod in Fluffy Mod Manager and try again:")
                : Loc.T("This costume reads no mod files, so the cause is probably not a mod."));
            float buttonsH = ImGui.GetFrameHeightWithSpacing() * 2;
            ImGui.BeginChild("##crashfiles", new Vector2(0, -buttonsH), ImGuiChildFlags.Border, ImGuiWindowFlags.HorizontalScrollbar);
            foreach (var f in lines.Skip(1)) ImGui.TextUnformatted(f);
            ImGui.EndChild();
            if (File.Exists(CrashGuard.LogPath)) ImGui.TextDisabled(Loc.F("Details: {0}", CrashGuard.LogPath));
            else ImGui.Spacing();
            if (ImGui.Button(Loc.T("Copy list") + "##crashcopy")) ImGui.SetClipboardText(string.Join("\r\n", lines));
            ImGui.SameLine();
            if (ImGui.Button(Loc.T("Open it anyway") + "##crashopen"))
            {
                _previousCrash = null;
                if (_vfs is not null && _catalog.TryGetValue(_settings.LastCharacter, out var costumes))
                    LoadCostume(_settings.LastCharacter, costumes.Contains(_settings.LastCostume) ? _settings.LastCostume : costumes[0], frame: true);
            }
            ImGui.SameLine();
            if (ImGui.Button(Loc.T("OK") + "##crashok")) open = false;
        }
        ImGui.End();
        if (!open) _previousCrash = null;
    }

    private float BottomCardsHeight => RealModeCardHeight + (EditorMode ? 0 : PetCardHeight + EditorCardHeight + ImGui.GetStyle().ItemSpacing.Y * 2);
    private static float EditorCardHeight => 46 * Theme.Scale;
    private static float PetCardHeight => 80 * Theme.Scale;

    private void DrawEditorCard()
    {
        var pos = ImGui.GetCursorScreenPos();
        var size = new Vector2(ImGui.GetContentRegionAvail().X, EditorCardHeight);
        bool enabled = _vfs is not null && _loading is null;
        bool clicked = ImGui.InvisibleButton("##editorcard", size) && enabled;
        bool hover = ImGui.IsItemHovered() && enabled, active = ImGui.IsItemActive() && enabled;
        if (hover) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        Theme.HelpTip(Loc.T("A separate window: import mods, fuse outfits, edit colors/opacity, and export as a Fluffy Mod Manager mod"));

        var dl = ImGui.GetWindowDrawList();
        var baseCol = new Vector4(0.18f, 0.42f, 0.72f, 1f);
        var hoverCol = new Vector4(0.24f, 0.50f, 0.82f, 1f);
        var bg = !enabled ? new Vector4(0.2f, 0.21f, 0.24f, 1f) : active ? baseCol * new Vector4(0.85f, 0.85f, 0.85f, 1f)
                 : hover ? hoverCol : baseCol;
        dl.AddRectFilled(pos, pos + size, ImGui.GetColorU32(bg), 10);
        dl.AddRectFilled(pos, pos + new Vector2(size.X, size.Y * 0.5f), ImGui.GetColorU32(new Vector4(1, 1, 1, 0.06f)), 10, ImDrawFlags.RoundCornersTop);

        var text = new Vector4(1, 1, 1, enabled ? 1f : 0.45f);
        ImGui.PushFont(Theme.Title);
        var title = Loc.T("Mod Editor");
        var tSize = ImGui.CalcTextSize(title);
        dl.AddText(pos + new Vector2(18 * Theme.Scale, (size.Y - tSize.Y) * 0.5f), ImGui.GetColorU32(text), title);
        ImGui.PopFont();

        var sub = Loc.T("Import / Fusion / Export");
        var sSize = ImGui.CalcTextSize(sub);
        dl.AddText(pos + new Vector2(size.X - sSize.X - 16 * Theme.Scale, (size.Y - sSize.Y) * 0.5f), ImGui.GetColorU32(text with { W = text.W * 0.85f }), sub);

        if (clicked) LaunchEditor();
    }

    private void DrawPetCard()
    {
        var pos = ImGui.GetCursorScreenPos();
        var size = new Vector2(ImGui.GetContentRegionAvail().X, PetCardHeight);
        bool enabled = _vfs is not null && _model.Parts.Count > 0 && _loading is null;
        bool clicked = ImGui.InvisibleButton("##petcard", size) && enabled;
        bool hover = ImGui.IsItemHovered() && enabled, active = ImGui.IsItemActive() && enabled;
        if (hover) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        Theme.HelpTip(Loc.T("Put this character on the desktop (transparent, always on top).\nDrag to move, click to attack, double-click to taunt,\nwheel to resize, right-click for the menu."));

        var dl = ImGui.GetWindowDrawList();
        var bg = !enabled ? new Vector4(0.2f, 0.21f, 0.24f, 1f) : active ? Theme.Pet * new Vector4(0.85f, 0.85f, 0.85f, 1f)
                 : hover ? Theme.PetHover : Theme.Pet;
        dl.AddRectFilled(pos, pos + size, ImGui.GetColorU32(bg), 12);
        // Soft highlight on the upper half
        dl.AddRectFilled(pos, pos + new Vector2(size.X, size.Y * 0.5f), ImGui.GetColorU32(new Vector4(1, 1, 1, 0.07f)), 12, ImDrawFlags.RoundCornersTop);

        var text = new Vector4(1, 1, 1, enabled ? 1f : 0.45f);
        ImGui.PushFont(Theme.Title);
        // Title and line under it, sized from the text (so they keep apart at any interface size)
        float k = Theme.Scale;
        var titleSize = ImGui.CalcTextSize(Loc.T("Desktop pet"));
        string sub = Loc.F("Put {0} on your desktop", Loc.Fighter(_settings.LastCharacter));
        ImGui.PopFont();
        var subSize = ImGui.CalcTextSize(sub);
        float top = (size.Y - titleSize.Y - subSize.Y - 4 * k) * 0.5f;
        ImGui.PushFont(Theme.Title);
        dl.AddText(pos + new Vector2(20 * k, top), ImGui.GetColorU32(text), Loc.T("Desktop pet"));
        ImGui.PopFont();
        dl.AddText(pos + new Vector2(20 * k, top + titleSize.Y + 4 * k), ImGui.GetColorU32(text with { W = text.W * 0.8f }), sub);

        // Play badge on the right
        var c = pos + new Vector2(size.X - 42 * k, size.Y / 2);
        dl.AddCircleFilled(c, 24 * k, ImGui.GetColorU32(new Vector4(1, 1, 1, enabled ? 0.95f : 0.3f)), 32);
        dl.AddTriangleFilled(c + new Vector2(-7, -11) * k, c + new Vector2(-7, 11) * k, c + new Vector2(12, 0) * k, ImGui.GetColorU32(bg));

        if (clicked) LaunchPet();
    }

    private void Scroll(string id, Action body)
    {
        float reserve = -(BottomCardsHeight + ImGui.GetStyle().ItemSpacing.Y);
        ImGui.BeginChild("scroll" + id, new Vector2(0, reserve), ImGuiChildFlags.None, ImGuiWindowFlags.None);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0.12f, 0.125f, 0.145f, 1f));
        body();
        ImGui.PopStyleColor();
        ImGui.Dummy(new Vector2(0, 8));
        ImGui.EndChild();
    }

    private void DrawHeader()
    {
        ImGui.PushFont(Theme.Title);
        ImGui.TextColored(Theme.Accent, "SF6");
        ImGui.SameLine();
        ImGui.TextUnformatted(Loc.T("SF6 Mod & Costume Viewer").Replace("SF6 ", ""));
        ImGui.PopFont();

        // Language (top right)
        string[] langs = ["auto", "zh", "en"];
        string[] langNames = [Loc.T("Auto"), "中文", "English"];
        int li = Math.Max(0, Array.IndexOf(langs, _settings.Language));
        float comboW = 108 * Theme.Scale;
        ImGui.SameLine(ImGui.GetContentRegionMax().X - comboW);
        ImGui.SetNextItemWidth(comboW);
        if (ImGui.BeginCombo("##lang", langNames[li]))
        {
            for (int i = 0; i < langs.Length; i++)
                if (ImGui.Selectable(langNames[i], i == li)) { _settings.Language = langs[i]; Loc.Set(langs[i]); _settings.Save(); }
            ImGui.EndCombo();
        }
        Theme.HelpTip(Loc.T("Language"));

        if (Theme.PrimaryButton((_loading is null ? Loc.T("Reload") + "  (F5)" : Loc.T("Loading...")) + "##reload", new Vector2(-1, 38))) Reload();
        Theme.HelpTip(Loc.T("Re-read changed files (F5). Use it after installing or changing a mod."));

        ImGui.PushStyleColor(ImGuiCol.Text, Theme.TextDim);
        ImGui.TextWrapped(_loading is null ? _status : $"{Loc.T("Loading...")} {_loadTimer.Elapsed.TotalSeconds:F1}s");
        ImGui.PopStyleColor();
        ImGui.Spacing();
    }

    private void DrawViewportOverlay(float panelW)
    {
        var io = ImGui.GetIO();
        var dl = ImGui.GetBackgroundDrawList();
        float freeW = io.DisplaySize.X - panelW;
        if (freeW < 100) return;

        // Character name and costume, top of the view
        if (_source == Source.Costume && _vfs is not null)
        {
            ImGui.PushFont(Theme.Title);
            string title = Loc.Fighter(_settings.LastCharacter);
            string sub = $"{Loc.T("Costume")} {_settings.LastCostume}" + (_settings.LastColor >= 0 ? $"  ·  {Loc.T("Color")} {_settings.LastColor}" : "");
            var ts = ImGui.CalcTextSize(title);
            dl.AddText(new Vector2(panelW + 24, 18), ImGui.GetColorU32(new Vector4(1, 1, 1, 0.92f)), title);
            ImGui.PopFont();
            dl.AddText(new Vector2(panelW + 24, 18 + ts.Y + 2), ImGui.GetColorU32(Theme.TextDim), sub);
        }
        if (_loading is not null)
        {
            string t = Loc.T("Loading...");
            var sz = ImGui.CalcTextSize(t);
            var c = new Vector2(panelW + freeW / 2, io.DisplaySize.Y / 2);
            dl.AddRectFilled(c - sz / 2 - new Vector2(18, 10), c + sz / 2 + new Vector2(18, 10), ImGui.GetColorU32(new Vector4(0, 0, 0, 0.55f)), 8);
            dl.AddText(c - sz / 2, ImGui.GetColorU32(Theme.Accent), t);
        }

        // Strict mode: say why there is no model
        if (_model.Suppressed)
        {
            var lines = new List<string> { Loc.F("Strict mode: the model is hidden. {0} problems would likely stop the game from showing it:", _errors.Count) };
            lines.AddRange(_errors.Take(8).Select(e => "• " + e));
            if (_errors.Count > 8) lines.Add(Loc.F("...and {0} more (Character tab, Warnings)", _errors.Count - 8));
            float wrap = MathF.Min(freeW - 80, 720);
            var c = new Vector2(panelW + freeW / 2, io.DisplaySize.Y / 2);
            float h = lines.Sum(l => ImGui.CalcTextSize(l, wrap).Y + 4);
            var tl = new Vector2(c.X - wrap / 2, c.Y - h / 2);
            dl.AddRectFilled(tl - new Vector2(18, 14), tl + new Vector2(wrap, h) + new Vector2(18, 14), ImGui.GetColorU32(new Vector4(0.25f, 0.04f, 0.04f, 0.85f)), 8);
            float y = tl.Y;
            for (int i = 0; i < lines.Count; i++)
            {
                dl.AddText(ImGui.GetFont(), ImGui.GetFontSize(), new Vector2(tl.X, y), ImGui.GetColorU32(i == 0 ? ErrorColor : new Vector4(1, 0.85f, 0.85f, 1)), lines[i], wrap);
                y += ImGui.CalcTextSize(lines[i], wrap).Y + 4;
            }
        }

        // Mouse hints, bottom of the view
        string hint = _eraseMode
            ? Loc.T("Left drag: erase    Shift: put back    Alt + left drag: orbit    Right drag: pan    Ctrl+Z: undo")
            : _paintMode ? Loc.T("Left drag: spray    Shift: take paint away    Alt + left drag: orbit    Right drag: pan    Ctrl+Z: undo")
            : Loc.T("Left drag: orbit    Right drag: pan    Wheel: zoom    F5: reload");
        var hs = ImGui.CalcTextSize(hint);
        var p = new Vector2(panelW + (freeW - hs.X) / 2, io.DisplaySize.Y - hs.Y - 16);
        dl.AddRectFilled(p - new Vector2(14, 7), p + hs + new Vector2(14, 7), ImGui.GetColorU32(new Vector4(0, 0, 0, 0.4f)), 8);
        dl.AddText(p, ImGui.GetColorU32(new Vector4(1, 1, 1, 0.7f)), hint);
    }

    // ---------------------------------------------------------- Character tab

    private void DrawCharacterTab()
    {
        if (_vfs is null) { ImGui.TextDisabled(Loc.T("Open the game folder first (Tools tab)")); return; }
        int ch = _settings.LastCharacter, cos = _settings.LastCostume;

        // Fighter grid with search
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##search", Loc.T("Search fighters..."), ref _search, 64);
        var fighters = _catalog.Keys.Where(id => _search.Length == 0
            || Loc.Fighter(id).Contains(_search, StringComparison.OrdinalIgnoreCase)
            || Loc.FighterEnglish(id).Contains(_search, StringComparison.OrdinalIgnoreCase)
            || id.ToString().Contains(_search)).ToList();
        float gridH = (fighters.Count + 2) / 3 * 40 + 8;
        ImGui.BeginChild("fighters", new Vector2(-1, MathF.Max(gridH, 60)), ImGuiChildFlags.None, ImGuiWindowFlags.NoScrollbar);
        ImGui.SetCursorPos(new Vector2(6, 6));
        ImGui.BeginGroup();
        float cellW = (ImGui.GetContentRegionAvail().X - 6 - 2 * ImGui.GetStyle().ItemSpacing.X) / 3;
        var flow = new Theme.Flow(cellW);
        foreach (var id in fighters)
        {
            flow.Next();
            if (Theme.Chip($"{Loc.Fighter(id)}##f{id}", id == ch, new Vector2(cellW, 32)) && id != ch)
                LoadCostume(id, _catalog[id].Contains(1) ? 1 : _catalog[id][0], frame: true);
            Theme.HelpTip($"{Loc.FighterEnglish(id)}  ·  esf{id:000}  ·  {Loc.F("{0} costumes", _catalog[id].Count)}");
        }
        ImGui.EndGroup();
        ImGui.EndChild();

        // Costumes
        ImGui.SeparatorText(Loc.T("Costume"));
        if (_catalog.TryGetValue(ch, out var list))
        {
            var cf = new Theme.Flow(52);
            foreach (var c in list)
            {
                cf.Next();
                if (Theme.Chip($"{c}##cos{c}", c == cos, new Vector2(52, 32)) && c != cos)
                    LoadCostume(ch, c, frame: false);   // keep the camera when switching costumes, for easy comparison
                Theme.HelpTip($"{Loc.T("Costume")} {c:000}");
            }
        }

        // Colors (the in-game color presets, from cmd_NNN.user.2)
        ImGui.SeparatorText(Loc.T("Color"));
        if (_colors.Count == 0) ImGui.TextDisabled(Loc.T("This costume has no color presets"));
        else
        {
            int col = _settings.LastColor;
            var kf = new Theme.Flow(44);
            foreach (var c in _colors)
            {
                kf.Next();
                if (Theme.Chip($"{c}##col{c}", c == col, new Vector2(44, 32)) && c != col) { _settings.LastColor = c; LoadCostume(ch, cos, frame: false); }
            }
            kf.Next();
            if (Theme.Chip(Loc.T("Off") + "##coloff", col < 0, new Vector2(44, 32)) && col >= 0) { _settings.LastColor = -1; LoadCostume(ch, cos, frame: false); }
            Theme.HelpTip(Loc.T("No color (gray)"));
        }

        // Parts
        ImGui.Spacing();
        if (_model.Parts.Count > 0 && ImGui.CollapsingHeader(Loc.T("Parts") + "##parts"))
            DrawPartsTable();

        bool strict = _settings.StrictMode;
        if (ImGui.Checkbox(Loc.T("Strict mode") + "##strict", ref strict)) { _settings.StrictMode = strict; _settings.Save(); }
        Theme.HelpTip(Loc.T("Like the game: when a file is broken or missing (red in Warnings), show no model at all and list why,\ninstead of working around it. Use it to find which mod breaks a character."));
        ImGui.SameLine(0, 12);
        string dbgLabel = (DebugConsole.Visible ? Loc.T("Hide debug") : Loc.T("Debug console")) + "##debugcon";
        if (ImGui.Button(dbgLabel)) DebugConsole.Toggle(BuildDebugDump);
        Theme.HelpTip(Loc.T("Show or hide the debug console window (click again to hide without closing the viewer)."));
        if (_warnings.Count > 0 && ImGui.CollapsingHeader(Loc.F("Warnings ({0})", _warnings.Count) + "##warn", _errors.Count > 0 ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None))
        {
            ImGui.PushTextWrapPos(0);
            if (_errors.Count > 0) ImGui.TextColored(ErrorColor, Loc.T("Red: problems that usually make the game show no character."));
            foreach (var w in _warnings.OrderBy(w => _errors.Contains(w) ? 0 : 1).Take(50)) ImGui.TextColored(_errors.Contains(w) ? ErrorColor : Theme.Warn, w);
            ImGui.PopTextWrapPos();
        }
    }

    private IEnumerable<string> BuildDebugDump()
    {
        yield return $"GameRoot: {_settings.GameRoot}";
        yield return $"Costume: esf{_settings.LastCharacter:000} {_settings.LastCostume:000} color={_settings.LastColor} strict={_settings.StrictMode}";
        yield return $"Status: {_status}";
        foreach (var part in _model.Parts)
            yield return $"  part {part.Label}: {part.Triangles:N0} tris, {part.Location.Origin} ({part.Location.Path})";
        if (_errors.Count > 0)
        {
            yield return $"Errors ({_errors.Count}):";
            foreach (var e in _errors.Take(20)) yield return "  [ERR] " + e;
        }
        if (_warnings.Count > 0)
        {
            yield return $"Warnings ({_warnings.Count}):";
            foreach (var w in _warnings.Take(20)) yield return "  [WARN] " + w;
        }
        if (File.Exists(CrashGuard.LogPath))
            yield return $"Crash log: {CrashGuard.LogPath}";
    }

    private void DrawPartsTable()
    {
        if (!ImGui.BeginTable("parts", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.PadOuterX)) return;
        ImGui.TableSetupColumn(Loc.T("Part"), ImGuiTableColumnFlags.WidthStretch, 1.4f);
        ImGui.TableSetupColumn(Loc.T("Source"), ImGuiTableColumnFlags.WidthStretch, 1.2f);
        ImGui.TableSetupColumn(Loc.T("Triangles"), ImGuiTableColumnFlags.WidthStretch, 0.8f);
        ImGui.TableHeadersRow();
        foreach (var part in _model.Parts)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.Checkbox($"{part.Label}##{part.Label}", ref part.Visible);
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            if (part.Location.Origin == FileOrigin.Loose) ImGui.TextColored(Theme.Mod, Loc.T("Mod"));
            else ImGui.TextColored(Theme.Pak, Path.GetFileName(part.Location.Container));
            Theme.HelpTip((part.Location.Origin == FileOrigin.Loose ? Loc.T("Mod file (loose)") + "\n" : "") + part.Location.Path);
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled($"{part.Triangles:N0}");
            var groups = part.Groups.ToList();
            if (groups.Count > 1)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                if (ImGui.TreeNode(Loc.F("Mesh groups ({0})", groups.Count) + $"##g{part.Label}"))
                {
                    foreach (int g in groups)
                    {
                        bool on = !part.HiddenGroups.Contains(g);
                        if (ImGui.Checkbox(Loc.F("group {0}", g) + $"##{part.Label}{g}", ref on))
                            if (on) part.HiddenGroups.Remove(g); else part.HiddenGroups.Add(g);
                        if (ImGui.IsItemHovered()) ImGui.SetTooltip(part.GroupMaterials(g));
                    }
                    ImGui.TreePop();
                }
            }
        }
        ImGui.EndTable();
    }

    private void LaunchPet()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is null) return;
            // The pet reads the settings file once at start: save the current look (light, exposure, ...) for it
            _settings.PetLightRelYaw = _settings.LightYaw - Camera.Yaw;
            _settings.Save();
            var args = $"--pet {_settings.LastCharacter} {_settings.LastCostume} {_settings.LastColor}";
            // "dotnet SF6Viewer.App.dll" when started through dotnet run without an apphost
            if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                args = $"\"{typeof(ViewerApp).Assembly.Location}\" " + args;
            Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory });
            _status = Loc.T("Desktop pet started");
        }
        catch (Exception ex) { _status = Loc.F("Could not start the desktop pet: {0}", ex.Message); }
    }

    // ---------------------------------------------------------- Motion tab (physics part)

    private void DrawPhysics()
    {
        ImGui.SeparatorText(Loc.T("Physics"));
        bool on = _settings.Physics;
        if (ImGui.Checkbox(Loc.T("Hair / cloth / jiggle physics") + "##phys", ref on)) _settings.Physics = on;
        ImGui.SameLine(ImGui.GetContentRegionMax().X - 64);
        if (ImGui.Button(Loc.T("Reset") + "##physreset", new Vector2(64, 0))) _model.Skeleton.ResetPhysics();
        ImGui.BeginDisabled(!on);
        float am = _settings.PhysicsAmount, gr = _settings.PhysicsGravityScale;
        Theme.Row(Loc.T("Swing amount"), LabelW);
        if (ImGui.SliderFloat("##swing", ref am, 0.1f, 1.5f, "%.2fx")) _settings.PhysicsAmount = am;
        Theme.HelpTip(Loc.T("Scales how far hair, cloth and jiggle may move (1 = game settings)"));
        Theme.Row(Loc.T("Gravity"), LabelW);
        if (ImGui.SliderFloat("##gravity", ref gr, 0f, 2f, "%.2fx")) _settings.PhysicsGravityScale = gr;
        ImGui.EndDisabled();
        ImGui.TextDisabled(Loc.F("{0} swinging bones", _model.Skeleton.SpringCount)
            + Loc.T(_model.Skeleton.UsesGameData ? " (game physics data)" : " (guessed from bone names)"));
    }

    // ---------------------------------------------------------- Look tab

    private const float LabelW = 130;

    private static readonly Vector4 ErrorColor = new(1f, 0.38f, 0.36f, 1f);

    // ---------------------------------------------------------- Recolor tab

    private sealed record Swatch(string Name, Vector3 Srgb, float? Metallic, float? Gloss);
    private static readonly Swatch[] Swatches =
    [
        new("Black", new(0.035f, 0.035f, 0.04f), null, 0.35f),
        new("Gold", new(0.9f, 0.68f, 0.26f), 1f, 0.7f),
        new("Silver", new(0.93f, 0.93f, 0.95f), 1f, 0.75f),
        new("White", new(0.92f, 0.92f, 0.92f), null, null),
        new("Red", new(0.72f, 0.04f, 0.05f), null, null),
        new("Blue", new(0.08f, 0.22f, 0.75f), null, null),
        new("Purple", new(0.42f, 0.12f, 0.62f), null, null),
        new("Pink", new(0.98f, 0.45f, 0.68f), null, null),
    ];
    private int _brush = -1;            // selected swatch: clicking a material paints it
    private string? _selectedMat;       // material whose details are open

    private static MaterialEdit FromSwatch(Swatch s) => new() { Srgb = s.Srgb, Mode = EditMode.Recolor, Metallic = s.Metallic, Gloss = s.Gloss };

    private void DrawRecolorTab()
    {
        if (_source != Source.Costume || _model.Parts.Count == 0 || _model.Edits is not { } edits)
        {
            ImGui.TextDisabled(Loc.T("Load a costume first (Character tab)"));
            return;
        }
        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(Theme.TextDim, Loc.T(EditorMode
            ? "Paint the costume here, then export it in the Mod tab. Colors are remembered per costume."
            : "Try new colors on any part of the costume. Preview only: nothing is written to the game or to your mods. The colors are remembered per costume, and the desktop pet uses them too."));
        ImGui.PopTextWrapPos();
        ImGui.TextColored(_activeModId is not null ? Theme.Mod : Theme.TextDim,
            _activeModId is not null
                ? Loc.F("Edits apply to this mod only ({0})", _activeModId)
                : Loc.T("Edits apply to the vanilla costume"));
        if (_activeModId is not null && !_edits.HasEdits(_settings.LastCharacter, _settings.LastCostume, _activeModId)
            && _edits.HasEdits(_settings.LastCharacter, _settings.LastCostume, null))
        {
            if (ImGui.Button(Loc.T("Copy previous / vanilla edits to this mod") + "##copylegacy", new Vector2(-1, 0)))
            {
                _edits.CopyCostumeEdits(_settings.LastCharacter, _settings.LastCostume, null, _activeModId);
                _edits.SaveIfChanged(force: true);
                LoadCostume(_settings.LastCharacter, _settings.LastCostume, frame: false);
                return;
            }
            Theme.HelpTip(Loc.T("Copies the saved edits from the vanilla/legacy slot into this mod so you can keep editing them here."));
        }
        // (Mod Editor launcher is now a standalone card at the bottom of the main viewer panel)
        bool tpose = _settings.EditTPose;
        if (ImGui.Checkbox(Loc.T("T-pose while editing") + "##edittpose", ref tpose)) { _settings.EditTPose = tpose; _settings.Save(); }
        Theme.HelpTip(Loc.T("While this tab is open the model stands still in a T-pose (arms out), so parts under the arms and between the legs are easy to reach. Untick to play the motion again."));
        DrawBodyShapeSection();
        DrawEraseSection();
        DrawPaintSection();

        // Swatches: pick one, then click parts (or "Paint all clothes")
        ImGui.SeparatorText(Loc.T("Brush"));
        var flow = new Theme.Flow(70);
        for (int i = 0; i < Swatches.Length; i++)
        {
            flow.Next();
            var sw = Swatches[i];
            var col = new Vector4(sw.Srgb, 1);
            if (ImGui.ColorButton($"##sw{i}", col, ImGuiColorEditFlags.NoTooltip, new Vector2(70, 30))) _brush = _brush == i ? -1 : i;
            if (_brush == i)
                ImGui.GetWindowDrawList().AddRect(ImGui.GetItemRectMin() - new Vector2(2, 2), ImGui.GetItemRectMax() + new Vector2(2, 2), ImGui.GetColorU32(Theme.Accent), 4, ImDrawFlags.None, 3);
            Theme.HelpTip(Loc.T(sw.Name));
        }
        ImGui.TextDisabled(_brush >= 0 ? Loc.F("Brush: {0}. Click a material below to paint it", Loc.T(Swatches[_brush].Name)) : Loc.T("Pick a color, then click materials below to paint them"));

        var mats = _model.Parts.SelectMany(p => p.Draws.Where(d => !d.mat.Hidden && !p.HiddenGroups.Contains(d.group)).Select(d => (part: p, mat: d.mat)))
                               .DistinctBy(x => MaterialEditStore.MaterialKey(x.part.Label, x.mat.Name)).ToList();
        static bool Cloth(CpuMaterial m) => !m.Skin && !m.Eye && !m.SoftAlpha && !SkinLike.IsMatch(m.Name);

        if (ImGui.Button(Loc.T("Paint all clothes") + "##paintall", new Vector2(ImGui.GetContentRegionAvail().X * 0.5f - 4, 0)) && _brush >= 0)
        {
            foreach (var (part, mat) in mats.Where(x => Cloth(x.mat))) edits[MaterialEditStore.MaterialKey(part.Label, mat.Name)] = FromSwatch(Swatches[_brush]);
            _edits.MarkChanged();
        }
        Theme.HelpTip(Loc.T("Paints every material except skin, eyes and hair with the brush"));
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("Reset all") + "##resetall", new Vector2(-1, 0))) { edits.Clear(); _edits.MarkChanged(); }

        DrawSkinEdit(edits);
        DrawColorSlots(edits);

        // Materials by part. Hovering a row lights the material up in blue on the model.
        string? hover = null;
        foreach (var group in mats.GroupBy(x => x.part))
        {
            ImGui.SeparatorText(group.Key.Label);
            foreach (var (part, mat) in group)
            {
                string key = MaterialEditStore.MaterialKey(part.Label, mat.Name);
                edits.TryGetValue(key, out var e);
                ImGui.PushID(key);
                bool on = e?.Enabled ?? false;
                if (ImGui.Checkbox("##on", ref on))
                {
                    if (e is null) edits[key] = e = _brush >= 0 ? FromSwatch(Swatches[_brush]) : new MaterialEdit();
                    e.Enabled = on;
                    _edits.MarkChanged();
                }
                if (ImGui.IsItemHovered()) hover = key;
                ImGui.SameLine();
                var c = e?.Srgb ?? new Vector3(0.5f);
                if (ImGui.ColorEdit3("##col", ref c, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel))
                {
                    edits[key] = e ??= new MaterialEdit();
                    e.Srgb = c; e.Enabled = true;
                    _edits.MarkChanged();
                }
                if (ImGui.IsItemHovered()) hover = key;
                ImGui.SameLine();
                DrawLockButton(key);
                ImGui.SameLine();
                string tag = mat.Skin ? Loc.T("(skin)") : mat.Eye ? Loc.T("(eye)") : mat.SoftAlpha ? Loc.T("(hair)") : "";
                if (mat.AlbedoBaked || mat.AtosBaked) tag += " " + Loc.T("(exported)");
                if (ImGui.Selectable($"{mat.Name} {tag}##sel", _selectedMat == key))
                {
                    if (_brush >= 0)
                    {
                        edits[key] = e = FromSwatch(Swatches[_brush]);
                        _edits.MarkChanged();
                    }
                    _selectedMat = _selectedMat == key && _brush < 0 ? null : key;
                }
                if (ImGui.IsItemHovered()) hover = key;
                if (mat.AlbedoBaked || mat.AtosBaked)
                    Theme.HelpTip(Loc.T("This material comes from a mod exported by this program. New edits are applied on top of its exported colors and opacity, and exporting again writes them into a new mod."));

                if (_selectedMat == key && e is not null) { DrawEditDetails(e); DrawRegions(key, mat, edits); }
                else if (_selectedMat == key)
                {
                    // Not recolored: only the opacity, which keeps the colors as they are (strength 0)
                    ImGui.Indent(28);
                    if (DrawOpacity(1f) is float op) { edits[key] = new MaterialEdit { Amount = 0, Opacity = op }; _edits.MarkChanged(); }
                    ImGui.Unindent(28);
                    DrawRegions(key, mat, edits);
                    ImGui.Spacing();
                }
                ImGui.PopID();
            }
        }
        _model.Highlight = hover ?? _slotHover;
        _model.HighlightSlot = -1;
        if (_regionHover is { } rh) { _model.Highlight = rh.key; _model.HighlightSlot = rh.slot; }
        _regionHover = null;
    }

    private (string key, int slot)? _regionHover;

    /// <summary>The color regions a material's color masks mark (the slots the color preset paints), 0-7</summary>
    private static List<int> MaterialRegions(CpuMaterial mat)
    {
        var list = new List<int>();
        if (mat.Tint is not { } t || mat.WholeTint) return list;
        for (int i = 0; i < 8 && i < t.Length; i++)
            if (t[i].W > 0 && (i < 4 ? mat.CmaskKey : mat.Cmask2Key) is not null) list.Add(i);
        return list;
    }

    /// <summary>
    /// Smaller parts of a material: each color region (the parts the color slots paint) with its own opacity, metal and
    /// gloss. Hovering one highlights it on the model.
    /// </summary>
    private void DrawRegions(string key, CpuMaterial mat, Dictionary<string, MaterialEdit> edits)
    {
        var regions = MaterialRegions(mat);
        if (regions.Count < 2) return;   // one region is the whole material: the sliders above do it
        ImGui.Indent(28);
        edits.TryGetValue(key, out var e);
        int changedCount = e?.Regions?.Count(kv => !kv.Value.IsDefault) ?? 0;
        ImGui.SetNextItemOpen(changedCount > 0, ImGuiCond.Once);
        bool open = ImGui.TreeNodeEx(Loc.F("Smaller parts (color regions): {0}", regions.Count) + (changedCount > 0 ? $"  ({changedCount})" : "") + "##regions", ImGuiTreeNodeFlags.SpanAvailWidth);
        Theme.HelpTip(Loc.T("The parts of this material that the color slots paint (the same regions as in the color list). Each can get its own opacity, metal and gloss. Hover one to see it in blue."));
        if (!open) { ImGui.Unindent(28); return; }
        foreach (int s in regions)
        {
            ImGui.PushID(s);
            var t = mat.Tint![s];
            static float Gamma(float v) => MathF.Pow(Math.Clamp(v, 0, 1), 1 / 2.2f);
            var sw = new Vector4(Gamma(t.X), Gamma(t.Y), Gamma(t.Z), 1);
            ImGui.ColorButton("##rsw", sw, ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoPicker, new Vector2(18, 18));
            bool hovered = ImGui.IsItemHovered();
            ImGui.SameLine();
            var rl = e?.Regions?.GetValueOrDefault(s);
            string label = Loc.F("Region {0}", s + 1) + (rl is { IsDefault: false } ? " *" : "");
            bool nodeOpen = ImGui.TreeNodeEx(label + "##rn", ImGuiTreeNodeFlags.SpanAvailWidth);
            hovered |= ImGui.IsItemHovered();
            if (nodeOpen)
            {
                var look = rl?.Clone() ?? new RegionLook();
                bool changed = false;
                float pct = look.Opacity * 100;
                ImGui.SetNextItemWidth(-1);
                if (ImGui.SliderFloat("##rop", ref pct, 0, 100, Loc.T("Opacity") + " %.0f%%")) { look.Opacity = Math.Clamp(pct / 100, 0, 1); changed = true; }
                hovered |= ImGui.IsItemHovered() || ImGui.IsItemActive();
                float bw = (ImGui.GetContentRegionAvail().X - 8) / 3;
                if (ImGui.Button(Loc.T("Invisible") + "##rop0", new Vector2(bw, 0))) { look.Opacity = 0; changed = true; }
                ImGui.SameLine();
                if (ImGui.Button("50%##rop50", new Vector2(bw, 0))) { look.Opacity = 0.5f; changed = true; }
                ImGui.SameLine();
                if (ImGui.Button("100%##rop100", new Vector2(-1, 0))) { look.Opacity = 1; changed = true; }
                bool metal = look.Metallic is not null;
                if (ImGui.Checkbox(Loc.T("Metal") + "##rmetal", ref metal)) { look.Metallic = metal ? 1f : null; changed = true; }
                if (metal)
                {
                    ImGui.SameLine();
                    float m = look.Metallic ?? 1;
                    ImGui.SetNextItemWidth(-1);
                    if (ImGui.SliderFloat("##rmetalv", ref m, 0, 1, "%.2f")) { look.Metallic = m; changed = true; }
                    hovered |= ImGui.IsItemActive();
                }
                bool gloss = look.Gloss is not null;
                if (ImGui.Checkbox(Loc.T("Gloss") + "##rgloss", ref gloss)) { look.Gloss = gloss ? 0.6f : null; changed = true; }
                if (gloss)
                {
                    ImGui.SameLine();
                    float g = look.Gloss ?? 0.6f;
                    ImGui.SetNextItemWidth(-1);
                    if (ImGui.SliderFloat("##rglossv", ref g, 0, 1, "%.2f")) { look.Gloss = g; changed = true; }
                    hovered |= ImGui.IsItemActive();
                }
                if (rl is { IsDefault: false } && ImGui.SmallButton(Loc.T("Reset") + "##rreset")) { look = new RegionLook(); changed = true; }
                if (changed)
                {
                    // An edit that changes only the regions keeps the colors as they are (strength 0)
                    if (e is null) { edits[key] = e = new MaterialEdit { Amount = 0 }; }
                    e.Enabled = true;
                    e.Regions ??= [];
                    if (look.IsDefault) e.Regions.Remove(s); else e.Regions[s] = look;
                    if (e.Regions.Count == 0) e.Regions = null;
                    _edits.MarkChanged();
                }
                ImGui.TreePop();
            }
            if (hovered) _regionHover = (key, s);
            ImGui.PopID();
        }
        ImGui.TreePop();
        ImGui.Unindent(28);
    }

    // Per color number: the color preset's slots (cmd_NNN.user.2), the colors the game lets each color number change
    private string? _slotHover;
    private (int ch, int co, int color, GameFileSystem? vfs, CostumeColorPreset? preset) _slotView = (-1, -1, -1, null, null);

    private CostumeColorPreset? CurrentPreset()
    {
        var (ch, co, color) = (_settings.LastCharacter, _settings.LastCostume, _settings.LastColor);
        var vfs = ActiveVfs;   // a fusion's presets also list Source B's pieces
        if (_slotView.ch == ch && _slotView.co == co && _slotView.color == color && ReferenceEquals(_slotView.vfs, vfs)) return _slotView.preset;
        CostumeColorPreset? p = null;
        try { if (color >= 0 && vfs?.ReadFile(CostumeColorPreset.PresetPath(ch, co, color)) is { } b) p = CostumeColorPreset.Read(b); } catch (Exception) { }
        _slotView = (ch, co, color, vfs, p);
        return p;
    }

    private static string PartKindName(int type) => type switch { 0 => "Body", 1 => "Head", 2 => "Hair", _ => "?" };

    private void DrawColorSlots(Dictionary<string, MaterialEdit> edits)
    {
        _slotHover = null;
        if (_settings.LastColor < 0 || CurrentPreset() is not { } preset) return;
        int ch = _settings.LastCharacter, co = _settings.LastCostume, color = _settings.LastColor;
        var slotEdits = _edits.For(MaterialEditStore.PresetKey(ch, co, color, _activeModId));
        var clusters = preset.Clusters.Where(c => c.Slots.Any(x => x.Enabled)).ToList();
        if (clusters.Count == 0) return;
        ImGui.SetNextItemOpen(slotEdits.Count > 0, ImGuiCond.Once);
        if (!ImGui.CollapsingHeader(Loc.F("Color {0} only", color) + $" ({slotEdits.Count(kv => kv.Value.Enabled)})##slots")) return;
        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(Theme.TextDim, Loc.F("The colors color number {0} gives each part. Changes here apply to color {0} only (other color numbers keep theirs) and are exported into that color's preset. Pick another color number in the Character tab to edit it.", color));
        ImGui.PopTextWrapPos();
        if (slotEdits.Count > 0 && ImGui.Button(Loc.F("Reset color {0}", color) + "##slotreset", new Vector2(-1, 0)))
        {
            slotEdits.Clear();
            _edits.MarkChanged();
            LoadCostume(ch, co, frame: false);
            return;
        }

        string? hover = null;
        bool reload = false;
        foreach (var cl in clusters)
        {
            // The part this cluster colors, for hover highlight, the texture recolor check and the live preview
            var part = _model.Parts.FirstOrDefault(p => int.TryParse(p.Label[..2], out int pn) && CostumeColorPreset.PartTypeFor(pn) == cl.PartType);
            string matKey = part is null ? "" : MaterialEditStore.MaterialKey(part.Label, cl.Material);
            bool baked = edits.TryGetValue(matKey, out var me) && me.Enabled && me.ChangesColor && me.Mode != EditMode.Tint;
            ImGui.PushID($"{cl.PartType}|{cl.Material}");
            for (int i = 0; i < CostumeColorPreset.SlotCount; i++)
            {
                if (!cl.Slots[i].Enabled) continue;   // unused slots (and disabled leftovers) color nothing
                string key = CostumeColorPreset.SlotKey(cl.PartType, cl.Material, i);
                slotEdits.TryGetValue(key, out var se);
                var old = se is { Enabled: true } ? se.Srgb : cl.Slots[i].Color;
                var c = old;
                ImGui.BeginDisabled(baked);
                if (ImGui.ColorEdit3($"##s{i}", ref c, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel))
                {
                    slotEdits[key] = se ??= new MaterialEdit();
                    se.Srgb = c; se.Enabled = true;
                    _edits.MarkChanged();
                    LiveSlot(preset, cl, i, old, c);
                }
                if (ImGui.IsItemDeactivatedAfterEdit()) reload = true;
                ImGui.EndDisabled();
                if (ImGui.IsItemHovered()) hover = matKey;
                ImGui.SameLine();
            }
            string name = $"{Loc.T(PartKindName(cl.PartType))}: {cl.Material}";
            if (baked) name += " " + Loc.T("(recolored above: same in every color)");
            ImGui.TextUnformatted(name);
            if (ImGui.IsItemHovered()) hover = matKey;
            if (slotEdits.Keys.Any(k => k.StartsWith($"{cl.PartType}|{cl.Material}|", StringComparison.Ordinal)))
            {
                ImGui.SameLine();
                if (ImGui.SmallButton(Loc.T("Reset") + "##r"))
                {
                    foreach (var k in slotEdits.Keys.Where(k => k.StartsWith($"{cl.PartType}|{cl.Material}|", StringComparison.Ordinal)).ToList()) slotEdits.Remove(k);
                    _edits.MarkChanged();
                    reload = true;
                }
            }
            ImGui.PopID();
        }
        _slotHover = hover;
        if (reload) { _edits.SaveIfChanged(force: true); LoadCostume(ch, co, frame: false); }
    }

    /// <summary>Shows a slot's new color right away (the reload after the edit then applies it exactly as the game does)</summary>
    private void LiveSlot(CostumeColorPreset preset, CostumeColorPreset.Cluster cl, int slot, Vector3 oldSrgb, Vector3 newSrgb)
    {
        var oldLin = ModelLoader.ToLinear(oldSrgb);
        foreach (var part in _model.Parts)
        {
            if (!int.TryParse(part.Label[..2], out int pn) || CostumeColorPreset.PartTypeFor(pn) != cl.PartType) continue;
            foreach (var (_, _, mat, _) in part.Draws)
            {
                if (mat.Tint is not { } t || !ReferenceEquals(preset.Find(pn, mat.Name), cl.Slots)) continue;
                if (t[slot].W > 0 && Vector3.Distance(new Vector3(t[slot].X, t[slot].Y, t[slot].Z), oldLin) < 0.02f)
                    t[slot] = new Vector4(ModelLoader.ToLinear(newSrgb), t[slot].W);
            }
        }
    }

    /// <summary>Material names that are skin even where the shader doesn't say so (arms, legs, nails)</summary>
    private static readonly System.Text.RegularExpressions.Regex SkinLike =
        new("skin|body|head|face|teeth|tongue|mouth|eye|brow|lash|nail", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Skin shine and sweat: the skin materials' Roughness / Sweat_Rate, as oil-skin mods set them (hair not included)</summary>
    private void DrawSkinEdit(Dictionary<string, MaterialEdit> edits)
    {
        var skinMats = _model.Parts.SelectMany(p => p.Draws.Select(d => d.mat)).Where(m => m.Skin).Distinct().ToList();
        if (skinMats.Count == 0) return;
        ImGui.SeparatorText(Loc.T("Skin shine"));
        edits.TryGetValue(MaterialEditStore.SkinKey, out var se);
        bool on = se?.Enabled ?? false;
        if (ImGui.Checkbox(Loc.T("Change the skin's shine and sweat") + "##skinon", ref on))
        {
            if (se is null)
            {
                // Start from what the costume (or the imported mod) has now
                var body = skinMats.FirstOrDefault(m => m.Name.Contains("Body", StringComparison.OrdinalIgnoreCase)) ?? skinMats[0];
                edits[MaterialEditStore.SkinKey] = se = new MaterialEdit { Mode = EditMode.Tint, SkinRoughness = body.SkinRoughnessProp, Sweat = body.SkinSweat };
            }
            se.Enabled = on;
            _edits.MarkChanged();
        }
        Theme.HelpTip(Loc.T("Skin of the body and face only, not hair. Exported like oil-skin mods do it (the material's Roughness and Sweat_Rate)."));
        if (se is not { Enabled: true }) return;
        ImGui.Indent(28);
        // Shine 0 = matte as vanilla (Roughness 1), 1 = oil-skin mods' strongest look (Roughness 0.2), up to 1.2 (0.04).
        // Sweat_Rate is 0..1 in mods; up to 2 here for extra wet
        float shine = Math.Clamp((1 - se.SkinRoughness) / 0.8f, 0, 1.2f), sweat = se.Sweat;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.SliderFloat("##shine", ref shine, 0, 1.2f, Loc.T("Shine") + " %.2f")) { se.SkinRoughness = 1 - 0.8f * shine; _edits.MarkChanged(); }
        ImGui.SetNextItemWidth(-1);
        if (ImGui.SliderFloat("##sweat", ref sweat, 0, 2, Loc.T("Sweat") + " %.2f")) { se.Sweat = sweat; _edits.MarkChanged(); }
        if (shine > 1 || sweat > 1) ImGui.TextDisabled(Loc.T("Past 1: more than oil-skin mods use; check it in game"));
        float bw = (ImGui.GetContentRegionAvail().X - 12) / 4;
        if (ImGui.Button(Loc.T("Matte") + "##sk0", new Vector2(bw, 0))) { se.SkinRoughness = 1; se.Sweat = 0; _edits.MarkChanged(); }
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("Shiny") + "##sk1", new Vector2(bw, 0))) { se.SkinRoughness = 0.75f; se.Sweat = 0; _edits.MarkChanged(); }
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("Oily") + "##sk2", new Vector2(bw, 0))) { se.SkinRoughness = 0.5f; se.Sweat = 0; _edits.MarkChanged(); }
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("Very oily") + "##sk3", new Vector2(-1, 0))) { se.SkinRoughness = 0.2f; se.Sweat = 0.5f; _edits.MarkChanged(); }
        ImGui.Unindent(28);
    }

    private void DrawEditDetails(MaterialEdit e)
    {
        ImGui.Indent(28);
        bool changed = false;
        int mode = (int)e.Mode;
        string[] modes = [Loc.T("Tint (multiply)"), Loc.T("Recolor (new color, keep shading)"), Loc.T("Hue shift (keep the patterns)")];
        ImGui.SetNextItemWidth(-1);
        if (ImGui.Combo("##mode", ref mode, modes, modes.Length)) { e.Mode = (EditMode)mode; changed = true; }
        if (e.Mode == EditMode.Hue)
        {
            // A strip of the color wheel above the slider, so the direction is clear
            var dl = ImGui.GetWindowDrawList();
            var p0 = ImGui.GetCursorScreenPos();
            float bw = ImGui.GetContentRegionAvail().X;
            for (int k = 0; k < 6; k++)
            {
                static uint Hsv(float h) { ImGui.ColorConvertHSVtoRGB(((h % 1) + 1) % 1, 0.75f, 0.95f, out float r, out float g, out float b); return ImGui.GetColorU32(new Vector4(r, g, b, 1)); }
                float x0 = p0.X + bw * k / 6f, x1 = p0.X + bw * (k + 1) / 6f;
                uint c0 = Hsv(k / 6f - 0.5f), c1 = Hsv((k + 1) / 6f - 0.5f);
                dl.AddRectFilledMultiColor(new Vector2(x0, p0.Y), new Vector2(x1, p0.Y + 6), c0, c1, c1, c0);
            }
            ImGui.Dummy(new Vector2(bw, 7));
            float hue = e.Hue, sat = e.Saturation;
            ImGui.SetNextItemWidth(-1);
            if (ImGui.SliderFloat("##hue", ref hue, -180, 180, Loc.T("Hue") + " %.0f°")) { e.Hue = hue; changed = true; }
            ImGui.SetNextItemWidth(-1);
            if (ImGui.SliderFloat("##sat", ref sat, 0, 2, Loc.T("Saturation") + " %.2f")) { e.Saturation = sat; changed = true; }
        }
        float amount = e.Amount;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.SliderFloat("##amt", ref amount, 0, 1, Loc.T("Strength") + " %.2f")) { e.Amount = amount; changed = true; }
        if (e.Mode != EditMode.Tint)
        {
            float br = e.Brightness;
            ImGui.SetNextItemWidth(-1);
            if (ImGui.SliderFloat("##br", ref br, 0.2f, 2f, Loc.T("Brightness") + " %.2f")) { e.Brightness = br; changed = true; }
        }
        bool metal = e.Metallic is not null;
        if (ImGui.Checkbox(Loc.T("Metal") + "##metal", ref metal)) { e.Metallic = metal ? 1f : null; changed = true; }
        if (metal)
        {
            ImGui.SameLine();
            float m = e.Metallic ?? 1;
            ImGui.SetNextItemWidth(-1);
            if (ImGui.SliderFloat("##metalv", ref m, 0, 1, "%.2f")) { e.Metallic = m; changed = true; }
        }
        bool gloss = e.Gloss is not null;
        if (ImGui.Checkbox(Loc.T("Gloss") + "##gloss", ref gloss)) { e.Gloss = gloss ? 0.6f : null; changed = true; }
        if (gloss)
        {
            ImGui.SameLine();
            float g = e.Gloss ?? 0.6f;
            ImGui.SetNextItemWidth(-1);
            if (ImGui.SliderFloat("##glossv", ref g, 0, 1, "%.2f")) { e.Gloss = g; changed = true; }
        }
        if (metal) ImGui.TextDisabled(Loc.T("In game, metal mirrors the stage, so it looks brighter and shinier than here"));
        if (DrawOpacity(e.Opacity) is float op) { e.Opacity = op; changed = true; }
        // An unticked material shows none of its edit: a change turns it back on, or the slider would seem to do nothing
        if (changed) { e.Enabled = true; _edits.MarkChanged(); }
        ImGui.Unindent(28);
        ImGui.Spacing();
    }

    /// <summary>The opacity slider of a material (100% = as it is, 0% = invisible); the new value when it was moved</summary>
    private static float? DrawOpacity(float opacity)
    {
        float pct = opacity * 100;
        float? result = null;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.SliderFloat("##opacity", ref pct, 0, 100, Loc.T("Opacity") + " %.0f%%")) result = Math.Clamp(pct / 100, 0, 1);
        Theme.HelpTip(Loc.T("100% = as it is, 0% = invisible (hides the part). In between, the game shows it as a fine dither pattern, like see-through cloth. Strength 0 keeps the colors as they are."));
        float bw = (ImGui.GetContentRegionAvail().X - 8) / 3;
        if (ImGui.Button(Loc.T("Invisible") + "##op0", new Vector2(bw, 0))) result = 0;
        ImGui.SameLine();
        if (ImGui.Button("50%##op50", new Vector2(bw, 0))) result = 0.5f;
        ImGui.SameLine();
        if (ImGui.Button("100%##op100", new Vector2(-1, 0))) result = 1;
        return result;
    }

    private void DrawLook()
    {
        DrawInterfaceSize();
        ImGui.SeparatorText(Loc.T("Lighting"));
        float ly = _settings.LightYaw, lp = _settings.LightPitch, amb = _settings.AmbientIntensity, ex = _settings.Exposure;
        Theme.Row(Loc.T("Light direction"), LabelW);
        if (ImGui.SliderAngle("##ly", ref ly, -180, 180)) _settings.LightYaw = ly;
        Theme.Row(Loc.T("Light height"), LabelW);
        if (ImGui.SliderAngle("##lp", ref lp, -89, 89)) _settings.LightPitch = lp;
        Theme.Row(Loc.T("Ambient light"), LabelW);
        if (ImGui.SliderFloat("##amb", ref amb, 0, 1, "%.2f")) _settings.AmbientIntensity = amb;
        Theme.Row(Loc.T("Exposure"), LabelW);
        if (ImGui.SliderFloat("##exp", ref ex, 0.3f, 3f, "%.2f")) _settings.Exposure = ex;

        ImGui.SeparatorText(Loc.T("Materials"));
        float spec = _settings.Specular, rs = _settings.RoughnessScale, sb = _settings.SkinBump;
        Theme.Row(Loc.T("Specular"), LabelW);
        if (ImGui.SliderFloat("##spec", ref spec, 0, 3, "%.2fx")) _settings.Specular = spec;
        Theme.HelpTip(Loc.T("Strength of highlights and reflections"));
        Theme.Row(Loc.T("Roughness"), LabelW);
        if (ImGui.SliderFloat("##rough", ref rs, 0.3f, 1.5f, "%.2fx")) _settings.RoughnessScale = rs;
        Theme.HelpTip(Loc.T("Below 1 = glossier / oilier skin and cloth (scales the material roughness)"));
        Theme.Row(Loc.T("Skin bumps"), LabelW);
        if (ImGui.SliderFloat("##skinbump", ref sb, 0f, 1f, "%.2f")) _settings.SkinBump = sb;
        Theme.HelpTip(Loc.T("Strength of the skin normal map (muscles, veins, knees). Lower = smoother skin; 1 = full map"));
        bool nm = _settings.NormalMaps;
        if (ImGui.Checkbox(Loc.T("Normal maps") + "##nm", ref nm)) _settings.NormalMaps = nm;

        ImGui.SeparatorText(Loc.T("Effects"));
        bool sh = _settings.Shadows, pe = _settings.PostEffects, ao = _settings.AmbientOcclusion;
        if (ImGui.Checkbox(Loc.T("Shadows") + "##sh", ref sh)) _settings.Shadows = sh;
        Theme.HelpTip(Loc.T("Shadows from the key light (hair on the face, arms on the body)"));
        ImGui.SameLine(ImGui.GetContentRegionAvail().X * 0.5f + 16);
        if (ImGui.Checkbox(Loc.T("Post effects") + "##pe", ref pe)) _settings.PostEffects = pe;
        Theme.HelpTip(Loc.T("HDR rendering with ambient occlusion, bloom, filmic tone mapping and vignette"));
        ImGui.BeginDisabled(!pe);
        if (ImGui.Checkbox(Loc.T("Ambient occlusion") + "##ao", ref ao)) _settings.AmbientOcclusion = ao;
        float aos = _settings.AoStrength;
        ImGui.BeginDisabled(!ao);
        Theme.Row(Loc.T("AO strength"), LabelW);
        if (ImGui.SliderFloat("##aos", ref aos, 0f, 1f, "%.2f")) _settings.AoStrength = aos;
        ImGui.EndDisabled();
        float bl = _settings.Bloom, vg = _settings.Vignette;
        Theme.Row(Loc.T("Bloom"), LabelW);
        if (ImGui.SliderFloat("##bloom", ref bl, 0f, 1f, "%.2f")) _settings.Bloom = bl;
        Theme.Row(Loc.T("Vignette"), LabelW);
        if (ImGui.SliderFloat("##vig", ref vg, 0f, 1f, "%.2f")) _settings.Vignette = vg;
        string[] tm = [Loc.T("Filmic (ACES)"), Loc.T("Soft")];
        int t = _settings.Tonemap;
        Theme.Row(Loc.T("Tone mapping"), LabelW);
        if (ImGui.Combo("##tm", ref t, tm, tm.Length)) _settings.Tonemap = t;
        ImGui.EndDisabled();

        ImGui.Spacing();
        if (ImGui.Button(Loc.T("Frame model") + "##frame", new Vector2(-1, 0)) && _model.Parts.Count > 0)
            FrameModel(_boundsMin, _boundsMax);

        ImGui.Spacing();
        if (ImGui.CollapsingHeader(Loc.T("Debug view") + "##debug"))
        {
            string[] modes = [Loc.T("Lit"), Loc.T("Albedo only"), Loc.T("Normals"), "UV"];
            int mode = _settings.ViewMode;
            Theme.Row(Loc.T("View"), LabelW);
            if (ImGui.Combo("##viewmode", ref mode, modes, modes.Length)) _settings.ViewMode = mode;
            bool wf = _settings.Wireframe;
            if (ImGui.Checkbox(Loc.T("Wireframe") + "##wf", ref wf)) _settings.Wireframe = wf;

            int[] sizes = [1024, 2048, 4096, 8192];
            int sizeIdx = Math.Max(0, Array.IndexOf(sizes, _settings.MaxTextureSize));
            Theme.Row(Loc.T("Max texture size"), LabelW);
            if (ImGui.Combo("##maxtex", ref sizeIdx, ["1024", "2048", "4096", Loc.T("8192 (full)")], sizes.Length))
            {
                _settings.MaxTextureSize = sizes[sizeIdx];
                _model.Clear();   // re-upload every texture at the new size
                Reload();
            }
            ImGui.TextDisabled(Loc.F("{0} textures on GPU", _model.TextureCount));
        }
    }

    // ---------------------------------------------------------- Tools tab

    private void DrawTools()
    {
        if (_folderPick is { IsCompleted: true } pick)
        {
            _folderPick = null;
            if (pick.IsCompletedSuccessfully && pick.Result is { } chosen) { _settings.GameRoot = chosen; OpenGame(); }
            else if (pick.IsFaulted) _status = Loc.F("Folder picker failed: {0}", pick.Exception?.GetBaseException().Message ?? "");
        }

        DrawRealModeSettings();
        ImGui.SeparatorText(Loc.T("Game folder"));
        string root = _settings.GameRoot;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.InputText("##gameroot", ref root, 1024)) _settings.GameRoot = root;
        float w = ImGui.GetContentRegionAvail().X, sp = ImGui.GetStyle().ItemSpacing.X, third = (w - 2 * sp) / 3;
        ImGui.BeginDisabled(_folderPick is not null);
        if (ImGui.Button((_folderPick is null ? Loc.T("Browse...") : Loc.T("Choosing...")) + "##browse", new Vector2(third, 0)))
            _folderPick = GameLocator.PickFolderAsync(_settings.GameRoot);
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("Auto-detect") + "##auto", new Vector2(third, 0)))
        {
            if (GameLocator.FindSf6() is { } found) { _settings.GameRoot = found; OpenGame(); }
            else _status = Loc.T("SF6 not found in any Steam library. Use Browse... to pick the folder");
        }
        ImGui.SameLine();
        if (Theme.PrimaryButton(Loc.T("Open") + "##open", new Vector2(third, 0))) OpenGame();
        if (_vfs is not null && ImGui.TreeNode(Loc.F("Paks ({0})", _vfs.Paks.Count) + "##paks"))
        {
            foreach (var p in _vfs.Paks) ImGui.BulletText($"{Path.GetFileName(p.FilePath)}  ({p.Entries.Count:N0})");
            foreach (var wn in _vfs.Warnings) ImGui.TextColored(Theme.Warn, wn);
            ImGui.TreePop();
        }

        Updater.DrawSettings(_settings);
        DrawModPatch();
        DrawFingerprint();
        DrawExportRepair();

        ImGui.SeparatorText(Loc.T("Open single .mesh"));
        ImGui.SetNextItemWidth(-1);
        ImGui.InputText("##meshpath", ref _manualMeshInput, 1024);
        float half = (ImGui.GetContentRegionAvail().X - sp) / 2;
        if (ImGui.Button(Loc.T("Paste + Load") + "##mesh", new Vector2(half, 0)))
        {
            var clip = GetClipboard()?.Trim();
            if (!string.IsNullOrEmpty(clip)) { _manualMeshInput = clip; LoadManual(clip, frame: true); }
        }
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("Load") + "##meshload", new Vector2(half, 0))) LoadManual(_manualMeshInput, frame: true);

        ImGui.SeparatorText(Loc.T("Texture test"));
        ImGui.SetNextItemWidth(-1);
        ImGui.InputText("##texpath", ref _texPathInput, 1024);
        if (ImGui.Button(Loc.T("Paste + Load") + "##tex", new Vector2(half, 0)))
        {
            var clip = GetClipboard()?.Trim();
            if (!string.IsNullOrEmpty(clip)) { _texPathInput = clip; LoadTexture(clip); }
            else _status = Loc.T("Clipboard is empty");
        }
        ImGui.SameLine();
        if (ImGui.Button(Loc.T("Load") + "##texload", new Vector2(half, 0))) LoadTexture(_texPathInput);
        if (_tex is not null && _texLocation is not null)
        {
            ImGui.TextDisabled(_tex.ToString());
            ImGui.TextColored(_texLocation.Origin == FileOrigin.Loose ? Theme.Mod : Theme.Pak,
                _texLocation.Origin == FileOrigin.Loose ? Loc.T("Source: loose file (mod)") : Loc.F("Source: {0}", Path.GetFileName(_texLocation.Container)));
            float iw = ImGui.GetContentRegionAvail().X;
            ImGui.Image((nint)_texHandle, new Vector2(iw, iw * _tex.Height / _tex.Width));
        }
    }

    private void LoadTexture(string input)
    {
        if (_vfs is null) return;
        try
        {
            string vpath = ToVirtualPath(input);
            FileLocation loc;
            byte[] bytes;
            if (Path.IsPathRooted(vpath) && File.Exists(vpath))   // a file outside the game folder
            {
                loc = new FileLocation(vpath, FileOrigin.Loose, vpath, File.GetLastWriteTimeUtc(vpath));
                bytes = File.ReadAllBytes(vpath);
            }
            else
            {
                loc = _vfs.Locate(vpath) ?? throw new FileNotFoundException("VFS could not find " + vpath);
                bytes = _vfs.ReadFile(vpath)!;
            }

            var tex = TexFile.Parse(bytes);
            var rgba = TexDecoder.DecodeRgba32(tex);
            if (_texHandle != 0) _gl.DeleteTexture(_texHandle);
            _texHandle = GlUtil.UploadRgba8(_gl, tex.Width, tex.Height, rgba);
            _tex = tex; _texLocation = loc;
            _settings.LastTexPath = vpath; _settings.Save();
        }
        catch (Exception ex) { _status = Loc.F("Texture: {0}", ex.Message); }
    }

    public void Dispose()
    {
        _settings.Save();
        EndRealView();
        ClearFusion(reload: false);
        if (_texHandle != 0) _gl.DeleteTexture(_texHandle);
        _model.Dispose();
        _post.Dispose();
        _grid.Dispose();
        _vfs?.Dispose();
    }
}
