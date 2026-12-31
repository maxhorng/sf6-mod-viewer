using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using ImGuiNET;
using SF6Viewer.App.Ui;
using Silk.NET.Input;
using Silk.NET.Maths;
using Silk.NET.OpenGL;
using Silk.NET.OpenGL.Extensions.ImGui;
using Silk.NET.Windowing;

namespace SF6Viewer.App.DesktopPet;

/// <summary>Remembered between runs (pet_settings.json next to the program).</summary>
public sealed class PetSettings
{
    public float Scale { get; set; } = 1f;
    public int View { get; set; } = 2;          // 0 profile, 1 three-quarter, 2 as in the game
    public bool Flip { get; set; }
    public bool AutoActions { get; set; } = true;
    /// <summary>Playback speed of the motions (1 = as in the game)</summary>
    public float Speed { get; set; } = 1f;
    /// <summary>Random actions: rest after one, in seconds (picked between the two)</summary>
    public float PauseMin { get; set; } = 8f;
    public float PauseMax { get; set; } = 22f;
    /// <summary>Reacts to the desktop: a click anywhere else = attack, W/D held = walk forward, S/A held = walk back</summary>
    public bool DesktopInput { get; set; } = true;
    /// <summary>Starred moves (see <see cref="PetAnimator.GuestKey"/>): random actions pick only from these when any are starred</summary>
    public List<string> Favorites { get; set; } = [];
    /// <summary>Side-scrolling mode: A/D walk across the screen, W jumps, S crouches; clicks attack to match</summary>
    public bool StageMode { get; set; }
    /// <summary>Shows the name of the clip playing (and the last few) at the top of the frame</summary>
    public bool ShowMotion { get; set; }
    /// <summary>Frame (window) size relative to the character: more room for kicks and jumps without shrinking her.</summary>
    public float FrameW { get; set; } = 1f;
    public float FrameH { get; set; } = 1f;
    /// <summary>Turn added to the chosen view (right-drag), radians</summary>
    public float YawOffset { get; set; }
    /// <summary>Camera zoom inside the frame (Ctrl+wheel); 1 = whole body fits</summary>
    public float Zoom { get; set; } = 1f;
    /// <summary>Character offset inside the frame (middle-drag or Shift+drag), in character heights</summary>
    public float PanX { get; set; }
    public float PanY { get; set; }
    /// <summary>A motion picked from the motion list ("Choose a motion / pose"): its list, clip name, and the frame it
    /// holds (when <see cref="PoseFrozen"/>). Empty = the normal stance.</summary>
    public string PoseList { get; set; } = "";
    public string PoseClip { get; set; } = "";
    public bool PoseFrozen { get; set; }
    public float PoseFrame { get; set; }
    public int X { get; set; } = int.MinValue;
    public int Y { get; set; } = int.MinValue;

    private static string FilePath => Path.Combine(AppContext.BaseDirectory, "pet_settings.json");
    public static PetSettings Load()
    {
        try { return JsonSerializer.Deserialize<PetSettings>(File.ReadAllText(FilePath)) ?? new(); }
        catch { return new(); }
    }
    public void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })); }
        catch { /* best effort */ }
    }
}

/// <summary>
/// Desktop pet: the character in a borderless, transparent, always-on-top window.
/// Empty pixels let clicks through to the desktop; on the character: drag = move, click = attack,
/// double-click = taunt, wheel = size, right-click = menu, right-drag = turn, middle-drag / Shift+drag = move inside the
/// frame, Ctrl+wheel = zoom.
/// Started with: --pet [character costume color] [--test out.png]
/// </summary>
public static class PetHost
{
    private const int BaseW = 460, BaseH = 620;
    // Fighters stand side-on with their chest toward -X, so the camera swings to that side to see the face
    private static readonly float[] ViewYaw = [0f, -0.6f, -1.25f];
    private static bool _cjk;
    private static string L(string zh, string en) => _cjk && Ui.Loc.Zh ? zh : en;

    public static void Run(string[] cli)
    {
        var viewer = ViewerSettings.Load();
        Ui.Loc.Set(viewer.Language);
        int ch = viewer.LastCharacter, cos = viewer.LastCostume, col = viewer.LastColor;
        if (cli.Length >= 4 && int.TryParse(cli[1], out var a) && int.TryParse(cli[2], out var b) && int.TryParse(cli[3], out var c))
            (ch, cos, col) = (a, b, c);
        int ti = Array.IndexOf(cli, "--test");
        string? testOut = ti >= 0 && ti + 1 < cli.Length ? cli[ti + 1] : null;
        string testAction = ti >= 0 && ti + 2 < cli.Length ? cli[ti + 2] : "attack";

        var ps = PetSettings.Load();
        if (testOut is not null && ti + 3 < cli.Length) { ps.View = int.Parse(cli[ti + 3]); ps.Flip = ti + 4 < cli.Length && cli[ti + 4] == "flip"; }
        ps.Scale = Math.Clamp(ps.Scale, 0.4f, 2.5f);
        ps.FrameW = Math.Clamp(ps.FrameW, MinFrameW, MaxFrameW);
        ps.FrameH = Math.Clamp(ps.FrameH, MinFrameH, MaxFrameH);
        var size = WindowSize(ps);
        var work = WorkArea();
        var pos = ps.X == int.MinValue ? new Vector2D<int>(work.Right - size.X - 40, work.Bottom - size.Y) : new Vector2D<int>(ps.X, ps.Y);
        pos = ClampToScreen(pos, size);

        var options = WindowOptions.Default with
        {
            IsVisible = testOut is null,
            Size = size,
            Position = pos,
            Title = "SF6 Desktop Pet",
            WindowBorder = WindowBorder.Hidden,
            TransparentFramebuffer = true,
            TopMost = true,
            VSync = true,
            API = new GraphicsAPI(ContextAPI.OpenGL, ContextProfile.Core, ContextFlags.ForwardCompatible, new APIVersion(3, 3)),
        };

        using var window = Window.Create(options);
        GL gl = null!;
        IInputContext input = null!;
        ImGuiController imgui = null!;
        ViewerApp app = null!;
        PetAnimator? pet = null;
        bool poseRestored = false;
        nint hwnd = 0;
        bool passthrough = false, dragging = false, moved = false, openMenu = false, menuOpen = false, pendingClick = false;
        POINT dragStart = default;
        // View drags: 1 = turn (right button), 2 = pan (middle button or Shift+left)
        int viewDrag = 0; bool viewMoved = false; POINT viewLast = default;
        Vector2D<int> winStart = default;
        var clock = Stopwatch.StartNew();
        double lastClick = -1;
        bool prevLeft = false, prevJump = false, stageReady = false;
        // Desktop-wide input through low-level hooks; polling GetAsyncKeyState is only the fallback
        GlobalInput? globalInput = testOut is null ? GlobalInput.TryStart() : null;
        int prevClicks = globalInput?.LeftClicks ?? 0;
        float stageX = 0, stageBaseY = 0;   // side-scrolling: window position on the ground
        int jumpMove = 0;                   // horizontal direction a jump was started with
        double lastNow = 0;
        bool facingRight = true;
        double testStart = -1, crouchSince = -1;

        void SavePlacement()
        {
            ps.X = window.Position.X; ps.Y = window.Position.Y;
            if (pet is not null) ps.AutoActions = pet.AutoActions;
            if (testOut is null) ps.Save();
        }

        void ApplySize()
        {
            var old = window.Size;
            var n = WindowSize(ps);
            var p = window.Position;
            window.Size = n;
            // Keep the feet where they were, but never leave the screen
            window.Position = ClampToScreen(new Vector2D<int>(p.X + (old.X - n.X) / 2, p.Y + (old.Y - n.Y)), n);
            SavePlacement();
        }

        void Resize(float scale)
        {
            ps.Scale = Math.Clamp(scale, 0.4f, 2.5f);
            ApplySize();
        }

        void SetFrame(float w, float h)
        {
            ps.FrameW = Math.Clamp(w, MinFrameW, MaxFrameW);
            ps.FrameH = Math.Clamp(h, MinFrameH, MaxFrameH);
            ApplySize();
        }

        void SetPassthrough(bool on)
        {
            if (hwnd == 0 || on == passthrough) return;
            passthrough = on;
            long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
            ex = on ? ex | WS_EX_TRANSPARENT : ex & ~WS_EX_TRANSPARENT;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, (nint)ex);
        }

        window.Load += () =>
        {
            if (testOut is null) SF6Viewer.App.Ui.WindowIcon.Apply(window);
            gl = window.CreateOpenGL();
            input = window.CreateInput();
            imgui = new ImGuiController(gl, window, input, ConfigureImGui);
            SF6Viewer.App.Ui.ImGuiKeyGuard.Install(imgui, input);   // unknown keys would otherwise close the program
            app = new ViewerApp(gl, (ch, cos, col), petMode: true);

            if (window.Native?.Win32 is { } w32 && testOut is null)
            {
                hwnd = w32.Hwnd;
                // Layered once (as GLFW does for mouse passthrough); click-through is then just WS_EX_TRANSPARENT on/off
                long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
                SetWindowLongPtr(hwnd, GWL_EXSTYLE, (nint)(ex | WS_EX_LAYERED));
                SetLayeredWindowAttributes(hwnd, 0, 0, 0);
            }

            foreach (var mouse in input.Mice)
            {
                mouse.MouseDown += (_, btn) =>
                {
                    if (ImGui.GetIO().WantCaptureMouse) return;
                    bool shift = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
                    if (btn == MouseButton.Right || btn == MouseButton.Middle || (btn == MouseButton.Left && shift))
                    {
                        viewDrag = btn == MouseButton.Right ? 1 : 2; viewMoved = false;
                        GetCursorPos(out viewLast);
                        return;
                    }
                    if (btn != MouseButton.Left) return;
                    dragging = true; moved = false;
                    GetCursorPos(out dragStart);
                    winStart = window.Position;
                };
                mouse.MouseUp += (_, btn) =>
                {
                    if (viewDrag != 0 && (viewDrag == 1 ? btn == MouseButton.Right : btn != MouseButton.Right))
                    {
                        bool wasTurn = viewDrag == 1;
                        viewDrag = 0;
                        if (viewMoved) { SavePlacement(); return; }
                        if (wasTurn && !ImGui.GetIO().WantCaptureMouse) openMenu = true;   // a right click without dragging opens the menu
                        return;
                    }
                    if (btn == MouseButton.Left && dragging)
                    {
                        dragging = false;
                        if (moved) { SavePlacement(); return; }
                        double now = clock.Elapsed.TotalSeconds;
                        if (now - lastClick < 0.3) { pendingClick = false; lastClick = -1; if (pet?.Pose is null) pet?.Play(PetAction.Taunt); }
                        else { pendingClick = true; lastClick = now; }
                    }
                    else if (btn == MouseButton.Right && !ImGui.GetIO().WantCaptureMouse) openMenu = true;
                };
                mouse.Scroll += (_, wheel) =>
                {
                    if (ImGui.GetIO().WantCaptureMouse || wheel.Y == 0) return;
                    if ((GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0)
                    {
                        ps.Zoom = Math.Clamp(ps.Zoom * (wheel.Y > 0 ? 1.1f : 1 / 1.1f), 0.5f, 4f);   // zoom inside the frame
                        SavePlacement();
                    }
                    else Resize(ps.Scale * (wheel.Y > 0 ? 1.1f : 1 / 1.1f));
                };
            }
        };

        window.Render += dt =>
        {
            Ui.CrashGuard.Started();
            app.Update();
            if (pet is null && app.HasModel && app.Vfs is not null)
            {
                pet = new PetAnimator(app.Vfs, app.Character) { AutoActions = ps.AutoActions && testOut is null };
                ApplyPlayback(pet, ps);
                pet.Favorites = ps.Favorites;
                app.Pet = pet;
            }
            double now = clock.Elapsed.TotalSeconds;
            // The pose picked last time
            if (pet is not null && !poseRestored && !pet.IsLoading)
            {
                poseRestored = true;
                if (ps.PoseClip.Length > 0 && pet.ClipsIn(ps.PoseList).FirstOrDefault(c => c.Name == ps.PoseClip) is { } poseClip)
                {
                    pet.PoseFrozen = ps.PoseFrozen;
                    pet.PoseFrame = ps.PoseFrame;
                    pet.SetPose(poseClip);
                }
            }

            // Dragging: follow the cursor in screen coordinates (the window moves under it)
            if (dragging)
            {
                if ((GetAsyncKeyState(VK_LBUTTON) & 0x8000) == 0) { dragging = false; if (moved) SavePlacement(); }
                else if (GetCursorPos(out var cur))
                {
                    int dx = cur.X - dragStart.X, dy = cur.Y - dragStart.Y;
                    if (!moved && dx * dx + dy * dy > 16) { moved = true; pendingClick = false; }
                    if (moved) window.Position = ClampToScreen(new Vector2D<int>(winStart.X + dx, winStart.Y + dy), window.Size);
                }
            }
            // Turning / panning the view
            if (viewDrag != 0)
            {
                int vk = viewDrag == 1 ? VK_RBUTTON : ((GetAsyncKeyState(VK_MBUTTON) & 0x8000) != 0 ? VK_MBUTTON : VK_LBUTTON);
                if ((GetAsyncKeyState(vk) & 0x8000) == 0) { viewDrag = 0; if (viewMoved) SavePlacement(); }
                else if (GetCursorPos(out var cur))
                {
                    int dx = cur.X - viewLast.X, dy = cur.Y - viewLast.Y;
                    if (dx != 0 || dy != 0)
                    {
                        viewMoved = true;
                        viewLast = cur;
                        float hgt = Math.Max(1, window.Size.Y);
                        if (viewDrag == 1) ps.YawOffset -= dx * 0.01f * (ps.Flip ? -1 : 1);
                        else
                        {
                            // One window height = the visible height (2 x 0.705 x frame height character heights, over the zoom)
                            float perPx = 2f * 0.705f * ps.FrameH / ps.Zoom / hgt;
                            // Kept within reach: dragged out of the frame, the character has no pixels left to click
                            ps.PanX = Math.Clamp(ps.PanX + dx * perPx, -MaxPan, MaxPan);
                            ps.PanY = Math.Clamp(ps.PanY - dy * perPx, -MaxPan, MaxPan);
                        }
                    }
                }
            }
            if (pendingClick && now - lastClick >= 0.3) { pendingClick = false; if (pet?.Pose is not null) { } else if (ps.StageMode) pet?.StageAttack(); else pet?.PlayRandomAttack(); }
            float stepDt = (float)Math.Min(now - lastNow, 0.1);
            lastNow = now;

            // Desktop input (read globally, so it works while another program has the focus)
            bool leftDown = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
            // The hooks count every press, including quick clicks that start and end between two frames
            int clicks = globalInput?.LeftClicks ?? 0;
            bool newClick = globalInput is not null ? clicks != prevClicks : leftDown && !prevLeft;
            prevClicks = clicks;
            if (pet is not null && testOut is null)
            {
                bool Key(int vk) => ps.DesktopInput && (globalInput?.IsDown(vk) ?? (GetAsyncKeyState(vk) & 0x8000) != 0);
                // A left click that goes through to the desktop or another window = attack
                bool clickElsewhere = ps.DesktopInput && newClick && passthrough && !pet.IsBusy && pet.Pose is null;
                if (!ps.StageMode)
                {
                    // W/D held = walk forward on the spot, S/A held = walk back
                    if (clickElsewhere) pet.PlayRandomAttack();
                    bool fwd = Key('W') || Key('D'), back = Key('S') || Key('A');
                    pet.Walk = fwd == back ? 0 : fwd ? 1 : -1;
                    pet.Crouch = false;
                    stageReady = false;
                }
                else
                {
                    // Side-scrolling: A/D walk left/right across the screen (turning to face the way they walk),
                    // W jumps, S crouches; a click attacks to match (crouching / jumping / standing)
                    if (!stageReady || dragging) { stageX = window.Position.X; stageBaseY = window.Position.Y; stageReady = true; }
                    int move = (Key('D') ? 1 : 0) - (Key('A') ? 1 : 0);
                    bool jumpKey = Key('W');
                    pet.Crouch = Key('S') && !pet.Airborne;
                    if (move != 0 && !pet.Airborne && !pet.IsBusy) facingRight = move > 0;
                    // The game view and three-quarter view show the fighter facing right; the profile view facing left
                    ps.Flip = (ps.View != 0) != facingRight;
                    if (jumpKey && !prevJump && !pet.Airborne && !pet.IsCrouching) { jumpMove = move; pet.Jump(move != 0 ? 1 : 0); }
                    prevJump = jumpKey;
                    bool walking = move != 0 && !pet.Airborne && !pet.IsCrouching && !pet.IsBusy;
                    pet.Walk = walking ? 1 : 0;
                    if (clickElsewhere) pet.StageAttack();

                    // Pixels per meter: the window shows 2 x 0.705 x frame height character heights (over the zoom)
                    var (mn, mx) = app.Bounds;
                    float charH = Math.Max(0.5f, mx.Y - mn.Y);
                    float ppm = window.Size.Y * Math.Clamp(ps.Zoom, 0.5f, 4f) / (2f * 0.705f * ps.FrameH * charH);
                    float vx = pet.Airborne ? jumpMove * 2.4f : walking ? move * 1.6f : 0;   // m/s, about SF6 jump / walk speeds
                    if (!dragging)
                    {
                        var wa = WorkArea();
                        stageX = Math.Clamp(stageX + vx * ppm * stepDt, wa.Left - window.Size.X * 0.3f, wa.Right - window.Size.X * 0.7f);
                        float lift = pet.JumpArc * 1.4f * ppm;   // jump height about 1.4 m
                        var target = new Vector2D<int>((int)MathF.Round(stageX), (int)MathF.Round(stageBaseY - lift));
                        if (target != window.Position) window.Position = target;
                    }
                }
            }
            prevLeft = leftDown;

            var fb = window.FramebufferSize;
            FrameCamera(app, ps, fb);

            // Click-through: only the character's own pixels (and the open menu) take the mouse
            if (hwnd != 0 && GetCursorPos(out var pt))
            {
                var cp = pt;
                ScreenToClient(hwnd, ref cp);
                float sx = window.Size.X > 0 ? fb.X / (float)window.Size.X : 1, sy = window.Size.Y > 0 ? fb.Y / (float)window.Size.Y : 1;
                int px = (int)(cp.X * sx), py = (int)(cp.Y * sy);
                bool inside = px >= 0 && py >= 0 && px < fb.X && py < fb.Y;
                bool onModel = inside && app.HasModel && app.CoverageAt(px, fb.Y - 1 - py, 3) > 0.1f;
                bool onUi = inside && (menuOpen || _poseWindow || _guestWindow || !app.HasModel);
                SetPassthrough(!(onModel || onUi || dragging || viewDrag != 0));
            }

            imgui.Update((float)dt);
            app.RenderScene(fb.X, fb.Y);
            DrawUi(app, pet, ps, window, ref openMenu, out menuOpen, Resize, SetFrame, SavePlacement);
            imgui.Render();

            if (testOut is not null)
            {
                if (pet is null || pet.IsLoading) return;
                // crouchatk: crouch, then attack once the crouch has settled
                if (testAction == "crouchatk" && testStart < 0)
                {
                    pet.Crouch = true;
                    if (crouchSince < 0) crouchSince = now;
                    if (now - crouchSince < 0.5) return;
                    testStart = now;
                    pet.StageAttack();
                }
                if (testStart < 0) { testStart = now; if (testAction is "walkf" or "walkb") pet.Walk = testAction == "walkf" ? 1 : -1;
                    else if (testAction == "crouch") pet.Crouch = true;
                    else if (testAction == "jump") pet.Jump(0);
                    else if (testAction == "jumpatk") { pet.Jump(1); pet.StageAttack(); }
                    else if (testAction.StartsWith("guest:"))
                    {
                        // guest:fighter:clipSuffix[:ui]
                        var tp = testAction.Split(':');
                        int gch = int.Parse(tp[1]);
                        var moves = pet.GuestMoves(gch).Result;
                        var gm = moves.FirstOrDefault(m => m.Name.EndsWith(tp[2], StringComparison.OrdinalIgnoreCase));
                        Console.WriteLine($"guest moves {moves.Count}: {gm?.Name ?? "(not found)"} + {gm?.Rest.Count ?? 0} pieces, hip {gm?.SourceHip:F3}");
                        if (gm is not null) pet.PlayGuest(gm);
                        if (tp.Length > 3) { _guestWindow = true; _guestFighter = gch; }
                    }
                    else if (testAction.StartsWith("pose:"))
                    {
                        // pose:list:clipSuffix[:frame]
                        var tp = testAction.Split(':');
                        var tc = pet.ClipsIn(tp[1]).FirstOrDefault(c => c.Name.EndsWith(tp[2], StringComparison.OrdinalIgnoreCase));
                        Console.WriteLine($"lists {pet.MotionLists.Count}, pose {tc?.Name ?? "(not found)"}");
                        pet.PoseFrozen = tp.Length > 3;
                        if (tp.Length > 3) pet.PoseFrame = float.Parse(tp[3]);
                        pet.SetPose(tc);
                        if (tp.Length > 4) { _poseWindow = true; _poseList = Math.Max(0, pet.MotionLists.ToList().IndexOf(tp[1])); }
                    }
                    else if (Enum.TryParse<PetAction>(testAction, true, out var ta)) pet.Play(ta); Console.WriteLine($"taunts {pet.Count(PetAction.Taunt)}, attacks {pet.Count(PetAction.Attack)}, specials {pet.Count(PetAction.Special)}, wins {pet.Count(PetAction.Win)}"); }
                double testDelay = double.TryParse(Environment.GetEnvironmentVariable("SF6_PET_DELAY"), System.Globalization.CultureInfo.InvariantCulture, out var td) ? td : 0.35;
                if (now - testStart < testDelay) return;
                Console.WriteLine("playing " + pet.CurrentName);
                if (_poseWindow || _guestWindow)
                {
                    // With the UI (the pose window): one more ImGui frame, drawn into the capture
                    imgui.Update(0.016f);
                    DrawUi(app, pet, ps, window, ref openMenu, out menuOpen, Resize, SetFrame, SavePlacement);
                    Rendering.Snapshot.Capture(gl, fb.X, fb.Y, (w, h) => { app.RenderScene(w, h); imgui.Render(); }, testOut);
                }
                else Rendering.Snapshot.Capture(gl, fb.X, fb.Y, (w, h) => app.RenderScene(w, h), testOut);
                Console.WriteLine($"coverage at center {app.CoverageAt(fb.X / 2, fb.Y / 2, 2):F2}, at corner {app.CoverageAt(2, fb.Y - 3, 2):F2}");
                window.Close();
            }
        };

        window.Closing += () =>
        {
            SavePlacement();
            globalInput?.Dispose();
            app.Dispose();
            imgui.Dispose();
            input.Dispose();
            gl.Dispose();
        };

        window.Run();
    }

    /// <summary>Furthest the character can be moved inside the frame, in character heights (some of her stays in view)</summary>
    private const float MaxPan = 0.4f;

    /// <summary>Whole body in the window, seen from the chosen angle, with room for kicks and taunts.</summary>
    private static void FrameCamera(ViewerApp app, PetSettings ps, Vector2D<int> fb)
    {
        var (mn, mx) = app.Bounds;
        if (mx.Y <= mn.Y) return;
        var cam = app.Camera;
        float h = mx.Y - mn.Y;
        // Feet just above the bottom edge, a third of the height free above the head for jumps (at frame height 1).
        // A taller frame adds room above without changing the character's size on screen.
        float half = h * 0.705f * ps.FrameH;
        cam.Target = new Vector3((mn.X + mx.X) * 0.5f, mn.Y - h * 0.06f + half, (mn.Z + mx.Z) * 0.5f);
        cam.Pitch = 0.05f;
        cam.Yaw = ViewYaw[Math.Clamp(ps.View, 0, 2)] + ps.YawOffset;
        cam.Mirror = ps.Flip;
        float zoom = Math.Clamp(ps.Zoom, 0.5f, 4f);
        cam.Distance = half / zoom / MathF.Tan(cam.FovY * 0.5f);
        // Pan: move the target against the drag, along the screen's right and up (screen right flips when mirrored)
        var right = new Vector3(MathF.Cos(cam.Yaw), 0, -MathF.Sin(cam.Yaw)) * (ps.Flip ? -1 : 1);
        float panX = Math.Clamp(ps.PanX, -MaxPan, MaxPan), panY = Math.Clamp(ps.PanY, -MaxPan, MaxPan);   // also for older settings files
        cam.Target -= right * (panX * h) + Vector3.UnitY * (panY * h);
    }

    private static void DrawUi(ViewerApp app, PetAnimator? pet, PetSettings ps, IWindow window, ref bool openMenu, out bool menuOpen,
        Action<float> resize, Action<float, float> setFrame, Action save)
    {
        var io = ImGui.GetIO();
        if (!app.HasModel || pet is null)
        {
            ImGui.SetNextWindowPos(new Vector2(io.DisplaySize.X * 0.5f, io.DisplaySize.Y - 40), ImGuiCond.Always, new Vector2(0.5f, 1f));
            ImGui.Begin("##loading", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings);
            ImGui.Text(app.IsLoading || app.Vfs is not null ? L("載入中…", "Loading...") : app.Status);
            if (!app.IsLoading && app.Vfs is null && ImGui.Button(L("關閉", "Close"))) window.Close();
            ImGui.End();
        }

        if (pet is not null && ps.ShowMotion && app.HasModel) DrawMotionInfo(pet);
        if (pet is not null && _poseWindow && app.HasModel) DrawPoseWindow(pet, ps, save);
        if (pet is not null && _guestWindow && app.HasModel) DrawGuestWindow(app, pet, ps, save);


        if (openMenu) { ImGui.OpenPopup("petmenu"); openMenu = false; }
        menuOpen = ImGui.BeginPopup("petmenu");
        if (!menuOpen) return;

        // While the menu is open, outline the frame so its edges (where the character gets cut off) are visible
        ImGui.GetForegroundDrawList().AddRect(new Vector2(1, 1), io.DisplaySize - new Vector2(1, 1), 0x99FFFFFF, 0, ImDrawFlags.None, 2f);

        ImGui.TextDisabled(L("拖曳：移動　點一下：攻擊", "Drag: move   Click: attack"));
        ImGui.TextDisabled(L("點兩下：挑釁　滾輪：角色大小", "Double-click: taunt   Wheel: size"));
        ImGui.TextDisabled(L("右鍵拖曳：旋轉　Ctrl+滾輪：縮放", "Right-drag: turn   Ctrl+wheel: zoom"));
        ImGui.TextDisabled(L("中鍵或Shift+拖曳：在畫框內移動", "Middle-drag or Shift+drag: move in the frame"));
        ImGui.TextDisabled(L("點其他地方：攻擊　按住W／S：前進／後退", "Click elsewhere: attack   Hold W/S: walk"));
        ImGui.Separator();
        if (pet is not null)
        {
            if (ImGui.MenuItem(L("挑釁", "Taunt"), null, false, pet.Count(PetAction.Taunt) > 0)) pet.Play(PetAction.Taunt);
            if (ImGui.MenuItem(L("普通攻擊", "Attack"), null, false, pet.Count(PetAction.Attack) > 0)) pet.Play(PetAction.Attack);
            if (ImGui.MenuItem(L("必殺技", "Special move"), null, false, pet.Count(PetAction.Special) > 0)) pet.Play(PetAction.Special);
            if (ImGui.MenuItem(L("勝利姿勢", "Win pose"), null, false, pet.Count(PetAction.Win) > 0)) pet.Play(PetAction.Win);
            if (ImGui.MenuItem(L("選擇動作／姿勢…", "Choose a motion / pose..."), null, pet.Pose is not null, !pet.IsLoading))
            {
                _poseWindow = true;
                var lists = pet.MotionLists;
                int li = pet.Pose is { } cur && pet.ListOf(cur) is { } curList ? lists.ToList().IndexOf(curList) : -1;
                _poseList = li >= 0 ? li : 0;
            }
            if (pet.Pose is not null && ImGui.MenuItem(L("取消固定姿勢", "Stop posing"))) ClearPose(pet, ps, save);
            if (ImGui.MenuItem(L("停止動作", "Stop the move"), null, false, pet.IsBusy)) pet.Stop();
            if (ImGui.MenuItem(L("其他角色的招式…", "Other fighters' moves..."), null, false, !pet.IsLoading))
            {
                _guestWindow = true;
                if (_guestFighter <= 0) _guestFighter = app.Character == 1 ? 6 : 1;
            }
            if (pet.IsLoading) ImGui.TextDisabled(L("（動作載入中…）", "(loading motions...)"));
            ImGui.Separator();
            if (ImGui.MenuItem(L("自己隨機做動作", "Act on its own"), null, pet.AutoActions)) { pet.AutoActions = !pet.AutoActions; save(); }
            if (ps.Favorites.Count > 0)
            {
                ImGui.TextDisabled(L($"（只從 {ps.Favorites.Count} 個打星號的動作挑）", $"(picks from the {ps.Favorites.Count} starred moves)"));
                if (ImGui.MenuItem(L("清除所有星號", "Clear all stars"))) { ps.Favorites.Clear(); save(); }
            }
            if (ImGui.BeginMenu(L("隨機動作的停頓", "Rest between random actions")))
            {
                DrawPauseSettings(pet, ps, save);
                ImGui.EndMenu();
            }
            if (ImGui.BeginMenu(L("播放速度", "Playback speed")))
            {
                DrawSpeed(pet, ps, save, 220);
                ImGui.EndMenu();
            }
            if (ImGui.MenuItem(L("回應桌面點擊和按鍵", "React to desktop clicks and keys"), null, ps.DesktopInput)) { ps.DesktopInput = !ps.DesktopInput; save(); }
            // Programs running as administrator (many games and their anti-cheat) hide their input from normal-rights
            // programs, so the pet only reacts inside them when it runs as administrator too
            if (IsElevated) ImGui.TextDisabled(L("（已用系統管理員執行）", "(running as administrator)"));
            else
            {
                if (ImGui.MenuItem(L("以系統管理員重新啟動", "Restart as administrator"))) RestartElevated(window);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(L("用系統管理員執行的遊戲裡，桌寵要用系統管理員執行才偵測得到按鍵和點擊",
                                       "Games running as administrator hide their keys and clicks;\nthe pet sees them only when it runs as administrator too"));
            }
            if (ImGui.MenuItem(L("顯示目前動作名稱", "Show motion names"), null, ps.ShowMotion)) { ps.ShowMotion = !ps.ShowMotion; save(); }
            if (ImGui.MenuItem(L("複製最近的動作名稱", "Copy recent motion names"), null, false, pet.History.Count > 0))
                ImGui.SetClipboardText(string.Join("\r\n", pet.History));
            if (ImGui.MenuItem(L("橫向移動模式", "Side-scrolling mode"), null, ps.StageMode)) { ps.StageMode = !ps.StageMode; save(); }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(L("A／D：左右走　W：跳　S：蹲\n點其他地方：攻擊（蹲下、跳起時會出蹲下、跳躍攻擊）",
                                   "A/D: walk left/right   W: jump   S: crouch\nClick elsewhere: attack (crouching / jumping attacks too)"));
        }
        if (ImGui.MenuItem(L("頭髮／衣服物理", "Hair / cloth physics"), null, app.Physics)) app.Physics = !app.Physics;
        if (ImGui.BeginMenu(L("視角", "View")))
        {
            string[] names = [L("側身", "Profile"), L("斜角", "Three-quarter"), L("遊戲視角", "As in the game")];
            for (int i = 0; i < names.Length; i++)
                if (ImGui.MenuItem(names[i], null, ps.View == i)) { ps.View = i; save(); }
            ImGui.Separator();
            if (ImGui.MenuItem(L("左右翻轉", "Mirror"), null, ps.Flip)) { ps.Flip = !ps.Flip; save(); }
            ImGui.Separator();
            if (ImGui.MenuItem(L("重設旋轉、位置、縮放", "Reset turn, position, zoom"))) { ps.YawOffset = 0; ps.Zoom = 1; ps.PanX = ps.PanY = 0; save(); }
            ImGui.EndMenu();
        }
        if (ImGui.BeginMenu(L("大小", "Size")))
        {
            (string zh, string en, float s)[] sizes = [("小", "Small", 0.6f), ("中", "Medium", 0.8f), ("大", "Large", 1f), ("特大", "Extra large", 1.4f)];
            foreach (var (zh, en, s) in sizes)
                if (ImGui.MenuItem(L(zh, en), null, MathF.Abs(ps.Scale - s) < 0.05f)) resize(s);
            ImGui.EndMenu();
        }
        if (ImGui.BeginMenu(L("畫框大小（被切到時調大）", "Frame size (if cut off)")))
        {
            void Row(string label, string id, float value, float step, Action<float> set)
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(label);
                ImGui.SameLine(70);
                if (ImGui.Button("-##" + id, new Vector2(30, 0))) set(value - step);
                ImGui.SameLine();
                ImGui.TextUnformatted($"{value * 100:0}%");
                ImGui.SameLine(160);
                if (ImGui.Button("+##" + id, new Vector2(30, 0))) set(value + step);
            }
            Row(L("寬度", "Width"), "w", ps.FrameW, 0.1f, v => setFrame(v, ps.FrameH));
            Row(L("高度", "Height"), "h", ps.FrameH, 0.1f, v => setFrame(ps.FrameW, v));
            ImGui.TextDisabled(L("角色大小不變，只改畫框", "The character keeps its size"));
            if (ImGui.MenuItem(L("重設畫框", "Reset frame"))) setFrame(1, 1);
            ImGui.EndMenu();
        }
        ImGui.Separator();
        if (ImGui.MenuItem(L("關閉桌寵", "Close pet"))) window.Close();
        ImGui.EndPopup();
    }

    private static bool _poseWindow;
    private static bool _guestWindow;
    private static int _guestFighter;
    private static string _guestFilter = "";

    /// <summary>
    /// Another fighter's special moves, supers, taunts and win poses, played once on this pet (Zangief throwing a
    /// Hadouken). Only the joint turns are taken, so the body keeps its own build.
    /// </summary>
    private static void DrawGuestWindow(ViewerApp app, PetAnimator pet, PetSettings ps, Action save)
    {
        var io = ImGui.GetIO();
        PlaceToolWindow(io);
        bool open = true;
        bool visible = ImGui.Begin(L("其他角色的招式", "Other fighters' moves") + "##guest", ref open,
            ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings);
        _guestWindow = open;
        if (!visible) { ImGui.End(); return; }
        KeepInside(io);

        var ids = Ui.Loc.FighterIds;
        if (_guestFighter <= 0 || !ids.Contains(_guestFighter)) _guestFighter = ids.FirstOrDefault(i => i != app.Character);
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##fighter", Ui.Loc.Fighter(_guestFighter), ImGuiComboFlags.HeightLarge))
        {
            foreach (int i in ids)
                if (ImGui.Selectable(Ui.Loc.Fighter(i) + (i == app.Character ? L("（自己）", " (itself)") : ""), i == _guestFighter)) _guestFighter = i;
            ImGui.EndCombo();
        }
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##gfilter", L("搜尋招式名稱", "Search"), ref _guestFilter, 64);
        DrawPlaybackRow(pet, ps, save);
        DrawFavoriteNote(ps, save);

        float buttons = ImGui.GetFrameHeightWithSpacing();
        ImGui.BeginChild("##gmoves", new Vector2(0, -buttons), ImGuiChildFlags.Border, ImGuiWindowFlags.None);
        var task = pet.GuestMoves(_guestFighter);
        if (!task.IsCompleted) ImGui.TextDisabled(L("（動作載入中…）", "(loading motions...)"));
        else if (task.IsFaulted || task.Result.Count == 0) ImGui.TextDisabled(L("（這個角色沒有可用的招式）", "(no moves found)"));
        else
        {
            string? group = null;
            foreach (var m in task.Result)
            {
                if (_guestFilter.Length > 0 && !m.Name.Contains(_guestFilter, StringComparison.OrdinalIgnoreCase)) continue;
                if (m.Group != group)
                {
                    group = m.Group;
                    ImGui.SeparatorText(group switch
                    {
                        "Special" => L("必殺技", "Special moves"),
                        "Super" => L("超必殺技", "Super arts"),
                        "Taunt" => L("挑釁", "Taunts"),
                        _ => L("勝利姿勢", "Win poses"),
                    });
                }
                if (StarButton(PetAnimator.GuestKey(m), ps, save)) ImGui.SameLine();
                if (ImGui.Selectable($"{m.Name}  ({m.First.FrameCount:0})##{m.Group}{m.Name}", false))
                {
                    if (pet.Pose is not null) ClearPose(pet, ps, save);
                    pet.PlayGuest(m);
                }
            }
        }
        ImGui.EndChild();

        if (ImGui.Button(L("完成", "Done"))) _guestWindow = false;
        ImGui.SameLine();
        ImGui.TextDisabled(L("點一下招式就會做一次，拖曳標題列可以移動視窗", "Click a move to play it once; drag the title bar to move this window"));
        ImGui.End();
    }
    private static int _poseList;
    private static string _poseFilter = "";

    /// <summary>The motion windows start over the lower half of the frame; after that they can be dragged and resized</summary>
    private static void PlaceToolWindow(ImGuiIOPtr io)
    {
        float h = MathF.Min(io.DisplaySize.Y, MathF.Max(240, io.DisplaySize.Y * 0.5f));
        ImGui.SetNextWindowPos(new Vector2(0, io.DisplaySize.Y - h), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(io.DisplaySize.X, h), ImGuiCond.FirstUseEver);
        float minW = MathF.Min(io.DisplaySize.X, 220 * ImGui.GetFontSize() / 18f), minH = MathF.Min(io.DisplaySize.Y, 160 * ImGui.GetFontSize() / 18f);
        ImGui.SetNextWindowSizeConstraints(new Vector2(minW, minH), Vector2.Max(io.DisplaySize, new Vector2(minW, minH)));
        ImGui.SetNextWindowBgAlpha(0.88f);
    }

    /// <summary>Keeps the title bar inside the frame, so a dragged window can always be grabbed again</summary>
    private static void KeepInside(ImGuiIOPtr io)
    {
        var pos = ImGui.GetWindowPos();
        var size = ImGui.GetWindowSize();
        float grab = MathF.Min(size.X, 60);
        var fixedPos = new Vector2(
            Math.Clamp(pos.X, grab - size.X, MathF.Max(0, io.DisplaySize.X - grab)),
            Math.Clamp(pos.Y, 0, MathF.Max(0, io.DisplaySize.Y - ImGui.GetFrameHeight())));
        if (fixedPos != pos) ImGui.SetWindowPos(fixedPos);
    }

    private static void ApplyPlayback(PetAnimator pet, PetSettings ps)
    {
        ps.Speed = Math.Clamp(ps.Speed, 0.1f, 3f);
        ps.PauseMin = Math.Max(0, ps.PauseMin);
        ps.PauseMax = Math.Max(ps.PauseMin, ps.PauseMax);
        pet.Speed = ps.Speed;
        pet.PauseMin = ps.PauseMin;
        pet.PauseMax = ps.PauseMax;
    }

    /// <summary>Stop button and playback speed, at the top of the motion windows</summary>
    private static void DrawPlaybackRow(PetAnimator pet, PetSettings ps, Action save)
    {
        if (ImGui.Button(L("停止", "Stop")))
        {
            if (pet.Pose is not null) ClearPose(pet, ps, save);
            pet.Stop();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(L("停止目前的動作，回到站姿", "Stop the move playing and go back to the stance"));
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(L("速度", "Speed"));
        ImGui.SameLine();
        DrawSpeed(pet, ps, save, -1);
    }

    private static void DrawSpeed(PetAnimator pet, PetSettings ps, Action save, float width)
    {
        float s = ps.Speed;
        ImGui.SetNextItemWidth(width > 0 ? width * ImGui.GetFontSize() / 18f : width);
        if (ImGui.SliderFloat("##speed", ref s, 0.1f, 3f, "%.2fx", ImGuiSliderFlags.AlwaysClamp)) { ps.Speed = s; ApplyPlayback(pet, ps); }
        if (ImGui.IsItemDeactivatedAfterEdit()) save();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(L("Ctrl+點一下可以直接輸入；1x 是遊戲原速", "Ctrl+click to type a value; 1x is the game's speed"));
        if (width > 0)
        {
            foreach (float v in new[] { 0.25f, 0.5f, 1f, 1.5f, 2f })
            {
                if (v != 0.25f) ImGui.SameLine();
                if (ImGui.SmallButton($"{v:0.##}x")) { ps.Speed = v; ApplyPlayback(pet, ps); save(); }
            }
        }
    }

    /// <summary>Rest after a random action before the next one: a random time between the shortest and the longest</summary>
    private static void DrawPauseSettings(PetAnimator pet, PetSettings ps, Action save)
    {
        float k = ImGui.GetFontSize() / 18f;
        float mn = ps.PauseMin, mx = ps.PauseMax;
        ImGui.SetNextItemWidth(220 * k);
        if (ImGui.DragFloat(L("最短##pmin", "Shortest##pmin"), ref mn, 0.1f, 0f, 600f, L("%.1f 秒", "%.1f s"), ImGuiSliderFlags.AlwaysClamp))
        { ps.PauseMin = mn; if (ps.PauseMax < mn) ps.PauseMax = mn; ApplyPlayback(pet, ps); }
        if (ImGui.IsItemDeactivatedAfterEdit()) save();
        ImGui.SetNextItemWidth(220 * k);
        if (ImGui.DragFloat(L("最長##pmax", "Longest##pmax"), ref mx, 0.1f, 0f, 600f, L("%.1f 秒", "%.1f s"), ImGuiSliderFlags.AlwaysClamp))
        { ps.PauseMax = mx; if (ps.PauseMin > mx) ps.PauseMin = mx; ApplyPlayback(pet, ps); }
        if (ImGui.IsItemDeactivatedAfterEdit()) save();
        ImGui.TextDisabled(L("拖曳或 Ctrl+點一下輸入，最小 0 秒", "Drag, or Ctrl+click to type; 0 s at least"));
        (string zh, string en, float a, float b)[] presets =
            [("不停頓", "No rest", 0, 0), ("短（1～3 秒）", "Short (1-3 s)", 1, 3), ("預設（8～22 秒）", "Default (8-22 s)", 8, 22), ("長（30～60 秒）", "Long (30-60 s)", 30, 60)];
        foreach (var (zh, en, a, b) in presets)
            if (ImGui.MenuItem(L(zh, en), null, ps.PauseMin == a && ps.PauseMax == b)) { ps.PauseMin = a; ps.PauseMax = b; ApplyPlayback(pet, ps); save(); }
    }

    /// <summary>The star in front of a move: starred moves are the only ones random actions pick from. Always true
    /// (the caller puts the move's row on the same line).</summary>
    private static bool StarButton(string key, PetSettings ps, Action save)
    {
        bool on = ps.Favorites.Contains(key);
        ImGui.PushStyleColor(ImGuiCol.Text, on ? 0xFF33CCFF : 0xFF909090);
        ImGui.PushStyleColor(ImGuiCol.Button, 0);
        if (ImGui.SmallButton((on ? (_cjk ? "★" : "*") : (_cjk ? "☆" : "o")) + "##star" + key))
        {
            if (on) ps.Favorites.Remove(key); else ps.Favorites.Add(key);
            save();
        }
        ImGui.PopStyleColor(2);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(on ? L("取消星號", "Unstar") : L("打星號：隨機動作只會從打星號的動作裡挑", "Star: random actions pick only from starred moves"));
        return true;
    }

    /// <summary>How many moves are starred (across fighters), and clearing them</summary>
    private static void DrawFavoriteNote(PetSettings ps, Action save)
    {
        if (ps.Favorites.Count == 0)
        {
            ImGui.TextDisabled(L("點 ☆ 打星號：隨機動作就只會從打星號的動作裡挑（可以混合自己和其他角色的）",
                                 "Star a move: random actions then pick only from starred moves (this fighter's and others' together)"));
            return;
        }
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(new Vector4(1f, 0.8f, 0.2f, 1f), L($"已打星號 {ps.Favorites.Count} 個：隨機動作只從這些裡挑", $"{ps.Favorites.Count} starred: random actions pick only from these"));
        ImGui.SameLine();
        if (ImGui.SmallButton(L("清除所有星號", "Clear all stars"))) { ps.Favorites.Clear(); save(); }
    }

    private static void ClearPose(PetAnimator pet, PetSettings ps, Action save)
    {
        pet.SetPose(null);
        ps.PoseList = ps.PoseClip = "";
        save();
    }

    /// <summary>
    /// The motion list for the pet: every clip of every motion list. Picking one makes it the pet's pose: it loops,
    /// or holds one frame, until "Stop posing"; meanwhile clicks and random actions don't interrupt it.
    /// Fills the lower part of the frame so the character stays visible above it.
    /// </summary>
    private static void DrawPoseWindow(PetAnimator pet, PetSettings ps, Action save)
    {
        var io = ImGui.GetIO();
        PlaceToolWindow(io);
        bool open = true;
        bool visible = ImGui.Begin(L("動作／姿勢", "Motion / pose") + "##pose", ref open,
            ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings);
        _poseWindow = open;
        if (!visible) { ImGui.End(); return; }
        KeepInside(io);

        void Remember()
        {
            if (pet.Pose is not { } c) return;
            ps.PoseList = pet.ListOf(c) ?? "";
            ps.PoseClip = c.Name;
            ps.PoseFrozen = pet.PoseFrozen;
            ps.PoseFrame = pet.PoseFrame;
            save();
        }

        var lists = pet.MotionLists;
        if (lists.Count == 0) { ImGui.TextDisabled(L("（動作載入中…）", "(loading motions...)")); ImGui.End(); return; }
        _poseList = Math.Clamp(_poseList, 0, lists.Count - 1);
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##list", lists[_poseList], ImGuiComboFlags.HeightLarge))
        {
            for (int i = 0; i < lists.Count; i++)
                if (ImGui.Selectable(lists[i], i == _poseList)) _poseList = i;
            ImGui.EndCombo();
        }
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##filter", L("搜尋動作名稱", "Search"), ref _poseFilter, 64);

        bool frozen = pet.PoseFrozen;
        DrawPlaybackRow(pet, ps, save);
        DrawFavoriteNote(ps, save);
        if (ImGui.RadioButton(L("播放（重複）", "Play (loop)"), !frozen)) { pet.PoseFrozen = false; pet.SetPose(pet.Pose); Remember(); }
        ImGui.SameLine();
        if (ImGui.RadioButton(L("停在一格", "Hold one frame"), frozen)) { pet.PoseFrozen = true; pet.SetPose(pet.Pose); Remember(); }
        if (pet.PoseFrozen && pet.Pose is { } held)
        {
            float f = pet.PoseFrame;
            ImGui.SetNextItemWidth(-1);
            if (ImGui.SliderFloat("##frame", ref f, 0, Math.Max(held.FrameCount - 1, 0), L("第 %.0f 格", "frame %.0f"))) pet.PoseFrame = MathF.Round(f);
            if (ImGui.IsItemDeactivatedAfterEdit()) Remember();
        }

        float buttons = ImGui.GetFrameHeightWithSpacing();
        ImGui.BeginChild("##clips", new Vector2(0, -buttons), ImGuiChildFlags.Border, ImGuiWindowFlags.None);
        foreach (var c in pet.ClipsIn(lists[_poseList]))
        {
            if (_poseFilter.Length > 0 && !c.Name.Contains(_poseFilter, StringComparison.OrdinalIgnoreCase)) continue;
            if (StarButton(pet.ClipKey(lists[_poseList], c), ps, save)) ImGui.SameLine();
            if (ImGui.Selectable($"{c.Name}  ({c.FrameCount:0})", pet.Pose == c))
            {
                if (pet.PoseFrozen) pet.PoseFrame = Math.Min(pet.PoseFrame, Math.Max(c.FrameCount - 1, 0));
                pet.SetPose(c);
                Remember();
            }
        }
        ImGui.EndChild();

        if (ImGui.Button(L("取消固定姿勢", "Stop posing"))) ClearPose(pet, ps, save);
        ImGui.SameLine();
        if (ImGui.Button(L("完成", "Done"))) _poseWindow = false;
        ImGui.SameLine();
        ImGui.TextDisabled(L("固定姿勢時點擊不會攻擊", "Clicks don't attack while posing"));
        ImGui.End();
    }

    /// <summary>
    /// Top-left text: the clip playing with its motion list and frame, then the ones before it (dimmer), so a wrong
    /// animation can still be named after it has finished. Drawn on the foreground list: it never takes the mouse.
    /// </summary>
    private static void DrawMotionInfo(PetAnimator pet)
    {
        var dl = ImGui.GetForegroundDrawList();
        float lh = ImGui.GetTextLineHeight();
        var pos = new Vector2(6, 4);
        void Line(string text, uint color)
        {
            var size = ImGui.CalcTextSize(text);
            dl.AddRectFilled(pos - new Vector2(3, 1), pos + size + new Vector2(3, 1), 0xAA000000, 3);
            dl.AddText(pos, color, text);
            pos.Y += lh + 3;
        }
        var src = pet.CurrentSource;
        Line($"{pet.CurrentName}{(src.Length > 0 ? $"  [{src}]" : "")}  {pet.CurrentFrame:0}/{pet.CurrentFrameCount:0}", 0xFFFFFFFF);
        foreach (var h in pet.History.Skip(1).Take(5)) Line(h, 0xFFB0B0B0);
    }

    private static readonly bool IsElevated = OperatingSystem.IsWindows()
        && new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);

    /// <summary>Starts this pet again with administrator rights (Windows asks first), then closes this one.</summary>
    private static void RestartElevated(Silk.NET.Windowing.IWindow window)
    {
        var exe = Environment.ProcessPath;
        if (exe is null) return;
        var args = string.Join(" ", Environment.GetCommandLineArgs().Skip(1).Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        try
        {
            Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory });
            window.Close();
        }
        catch (System.ComponentModel.Win32Exception) { }   // the user said no to the Windows prompt: keep running as is
    }

    /// <summary>Chinese menu text needs a CJK font; only the characters used are baked into the atlas.</summary>
    private static unsafe void ConfigureImGui()
    {
        var io = ImGui.GetIO();
        io.NativePtr->IniFilename = null;
        var fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        var font = new[] { "msjh.ttc", "msyh.ttc", "mingliu.ttc" }.Select(f => Path.Combine(fonts, f)).FirstOrDefault(File.Exists);
        if (font is null) return;
        const string text = "右鍵旋轉縮放或在框內位置重設、載入中…關閉拖曳：移動　點一下攻擊兩挑釁滾輪大小普通必殺技勝利姿勢（動作）自己隨機做頭髮／衣服物理視角側身斜角遊戲左右翻轉中特桌寵畫框被切到時調寬度高重設色不變只改其他地方前進後退回應桌面擊和按住WS橫向模式左右走跳蹲下躍時會出以系統管理員重新啟動已用執行的遊戲裡要才偵測得到鍵顯示目名稱複製最近選擇／姿勢…取消固定搜尋播放重複停在一格第完成時點擊不會起，";
        var builder = new ImFontGlyphRangesBuilderPtr(ImGuiNative.ImFontGlyphRangesBuilder_ImFontGlyphRangesBuilder());
        builder.AddRanges(io.Fonts.GetGlyphRangesDefault());
        builder.AddText(text);
        builder.AddText("其他角色的招式…（自己）（這個角色沒有可用的招式）超必殺技挑釁勝利姿勢點一下招式就會做一次搜尋招式名稱完成");
        builder.AddText(string.Concat(Ui.Loc.FighterIds.Select(Ui.Loc.Fighter)));
        builder.AddText("★☆點打星號就只會從裡挑可以混合和已個清除所有取消這些");
        builder.AddText("停止動作隨機的停頓播放速度目前回到站姿直接輸入是遊戲原最短長秒拖曳或點一下小不停預設～，標題列可以移動視窗");
        builder.BuildRanges(out ImVector ranges);   // kept alive: the atlas is built after this returns
        // The viewer's interface size (Windows' display scaling by default: 150-200 % on 4K screens)
        float ui = Math.Clamp(Ui.ViewerSettings.Load().EffectiveUiScale, 0.75f, 3f);
        io.Fonts.AddFontFromFileTTF(font, MathF.Round(18f * ui), null, ranges.Data);
        _cjk = true;
        ImGui.GetStyle().WindowRounding = 6;
        ImGui.GetStyle().PopupRounding = 6;
        if (ui != 1f) ImGui.GetStyle().ScaleAllSizes(ui);
    }

    // ------------------------------------------------------------------ Win32

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TRANSPARENT = 0x20, WS_EX_LAYERED = 0x80000;
    private const int VK_LBUTTON = 0x01, VK_RBUTTON = 0x02, VK_MBUTTON = 0x04, VK_SHIFT = 0x10, VK_CONTROL = 0x11;

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint hwnd, ref POINT p);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtrRaw(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfoW(uint action, uint param, out RECT rect, uint winIni);
    private static long GetWindowLongPtr(nint hwnd, int index) => GetWindowLongPtrRaw(hwnd, index);

    private const float MinFrameW = 0.5f, MaxFrameW = 3f, MinFrameH = 0.6f, MaxFrameH = 2.5f;

    private static Vector2D<int> WindowSize(PetSettings ps)
    {
        var work = WorkArea();
        int w = (int)(BaseW * ps.Scale * ps.FrameW), h = (int)(BaseH * ps.Scale * ps.FrameH);
        return new Vector2D<int>(Math.Min(w, work.Right - work.Left), Math.Min(h, work.Bottom - work.Top));
    }

    /// <summary>Keeps the whole frame inside the work area (no taskbar) of the monitor it is mostly on.</summary>
    private static Vector2D<int> ClampToScreen(Vector2D<int> pos, Vector2D<int> size)
    {
        var center = new POINT { X = pos.X + size.X / 2, Y = pos.Y + size.Y / 2 };
        var r = WorkArea();
        var mon = MonitorFromPoint(center, 2 /* MONITOR_DEFAULTTONEAREST */);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (mon != 0 && GetMonitorInfoW(mon, ref info)) r = info.rcWork;
        int x = Math.Max(r.Left, Math.Min(pos.X, r.Right - size.X));
        int y = Math.Max(r.Top, Math.Min(pos.Y, r.Bottom - size.Y));
        return new Vector2D<int>(x, y);
    }

    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(POINT pt, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(nint monitor, ref MONITORINFO info);

    private static RECT WorkArea()
    {
        const uint SPI_GETWORKAREA = 0x30;
        return SystemParametersInfoW(SPI_GETWORKAREA, 0, out var r, 0) ? r : new RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
    }
}
