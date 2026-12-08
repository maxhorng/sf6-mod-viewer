using System.Numerics;
using ImGuiNET;
using SF6Viewer.App;
using Silk.NET.Input;
using Silk.NET.Maths;
using Silk.NET.OpenGL;
using Silk.NET.OpenGL.Extensions.ImGui;
using Silk.NET.Windowing;

// --snapshot <out.png> <character> <costume> [yawDegrees] [full|head] [color] [motlistLabel clipIndex frame [warmupFrames]]
//   Renders one costume offscreen, saves a PNG, and exits (used for automated render checks; no window appears)
// Single-file builds with IncludeNativeLibrariesForSelfExtract=true extract glfw3.dll and cimgui.dll into
// NATIVE_DLL_SEARCH_DIRECTORIES (%TEMP%\.net\...); register those directories with Silk.NET's path resolver
// BEFORE GlfwWindowing checks whether glfw3 is loadable.
if (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") is string nativeSearchDirs
    && Silk.NET.Core.Loader.PathResolver.Default is Silk.NET.Core.Loader.DefaultPathResolver defaultResolver)
{
    var dirs = nativeSearchDirs.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    defaultResolver.Resolvers.Insert(0, name =>
    {
        var file = Path.GetFileName(name);
        var list = new List<string>(dirs.Length * 2);
        foreach (var d in dirs)
        {
            list.Add(Path.Combine(d, file));
            if (!file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                list.Add(Path.Combine(d, file + ".dll"));
        }
        return list;
    });
}
// Single-file builds can't find the GLFW backends by reflection: register them explicitly
Silk.NET.Windowing.Glfw.GlfwWindowing.RegisterPlatform();
Silk.NET.Input.Glfw.GlfwInput.RegisterPlatform();

string[] cli = Environment.GetCommandLineArgs().Skip(1).ToArray();
if (cli.Length > 0 && cli[0].StartsWith("--", StringComparison.Ordinal) && cli[0] is not "--pet" and not "--editor")
    SF6Viewer.App.Ui.DebugConsole.AttachParentForCli();
SF6Viewer.App.Ui.CrashGuard.Install();
// SF6_TUNE="knob=value;...": physics knobs for tests (see Skeleton.PhysTune)
if (Environment.GetEnvironmentVariable("SF6_TUNE") is { } tune) SF6Viewer.App.Rendering.Skeleton.Tune = new SF6Viewer.App.Rendering.Skeleton.PhysTune().With(tune);

// --update-test [install]: checks GitHub for a newer release (and installs it without restarting), no window
if (cli.Length > 0 && cli[0] == "--update-test")
{
    var us = SF6Viewer.App.Ui.ViewerSettings.Load();
    SF6Viewer.App.Ui.Updater.CleanUp();
    Console.WriteLine($"this version {SF6Viewer.App.Ui.Updater.CurrentText}");
    SF6Viewer.App.Ui.Updater.Check(us, manual: true);
    while (SF6Viewer.App.Ui.Updater.Status == SF6Viewer.App.Ui.Updater.State.Checking) Thread.Sleep(100);
    Console.WriteLine($"{SF6Viewer.App.Ui.Updater.Status} {SF6Viewer.App.Ui.Updater.LatestTag} {SF6Viewer.App.Ui.Updater.Error}");
    if (cli.Length > 1 && cli[1] == "install" && SF6Viewer.App.Ui.Updater.Status == SF6Viewer.App.Ui.Updater.State.Available)
    {
        SF6Viewer.App.Ui.Updater.Install(us, restart: false);
        while (SF6Viewer.App.Ui.Updater.Status is SF6Viewer.App.Ui.Updater.State.Available or SF6Viewer.App.Ui.Updater.State.Downloading or SF6Viewer.App.Ui.Updater.State.Installing) Thread.Sleep(200);
        Console.WriteLine($"{SF6Viewer.App.Ui.Updater.Status} {SF6Viewer.App.Ui.Updater.Error}");
    }
    return;
}
bool snapshotMode = cli.Length >= 4 && cli[0] == "--snapshot";
// --uishot <out.png> [auto|zh|en] [char|motion|look|tools]: the whole window with its UI, offscreen (UI checks)
bool uiShot = cli.Length >= 2 && cli[0] == "--uishot";
// --editor [character costume color]: the mod color editor window (import / recolor / export a mod)
bool editorMode = cli.Length > 0 && cli[0] == "--editor";
(int, int, int)? editorStart = editorMode && cli.Length >= 4 && int.TryParse(cli[1], out var ec) && int.TryParse(cli[2], out var eco) && int.TryParse(cli[3], out var ecl) ? (ec, eco, ecl) : null;

// --check [character]: loads every costume (color 1) without a window and prints the strict-mode errors (CpuModel.Errors)
if (cli.Length > 0 && cli[0] == "--check")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    if (Environment.GetEnvironmentVariable("SF6_OVERLAY") is { } checkOverlay) vfs.SetOverlay(checkOverlay.Split(';'));
    foreach (var (ch, costumes) in SF6Viewer.Formats.Vfs.CostumeScanner.Scan(vfs))
    {
        if (cli.Length > 1 && int.Parse(cli[1]) != ch) continue;
        foreach (int co in costumes)
        {
            var preset = SF6Viewer.Formats.Rsz.CostumeColorPreset.Available(vfs, ch, co).Contains(1) ? SF6Viewer.Formats.Rsz.CostumeColorPreset.PresetPath(ch, co, 1) : null;
            var m = SF6Viewer.App.Rendering.ModelLoader.Load(vfs, SF6Viewer.Formats.Vfs.CostumeScanner.Resolve(vfs, ch, co), new HashSet<string>(), preset);
            Console.WriteLine($"esf{ch:000} {co:000}: {m.Errors.Count} errors, {m.Warnings.Count} warnings");
            foreach (var e in m.Errors) Console.WriteLine("    " + e);
        }
    }
    return;
}

// --physcmp <character> <costume> <capturePrefix> [csvOut]: drives the costume's skeleton with a game capture
// (tools/reframework/sf6viewer_capture.lua) and prints how far the viewer's physics bones are from the game's
if (cli.Length >= 4 && cli[0] == "--physcmp")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    int ch = int.Parse(cli[1]), co = int.Parse(cli[2]);
    var m = SF6Viewer.App.Rendering.ModelLoader.Load(vfs, SF6Viewer.Formats.Vfs.CostumeScanner.Resolve(vfs, ch, co), new HashSet<string>(), null, readTextures: false);
    var sk = new SF6Viewer.App.Rendering.Skeleton();
    foreach (var p in m.Parts.OrderBy(p => p.Label.StartsWith("01") ? 0 : 1)) sk.Add(p.Mesh);
    foreach (var p in m.Parts) if (p.Chain is not null) sk.Chains.Add(p.Chain);
    sk.AttachSimulatedBones();
    Console.WriteLine($"esf{ch:000} {co:000}: parts {string.Join(", ", m.Parts.Select(p => p.Label + (p.Chain is null ? "" : " (chain)")))}");
    var cap = SF6Viewer.App.Rendering.PhysicsCapture.Load(cli[3], $"esf{ch:000}v00", sk.Names);
    float amount = Environment.GetEnvironmentVariable("SF6_PHYS_AMOUNT") is { } am ? float.Parse(am, System.Globalization.CultureInfo.InvariantCulture) : 1f;
    // SF6_SWEEP=file: one knob set per line (see Skeleton.PhysTune), one result line each
    if (Environment.GetEnvironmentVariable("SF6_SWEEP") is { } sweep)
        SF6Viewer.App.Rendering.PhysicsCompare.Sweep(sk, cap, File.ReadAllLines(sweep).Where(l => !l.StartsWith('#')));
    else
        SF6Viewer.App.Rendering.PhysicsCompare.Run(sk, cap, cli.Length > 4 ? cli[4] : null, amount);
    return;
}

// --physinfo <character> <costume>: what the physics simulates for a costume (SF6_DEBUG_SIM=1 adds the Havok/cloth groups)
if (cli.Length >= 3 && cli[0] == "--physinfo")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    int ch = int.Parse(cli[1]), co = int.Parse(cli[2]);
    var m = SF6Viewer.App.Rendering.ModelLoader.Load(vfs, SF6Viewer.Formats.Vfs.CostumeScanner.Resolve(vfs, ch, co), new HashSet<string>(), null, readTextures: false);
    foreach (var p in m.Parts) Console.WriteLine($"part {p.Label}: {p.MeshPath} chain {p.ChainPath ?? "-"} ({(p.Location is { } l && vfs.IsModFile(l) ? "mod" : "game")})");
    var sk = new SF6Viewer.App.Rendering.Skeleton();
    foreach (var p in m.Parts.OrderBy(p => p.Label.StartsWith("01") ? 0 : 1)) sk.Add(p.Mesh);
    foreach (var p in m.Parts) if (p.Chain is not null) sk.Chains.Add(p.Chain);
    sk.AttachSimulatedBones();
    foreach (var line in sk.PhysicsReport()) Console.WriteLine(line);
    return;
}

// --physfit <listFile> [startKnobs]: fits the physics knobs to several captures; each line of the list: character costume capturePrefix
if (cli.Length >= 2 && cli[0] == "--physfit")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    var sets = new List<(string, SF6Viewer.App.Rendering.Skeleton, SF6Viewer.App.Rendering.PhysicsCapture)>();
    foreach (var line in File.ReadAllLines(cli[1]).Where(l => l.Trim().Length > 0 && !l.StartsWith('#')))
    {
        var f = line.Split(' ', 3);
        int ch = int.Parse(f[0]), co = int.Parse(f[1]);
        var m = SF6Viewer.App.Rendering.ModelLoader.Load(vfs, SF6Viewer.Formats.Vfs.CostumeScanner.Resolve(vfs, ch, co), new HashSet<string>(), null, readTextures: false);
        var sk = new SF6Viewer.App.Rendering.Skeleton();
        foreach (var p in m.Parts.OrderBy(p => p.Label.StartsWith("01") ? 0 : 1)) sk.Add(p.Mesh);
        foreach (var p in m.Parts) if (p.Chain is not null) sk.Chains.Add(p.Chain);
        sk.AttachSimulatedBones();
        sets.Add(($"esf{ch:000} {co:000} {Path.GetFileName(f[2])}", sk, SF6Viewer.App.Rendering.PhysicsCapture.Load(f[2], $"esf{ch:000}v00", sk.Names)));
    }
    var knobs = (Environment.GetEnvironmentVariable("SF6_KNOBS") ?? "DampAdd:0.05:0:0.6,Carry:0.2:0:1,LimitScale:0.2:0.2:1.5,SpringAdd:0.02:0:0.3,GravScale:0.2:0:2,HavokKeep:0.05:0.3:0.99,HavokPull:0.01:0:0.3,HavokMax:15:10:120,ClothKeep:0.05:0.3:0.99")
        .Split(',').Select(k => k.Split(':')).Select(k => (k[0], float.Parse(k[1], System.Globalization.CultureInfo.InvariantCulture), float.Parse(k[2], System.Globalization.CultureInfo.InvariantCulture), float.Parse(k[3], System.Globalization.CultureInfo.InvariantCulture))).ToArray();
    SF6Viewer.App.Rendering.PhysicsCompare.Fit(sets, cli.Length > 2 ? cli[2] : "", knobs, int.Parse(Environment.GetEnvironmentVariable("SF6_ROUNDS") ?? "8"));
    return;
}

// --export <character> <costume> <color> <outFolder> [modName]: exports the saved recolor of a costume as a mod (tests;
// SF6_EXPORT_SLOT=n: to costume slot n)
if (cli.Length >= 5 && cli[0] == "--export")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    if (Environment.GetEnvironmentVariable("SF6_OVERLAY") is { } ovl) vfs.SetOverlay(ovl.Split(';'));
    int ch = int.Parse(cli[1]), co = int.Parse(cli[2]), col = int.Parse(cli[3]);
    var store = SF6Viewer.App.Rendering.MaterialEditStore.Load(true);
    var parts = SF6Viewer.Formats.Vfs.CostumeScanner.Resolve(vfs, ch, co);
    var modId = SF6Viewer.App.Rendering.MaterialEditStore.ModFingerprint(vfs, parts);
    if (modId is not null && !store.HasEdits(ch, co, modId)) modId = null;
    var edits = store.For(SF6Viewer.App.Rendering.MaterialEditStore.CostumeKey(ch, co, modId));
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var res = SF6Viewer.App.Editing.RecolorExporter.Run(new(vfs, ch, co, col > 0 ? SF6Viewer.Formats.Rsz.CostumeColorPreset.PresetPath(ch, co, col) : null, edits,
        cli[4], cli.Length > 5 ? cli[5] : "Test Recolor", "tester", "", null, Environment.GetEnvironmentVariable("SF6_EXPORT_ONLY_RECOLOR") is null,
        Environment.GetEnvironmentVariable("SF6_EXPORT_FORMAT") switch { "pak" => SF6Viewer.App.Editing.ExportFormat.Pak, "folder" => SF6Viewer.App.Editing.ExportFormat.Folder, _ => SF6Viewer.App.Editing.ExportFormat.Auto },
        Environment.GetEnvironmentVariable("SF6_EXPORT_SLOT") is { } slot ? int.Parse(slot) : null, store.AllPresetColors(ch, co, modId)), s => Console.WriteLine($"[{sw.Elapsed.TotalSeconds:F1}s] {s}"));
    Console.WriteLine(res.Ok ? $"OK {res.ModFolder}" : "FAILED");
    return;
}

// --fusion-test <character> <costumeA> <costumeB> <outFolder>: end-to-end Outfit Fusion + anti-clip + transparency export & reload test
if (cli.Length >= 5 && cli[0] == "--fusion-test")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    if (Environment.GetEnvironmentVariable("SF6_OVERLAY") is { } ovl) vfs.SetOverlay(ovl.Split(';'));
    int ch = int.Parse(cli[1]), coA = int.Parse(cli[2]), coB = int.Parse(cli[3]);
    using var vanVfs = vfs.CreateVanillaView();
    var pA = SF6Viewer.App.Editing.OutfitFusion.LoadPart(vfs, ch, coA, 1, out var errA) ?? throw new Exception("LoadPart A failed: " + errA);
    var pB = SF6Viewer.App.Editing.OutfitFusion.LoadPart(vanVfs, ch, coB, 1, out var errB) ?? throw new Exception("LoadPart B failed: " + errB);
    var entries = SF6Viewer.App.Editing.OutfitFusion.CreateDefaultEntries(pA, pB);
    foreach (var e in entries.Where(x => x.Included && !x.IsBodyCollider))
    {
        e.Deform.AutoAntiClip = true;
        e.Deform.InflateMm = 2.0f;
    }
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var fres = SF6Viewer.App.Editing.OutfitFusion.Build(vfs, vanVfs, ch, coA, pA, pB, entries);
    Console.WriteLine($"Fusion build: ok={fres.Ok} files={fres.MemoryFiles.Count} pushed={fres.TotalPushedVertices} reqSlot={fres.RequiredExportSlot} lockErr={fres.SlotLockError ?? "-"} ({sw.ElapsedMilliseconds}ms)");
    foreach (var w in fres.Warnings) Console.WriteLine("  warn: " + w);
    if (!fres.Ok) return;

    using var fusedVfs = vfs.CreateMemoryView(fres.MemoryFiles);
    var fusedModel = SF6Viewer.App.Rendering.ModelLoader.Load(fusedVfs, SF6Viewer.Formats.Vfs.CostumeScanner.Resolve(fusedVfs, ch, coA),
        new HashSet<string>(), SF6Viewer.Formats.Rsz.CostumeColorPreset.PresetPath(ch, coA, 1), readTextures: true);
    Console.WriteLine($"Preview reload: {fusedModel.Parts.Count} parts, {fusedModel.Errors.Count} errors, {fusedModel.Warnings.Count} warnings");
    foreach (var e in fusedModel.Errors) Console.WriteLine("  PREVIEW ERR: " + e);

    // Apply 45% opacity to the first fused Source B clothing material and run full export
    var edits = new Dictionary<string, SF6Viewer.App.Rendering.MaterialEdit>();
    var firstCloth = entries.FirstOrDefault(x => x.Included && x.IsSecondary && !x.IsBodyCollider);
    if (firstCloth is not null)
    {
        edits[SF6Viewer.App.Rendering.MaterialEditStore.MaterialKey("01 Body", firstCloth.OutputName)] = new()
        {
            Enabled = true,
            Amount = 0f,
            Opacity = 0.45f,
        };
        Console.WriteLine($"Testing 45% BlueNoise opacity on fused cloth: {firstCloth.OutputName}");
    }
    int verifySlot = fres.RequiredExportSlot ?? coA;
    var expRes = SF6Viewer.App.Editing.RecolorExporter.Run(new(fusedVfs, ch, coA, SF6Viewer.Formats.Rsz.CostumeColorPreset.PresetPath(ch, coA, 1),
        edits, cli[4], "Fusion SelfTest", "tester", "", null, IncludeModFiles: true, Format: SF6Viewer.App.Editing.ExportFormat.Folder,
        TargetCostume: fres.RequiredExportSlot is int rs && rs != coA ? rs : null,
        HasFusion: true, FusionRequiredSlot: fres.RequiredExportSlot, FusionSlotLockError: fres.SlotLockError, FusionPartNumber: 1), s => Console.WriteLine($"  [exp] {s}"));
    Console.WriteLine(expRes.Ok ? $"EXPORT OK (slot {verifySlot}): {expRes.ModFolder}" : "EXPORT FAILED");
    if (expRes.Ok && expRes.ModFolder is not null)
    {
        using var verifyVfs = vfs.CreateOverlayView([expRes.ModFolder], vanillaBase: true);
        var back = SF6Viewer.App.Rendering.ModelLoader.Load(verifyVfs, SF6Viewer.Formats.Vfs.CostumeScanner.Resolve(verifyVfs, ch, verifySlot),
            new HashSet<string>(), SF6Viewer.Formats.Rsz.CostumeColorPreset.PresetPath(ch, verifySlot, 1), readTextures: true);
        Console.WriteLine($"Exported mod reload (slot {verifySlot}): {back.Parts.Count} parts, {back.Errors.Count} errors, {back.Warnings.Count} warnings");
        foreach (var e in back.Errors) Console.WriteLine("  RELOAD ERR: " + e);
        var bodyPart = back.Parts.FirstOrDefault(p => p.Label == "01 Body");
        if (bodyPart is not null)
            foreach (var m in bodyPart.Materials)
                Console.WriteLine($"  mat {m.Name,-30} surface={m.Surface} alphaTest={m.AlphaTest} twoSided={m.TwoSided} atos={m.AtosKey is not null}");
    }
    return;
}

// --physfiles <character> <costume>...: the costumes' cloth / joint driver files (tests)
if (cli.Length >= 3 && cli[0] == "--physfiles")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    if (Environment.GetEnvironmentVariable("SF6_OVERLAY") is { } ovl) vfs.SetOverlay(ovl.Split(';'));
    int ch = int.Parse(cli[1]);
    foreach (var c in cli.Skip(2))
    {
        Console.WriteLine($"== {ch:000}/{int.Parse(c):000}");
        foreach (var f in SF6Viewer.App.Editing.RecolorExporter.PhysicsFiles(vfs, ch, int.Parse(c)))
            Console.WriteLine($"  {f}  {(vfs.Locate(f) is { } l && vfs.IsModFile(l) ? "(mod)" : "")}");
    }
    return;
}

// --pet [character costume color]: desktop pet window (see PetHost)
if (cli.Length > 0 && cli[0] == "--pet") { SF6Viewer.App.DesktopPet.PetHost.Run(cli); return; }

// Only the main viewer window keeps the "what was loading" marker (it remembers the costume that crashed it)
SF6Viewer.App.Ui.CrashGuard.MarkerEnabled = (!snapshotMode && !uiShot && !editorMode) || Environment.GetEnvironmentVariable("SF6_GUARD_TEST") is not null;

var options = WindowOptions.Default with
{
    IsVisible = !snapshotMode && !uiShot,
    Size = new Vector2D<int>(1600, 900),
    Title = editorMode ? "SF6 Mod Editor" : "SF6 Mod & Costume Viewer",
    API = new GraphicsAPI(ContextAPI.OpenGL, ContextProfile.Core, ContextFlags.ForwardCompatible, new APIVersion(3, 3)),
    Samples = 4,
};

using var window = Window.Create(options);
GL gl = null!;
IInputContext input = null!;
ImGuiController imgui = null!;
ViewerApp app = null!;
Vector2? lastMouse = null;

window.Load += () =>
{
    if (!snapshotMode && !uiShot) SF6Viewer.App.Ui.WindowIcon.Apply(window);
    gl = window.CreateOpenGL();
    input = window.CreateInput();
    var uiSettings = SF6Viewer.App.Ui.ViewerSettings.Load();
    SF6Viewer.App.Ui.Loc.Set(uiShot && cli.Length > 2 ? cli[2] : uiSettings.Language);
    imgui = new ImGuiController(gl, window, input, () => SF6Viewer.App.Ui.Theme.Setup(uiSettings.GameRoot));
    app = new ViewerApp(gl, editorStart, editorMode: editorMode || (uiShot && cli.Length > 3 && cli[3] is "mod" or "fusion"));
    if (uiShot) app.ForceTab = cli.Length > 3 ? cli[3] : "char";
    // SF6_UPDATE_PREVIEW: --uishot with the "update available" window (needs a build with an older -p:Version)
    if (uiShot && Environment.GetEnvironmentVariable("SF6_UPDATE_PREVIEW") is not null)
    {
        SF6Viewer.App.Ui.Updater.Check(app.Settings, manual: true);
        while (SF6Viewer.App.Ui.Updater.Status == SF6Viewer.App.Ui.Updater.State.Checking) Thread.Sleep(100);
    }
    // Updates: only the main viewer window looks (not the editor, pet or test runs)
    if (!snapshotMode && !uiShot && !editorMode)
    {
        SF6Viewer.App.Ui.Updater.CleanUp();
        if (app.Settings.CheckUpdates) SF6Viewer.App.Ui.Updater.Check(app.Settings, manual: false);
    }

    var keyboard = input.Keyboards.FirstOrDefault();
    if (keyboard is not null) app.GetClipboard = () => keyboard.ClipboardText;

    foreach (var kb in input.Keyboards)
        kb.KeyDown += (k, key, _) =>
        {
            if (key == Key.F5) app.Reload();

            // Silk.NET's ImGuiController doesn't connect the clipboard, so handle Ctrl+V here
            bool ctrl = k.IsKeyPressed(Key.ControlLeft) || k.IsKeyPressed(Key.ControlRight);
            if (ctrl && key == Key.V && ImGui.GetIO().WantTextInput)
            {
                var text = k.ClipboardText;
                if (!string.IsNullOrEmpty(text))
                    ImGui.GetIO().AddInputCharactersUTF8(text.ReplaceLineEndings("").Trim());
            }
        };

    foreach (var mouse in input.Mice)
    {
        mouse.MouseMove += (m, pos) =>
        {
            var prev = lastMouse ?? pos;
            lastMouse = pos;
            if (ImGui.GetIO().WantCaptureMouse) return;
            var d = pos - prev;
            if (m.IsButtonPressed(MouseButton.Left)) app.Camera.Orbit(d.X, d.Y);
            else if (m.IsButtonPressed(MouseButton.Right) || m.IsButtonPressed(MouseButton.Middle)) app.Camera.Pan(d.X, d.Y);
        };
        mouse.Scroll += (_, wheel) =>
        {
            if (!ImGui.GetIO().WantCaptureMouse) app.Camera.Zoom(wheel.Y);
        };
    }
};

int snapStage = 0, uiFrames = 0;
window.Render += dt =>
{
    if (snapshotMode)
    {
        // Wait for the startup load, switch to the requested costume, wait again, then capture
        app.Update();
        if (app.IsLoading) return;
        if (snapStage == 0) { app.SelectCostume(int.Parse(cli[2]), int.Parse(cli[3]), cli.Length > 6 ? int.Parse(cli[6]) : 1); snapStage = 1; return; }
        if (cli.Length > 7) app.SetAnimationForSnapshot(cli[7], cli.Length > 8 ? int.Parse(cli[8]) : 0, cli.Length > 9 ? float.Parse(cli[9]) : 0f);
        if (cli.Length > 10) app.WarmUpForSnapshot(int.Parse(cli[10]));
        app.FrameForSnapshot(cli.Length > 4 ? float.Parse(cli[4]) : 0f, cli.Length > 5 ? cli[5] : "full");
        SF6Viewer.App.Rendering.Snapshot.Capture(gl, 1024, 1024, (w, h) => app.RenderScene(w, h), cli[1]);
        Console.WriteLine(app.Status);
        foreach (var w in app.Warnings) Console.WriteLine("  warning: " + w);
        window.Close();
        return;
    }

    imgui.Update((float)dt);
    var fb = window.FramebufferSize;
    if (uiShot)
    {
        app.Update();
        app.DrawUi();
        if (app.IsLoading || ++uiFrames < 30) { imgui.Render(); return; }
        SF6Viewer.App.Rendering.Snapshot.Capture(gl, fb.X, fb.Y, (w, h) => { app.RenderScene(w, h); imgui.Render(); }, cli[1]);
        window.Close();
        return;
    }
    app.RenderScene(fb.X, fb.Y);
    app.DrawUi();
    imgui.Render();
};

window.FramebufferResize += size => gl.Viewport(size);

window.Closing += () =>
{
    app.Dispose();
    imgui.Dispose();
    input.Dispose();
    gl.Dispose();
};

window.Run();
