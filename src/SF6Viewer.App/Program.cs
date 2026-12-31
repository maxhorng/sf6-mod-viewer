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
string[] cli = Environment.GetCommandLineArgs().Skip(1).ToArray();
SF6Viewer.App.Ui.CrashGuard.Install(onScreen: cli.Length == 0 || !cli[0].StartsWith("--", StringComparison.Ordinal) || cli[0] is "--editor" || cli[0] is "--pet" && !cli.Contains("--test"));
SF6Viewer.App.Ui.NativeLibs.Load();
SF6Viewer.App.Ui.Dpi.Init();
// Single-file builds can't find the GLFW backends by reflection: register them explicitly
Silk.NET.Windowing.Glfw.GlfwWindowing.RegisterPlatform();
Silk.NET.Input.Glfw.GlfwInput.RegisterPlatform();

if (cli.Length > 0 && cli[0].StartsWith("--", StringComparison.Ordinal) && cli[0] is not "--pet" and not "--editor")
    SF6Viewer.App.Ui.DebugConsole.AttachParentForCli();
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
// --uishot <out.png> [auto|zh|en] [char|motion|look|recolor|tools] (SF6_UI_ERASE=1: the Edit tab in erase mode): the whole window with its UI, offscreen (UI checks)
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

// --realmode-files <character> <costume>: what real mode would write for a costume (tests; SF6_OVERLAY as for --export)
if (cli.Length >= 3 && cli[0] == "--realmode-files")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    if (Environment.GetEnvironmentVariable("SF6_OVERLAY") is { } ovl) vfs.SetOverlay(ovl.Split(';'));
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var r = SF6Viewer.App.RealMode.RealModeFiles.Collect(vfs, int.Parse(cli[1]), int.Parse(cli[2]), _ => false);
    foreach (var (path, data) in r.Files.OrderBy(f => f.Key)) Console.WriteLine($"{data.Length,12:N0} {path}{(vfs.Locate(path) is { } l && vfs.IsModFile(l) ? "  [mod]" : "")}");
    foreach (var (id, list) in r.MotionLists.OrderBy(m => m.Key).Take(12)) Console.WriteLine($"bank {id}: {list}");
    foreach (var note in r.Notes) Console.WriteLine("note: " + note); foreach (var t in r.MissingTextures) Console.WriteLine("missing: " + t); foreach (var t in r.Outdated) Console.WriteLine("outdated: " + t);
    Console.WriteLine($"{r.Scene}: {r.Files.Count} files, {r.Files.Values.Sum(d => (long)d.Length):N0} bytes, {r.ModFiles} from mods, {r.MotionLists.Count} motion lists, {sw.ElapsedMilliseconds} ms");
    return;
}

// --realmode-show <character> <costume> <color> [motionListLabel clip]: opens real mode as the button does (tests; SF6_OVERLAY as for --export)
if (cli.Length >= 4 && cli[0] == "--realmode-show")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    if (Environment.GetEnvironmentVariable("SF6_OVERLAY") is { } ovl) vfs.SetOverlay(ovl.Split(';'));
    int ch = int.Parse(cli[1]), co = int.Parse(cli[2]);
    string? list = null; int motion = 0; SF6Viewer.Formats.Motion.MotionClip? face = SF6Viewer.Formats.Motion.FacialRig.Load(vfs, ch)?.Match(new() { Name = "STD_LOOP" }, 0).clip;
    if (cli.Length > 5)
    {
        var e = SF6Viewer.Formats.Motion.MotionCatalog.Find(vfs, ch).First(m => m.Label.Contains(cli[4], StringComparison.OrdinalIgnoreCase));
        var clip = SF6Viewer.Formats.Motion.MotionCatalog.ReadFighterClips(vfs, ch, e)[int.Parse(cli[5])];
        (list, motion) = (e.Path, clip.MotionId);
        face = SF6Viewer.Formats.Motion.FacialRig.Load(vfs, ch)?.Match(clip, 0).clip;
        Console.WriteLine($"{e.Label}: {clip.Name} = {motion}");
    }
    var sw = System.Diagnostics.Stopwatch.StartNew();
    SF6Viewer.App.RealMode.RealModeHost.Show(root, w => SF6Viewer.App.RealMode.RealModeFiles.Collect(vfs, ch, co, w),
        f => new(f.Scene, ch, co, int.Parse(cli[3]), new(f.BankOf(list), Math.Max(motion, 0), face?.Bank ?? 0, face?.MotionId ?? -1)), s => Console.WriteLine($"{sw.Elapsed.TotalSeconds,5:F1}s {s}"));
    string last = "";
    while (sw.Elapsed.TotalSeconds < 150 && last is not ("shown" or "error"))
    {
        Thread.Sleep(100);
        if (SF6Viewer.App.RealMode.RealModeHost.Status(root) is { } st && st.state != last && (sw.Elapsed.TotalSeconds > 1)) { last = st.state; Console.WriteLine($"{sw.Elapsed.TotalSeconds,5:F1}s {st.state} {st.info}"); }
    }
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
    // SF6_EXPORT_ERASED=<dir>: erased meshes (from SF6_ERASE_DUMP) go in as memory files, like erase mode's export
    var erasedFiles = Environment.GetEnvironmentVariable("SF6_EXPORT_ERASED") is { } erasedDir
        ? Directory.GetFiles(erasedDir, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(erasedDir, f).Replace(Path.DirectorySeparatorChar, '/'), File.ReadAllBytes, StringComparer.OrdinalIgnoreCase)
        : [];
    using var exportVfs = erasedFiles.Count > 0 ? vfs.CreateMemoryView(erasedFiles) : null;
    var res = SF6Viewer.App.Editing.RecolorExporter.Run(new(exportVfs ?? vfs, ch, co, col > 0 ? SF6Viewer.Formats.Rsz.CostumeColorPreset.PresetPath(ch, co, col) : null, edits,
        cli[4], cli.Length > 5 ? cli[5] : "Test Recolor", "tester", "", null, Environment.GetEnvironmentVariable("SF6_EXPORT_ONLY_RECOLOR") is null,
        Environment.GetEnvironmentVariable("SF6_EXPORT_FORMAT") switch { "pak" => SF6Viewer.App.Editing.ExportFormat.Pak, "folder" => SF6Viewer.App.Editing.ExportFormat.Folder, _ => SF6Viewer.App.Editing.ExportFormat.Auto },
        Environment.GetEnvironmentVariable("SF6_EXPORT_SLOT") is { } slot ? int.Parse(slot) : null, store.AllPresetColors(ch, co, modId), HasMeshEdits: erasedFiles.Count > 0,
        Paint: SF6Viewer.App.Editing.PaintStore.Load().All(SF6Viewer.App.Rendering.MaterialEditStore.CostumeKey(ch, co, modId))), s => Console.WriteLine($"[{sw.Elapsed.TotalSeconds:F1}s] {s}"));
    Console.WriteLine(res.Ok ? $"OK {res.ModFolder}" : "FAILED");
    return;
}

// --repair-export <modFolderOrArchive> <outFolder> [all]: Tools > "Repair an older export" (ExportRepair): a "(fixed)" copy if it needs one; all: every mod in the folder
if (cli.Length >= 3 && cli[0] == "--repair-export")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    if (cli.Length > 3 && cli[3] == "all")   // every mod in the folder (Tools > "Repair every mod in a folder")
    {
        var b = SF6Viewer.App.Editing.ExportRepair.RepairAll(vfs, cli[1], cli[2], Console.WriteLine, s => s);
        Console.WriteLine($"checked={b.Checked} repaired={b.Repaired} earlier={b.AlreadyDone} failed={b.Failed}");
        return;
    }
    var res = SF6Viewer.App.Editing.ExportRepair.Repair(vfs, cli[1], cli[2], Console.WriteLine, s => s);
    Console.WriteLine($"repaired={res.Repaired} folder={res.Folder} zip={res.Zip}");
    return;
}

// --fusion-test <character> <costumeA> <costumeB> <outFolder> [characterB]: end-to-end Outfit Fusion + anti-clip + transparency export & reload test
// (characterB: clothes from another fighter; SF6_FUSION_DUMP=<dir> writes the fused files there for --snapshot with SF6_OVERLAY)
if (cli.Length >= 5 && cli[0] == "--fusion-test")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    if (Environment.GetEnvironmentVariable("SF6_OVERLAY") is { } ovl) vfs.SetOverlay(ovl.Split(';'));
    int ch = int.Parse(cli[1]), coA = int.Parse(cli[2]), coB = int.Parse(cli[3]);
    // SF6_FUSION_BMOD=<mod folder> or "installed": Source B is that mod (or the installed game) instead of the vanilla game
    using var vanVfs = Environment.GetEnvironmentVariable("SF6_FUSION_BMOD") is { } bmod
        ? (bmod == "installed" ? vfs.CreateOverlayView(null, vanillaBase: false) : vfs.CreateOverlayView(bmod.Split(';'), vanillaBase: Environment.GetEnvironmentVariable("SF6_FUSION_ADDPIECES") is null)) : vfs.CreateVanillaView();
    // SF6_FUSION_PART=n: another part (0 head, 2 hair); SF6_FUSION_ADDPIECES=1: the "add pieces" preset
    int fusionPart = int.TryParse(Environment.GetEnvironmentVariable("SF6_FUSION_PART"), out var fp) ? fp : 1;
    var pA = SF6Viewer.App.Editing.OutfitFusion.LoadPart(vfs, ch, coA, fusionPart, out var errA) ?? throw new Exception("LoadPart A failed: " + errA);
    int chB = cli.Length >= 6 ? int.Parse(cli[5]) : ch;
    var pB = SF6Viewer.App.Editing.OutfitFusion.LoadPart(vanVfs, chB, coB, fusionPart, out var errB) ?? throw new Exception("LoadPart B failed: " + errB);
    var entries = SF6Viewer.App.Editing.OutfitFusion.CreateDefaultEntries(pA, pB);
    if (Environment.GetEnvironmentVariable("SF6_FUSION_ADDPIECES") is not null) SF6Viewer.App.Editing.OutfitFusion.ApplyPresetAddPieces(entries);
    foreach (var e in entries) Console.WriteLine($"  {(e.IsSecondary ? "B" : "A")} {(e.Included ? "+" : " ")} {e.SourceName} skin={e.IsSkin} hair={e.IsHair} tris={e.TriangleCount}{(e.IsNewPiece ? " NEW" : "")}");
    if (chB != ch || Environment.GetEnvironmentVariable("SF6_FUSION_RT") is not null)
    {
        var rt = SF6Viewer.App.Editing.FusionRetarget.Retarget(pB.Mesh, pA.Mesh, null, pB.Materials.Where(m => m.IsSkin).SelectMany(m => m.SubMeshIndices).ToList(), pA.Materials.Where(m => m.IsSkin).SelectMany(m => m.SubMeshIndices).ToList(), Environment.GetEnvironmentVariable("SF6_FUSION_NOWEIGHTS") is null, SF6Viewer.App.Editing.OutfitFusion.ChainBoneNames(vanVfs, pB));
        Console.WriteLine($"Retarget {chB}->{ch}: shared bones {rt.SharedBones}, source-only {rt.SourceOnlyBones}, body weights on {rt.BodyWeightVertices} vertices");
        foreach (var (name, v) in rt.WeightedBones.Take(25))
            Console.WriteLine($"  {name,-40} {v,6} {(pA.Mesh.Bones.Any(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ? "shared" : "B-only")}");
    }
    if (Environment.GetEnvironmentVariable("SF6_FUSION_NOAC") is null)
        foreach (var e in entries.Where(x => x.Included && !x.IsBodyCollider))
        {
            e.Deform.AutoAntiClip = true;
            e.Deform.InflateMm = float.TryParse(Environment.GetEnvironmentVariable("SF6_FUSION_INFLATE"), out var inf) ? inf : 2.0f;
            if (float.TryParse(Environment.GetEnvironmentVariable("SF6_FUSION_CLEAR"), out var clr)) e.Deform.ClearanceMm = clr;
        }
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var fres = SF6Viewer.App.Editing.OutfitFusion.Build(vfs, vanVfs, ch, coA, pA, pB, entries,
        followBodyWeights: Environment.GetEnvironmentVariable("SF6_FUSION_NOWEIGHTS") is null);
    Console.WriteLine($"Fusion build: ok={fres.Ok} files={fres.MemoryFiles.Count} pushed={fres.TotalPushedVertices} reqSlot={fres.RequiredExportSlot} lockErr={fres.SlotLockError ?? "-"} ({sw.ElapsedMilliseconds}ms)");
    foreach (var w in fres.Warnings) Console.WriteLine("  warn: " + w);
    if (!fres.Ok) return;
    if (Environment.GetEnvironmentVariable("SF6_FUSION_DUMP") is { } dump)
        foreach (var (rel, bytes) in fres.MemoryFiles)
        {
            var dst = Path.Combine(dump, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.WriteAllBytes(dst, bytes);
        }

    using var fusedVfs = vfs.CreateMemoryView(fres.MemoryFiles);
    var fusedModel = SF6Viewer.App.Rendering.ModelLoader.Load(fusedVfs, SF6Viewer.Formats.Vfs.CostumeScanner.Resolve(fusedVfs, ch, coA),
        new HashSet<string>(), SF6Viewer.Formats.Rsz.CostumeColorPreset.PresetPath(ch, coA, 1), readTextures: true);
    Console.WriteLine($"Preview reload: {fusedModel.Parts.Count} parts, {fusedModel.Errors.Count} errors, {fusedModel.Warnings.Count} warnings");
    foreach (var e in fusedModel.Errors) Console.WriteLine("  PREVIEW ERR: " + e);

    // Apply 45% opacity to the first fused Source B clothing material and run full export
    var edits = new Dictionary<string, SF6Viewer.App.Rendering.MaterialEdit>();
    var firstCloth = entries.FirstOrDefault(x => x.Included && x.IsSecondary && !x.IsBodyCollider);
    if (firstCloth is not null && Environment.GetEnvironmentVariable("SF6_FUSION_NAME") is null)   // a named export is a real mod: no test edit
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
        edits, cli[4], Environment.GetEnvironmentVariable("SF6_FUSION_NAME") ?? "Fusion SelfTest", Environment.GetEnvironmentVariable("SF6_FUSION_NAME") is null ? "tester" : "", "", null, IncludeModFiles: true, Format: SF6Viewer.App.Editing.ExportFormat.Folder,
        TargetCostume: fres.RequiredExportSlot is int rs && rs != coA ? rs : null,
        HasFusion: true, FusionRequiredSlot: fres.RequiredExportSlot, FusionSlotLockError: fres.SlotLockError, FusionPartNumber: fusionPart), s => Console.WriteLine($"  [exp] {s}"));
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

// --moves <character>...: the special / super move clip names of fighters (tests)
if (cli.Length >= 2 && cli[0] == "--moves")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    foreach (var a in cli.Skip(1))
    {
        int ch = int.Parse(a);
        foreach (var e in SF6Viewer.Formats.Motion.MotionCatalog.Find(vfs, ch).Where(e => e.Label.StartsWith("specialskill") || e.Label.StartsWith("superarts")))
            Console.WriteLine($"{ch} {e.Label}: " + string.Join(" ", SF6Viewer.Formats.Motion.MotionCatalog.ReadFighterClips(vfs, ch, e).Select(c => c.Name[7..])));
    }
    return;
}

// --partinfo <character> <costume> <part>: a costume part's materials and triangle counts (SF6_OVERLAY=mod folders; tests)
if (cli.Length >= 4 && cli[0] == "--partinfo")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    if (Environment.GetEnvironmentVariable("SF6_OVERLAY") is { } ovl) vfs.SetOverlay(ovl.Split(';'));
    var part = SF6Viewer.App.Editing.OutfitFusion.LoadPart(vfs, int.Parse(cli[1]), int.Parse(cli[2]), int.Parse(cli[3]), out var err);
    if (part is null) { Console.WriteLine("ERROR " + err); return; }
    Console.WriteLine($"{part.MeshPath} official={part.IsOfficialMesh} bones={part.Mesh.Bones.Count}");
    foreach (var m in part.Materials)
    {
        var tex = part.RawMaterials.ElementAtOrDefault(m.MaterialIndex) is { } raw ? string.Join(" ", raw.Textures.Select(t => Path.GetFileName(t.Path))) : "";
        Console.WriteLine($"  [{m.MaterialIndex}] {m.Name}  tris={m.TriangleCount} skin={m.IsSkin} hair={m.IsHair}  {tex}");
    }
    return;
}

// --erase-test <character> <costume> <part> <materialRegex> <outFolder>: erases a part's triangles of the matching
// materials in the mesh file (as the Erase mode's export does) and writes it under outFolder (tests)
if (cli.Length >= 6 && cli[0] == "--erase-test")
{
    var root = SF6Viewer.App.Ui.ViewerSettings.Load().GameRoot;
    using var vfs = SF6Viewer.Formats.Vfs.GameFileSystem.Open(root, SF6Viewer.Formats.Pak.PakKeys.TryLoad(Path.Combine(AppContext.BaseDirectory, "pak_keys.json")));
    int ch = int.Parse(cli[1]), co = int.Parse(cli[2]), part = int.Parse(cli[3]);
    var meshPath = SF6Viewer.Formats.Vfs.CostumeScanner.MeshPath(ch, co, part);
    var bytes = vfs.ReadFile(meshPath) ?? throw new Exception("no mesh " + meshPath);
    var mesh = SF6Viewer.Formats.Mesh.MeshFile.Read(bytes);
    var rx = new System.Text.RegularExpressions.Regex(cli[4], System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    var tris = new List<int>();
    foreach (var sm in mesh.SubMeshes)
        if (rx.IsMatch(mesh.MaterialNames[sm.MaterialIndex]))
            for (int t = sm.IndexStart / 3; t < (sm.IndexStart + sm.IndexCount) / 3; t++) tris.Add(t);
    var res = SF6Viewer.Formats.Mesh.MeshEraser.Apply(bytes, tris);
    Console.WriteLine($"erased LOD0 {res.Lod0Erased}/{tris.Count}, other LOD/shadow triangles {res.OtherErased}, LODs {res.LodCount}, shadow LODs {res.ShadowLodCount} (header {res.ShadowHeader}), size {bytes.Length}->{res.Data.Length}");
    var back = SF6Viewer.Formats.Mesh.MeshFile.Read(res.Data);
    int degenerate = 0;
    for (int t = 0; t < back.Indices.Length / 3; t++) if (back.Indices[t * 3] == back.Indices[t * 3 + 1] && back.Indices[t * 3] == back.Indices[t * 3 + 2]) degenerate++;
    Console.WriteLine($"re-read: {back.Indices.Length / 3} triangles, {degenerate} degenerate, {back.Bones.Count} bones, materials {back.MaterialNames.Count}");
    var dst = Path.Combine(cli[5], meshPath.Replace('/', Path.DirectorySeparatorChar));
    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
    File.WriteAllBytes(dst, res.Data);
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
    Size = WindowSize(!snapshotMode && !uiShot),
    Title = editorMode ? "SF6 Mod Editor" : "SF6 Mod & Costume Viewer",
    API = new GraphicsAPI(ContextAPI.OpenGL, ContextProfile.Core, ContextFlags.ForwardCompatible, Environment.GetEnvironmentVariable("SF6_GUARD_TEST") == "gl" ? new APIVersion(9, 9) : new APIVersion(3, 3)),   // "gl": a driver without it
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
    SF6Viewer.App.Ui.CrashGuard.Stage("window open");
    if (!snapshotMode && !uiShot) SF6Viewer.App.Ui.WindowIcon.Apply(window);
    gl = window.CreateOpenGL();
    SF6Viewer.App.Ui.CrashGuard.Stage($"graphics: {gl.GetStringS(StringName.Renderer)}, {gl.GetStringS(StringName.Version)}");
    input = window.CreateInput();
    var uiSettings = SF6Viewer.App.Ui.ViewerSettings.Load();
    SF6Viewer.App.Ui.Loc.Set(uiShot && cli.Length > 2 ? cli[2] : uiSettings.Language);
    imgui = new ImGuiController(gl, window, input, () => SF6Viewer.App.Ui.Theme.Setup(uiSettings.GameRoot, uiSettings.EffectiveUiScale));
    SF6Viewer.App.Ui.ImGuiKeyGuard.Install(imgui, input);   // unknown keys would otherwise close the program
    app = new ViewerApp(gl, editorStart, editorMode: editorMode || (uiShot && cli.Length > 3 && cli[3] is "mod" or "fusion"));
    if (!snapshotMode && (!uiShot || Environment.GetEnvironmentVariable("SF6_UI_REAL_INSIDE") is not null)) app.WindowHandle = window.Native?.Win32?.Hwnd ?? 0;
    if (uiShot) app.ForceTab = cli.Length > 3 ? cli[3] : "char";
    if (uiShot && Environment.GetEnvironmentVariable("SF6_UI_ERASE") is not null) app.StartEraseModeForTest();
    if (uiShot && Environment.GetEnvironmentVariable("SF6_UI_PAINT") is not null) app.StartPaintModeForTest();
    if (uiShot && Environment.GetEnvironmentVariable("SF6_UI_MULTISLOT") is { } uiSlots) app.MultiSlotForTest(uiSlots);
    if (uiShot && Environment.GetEnvironmentVariable("SF6_UI_SELECT") is { } uiSel) app.SelectMaterialForTest(uiSel);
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
            if (m.IsButtonPressed(MouseButton.Left)) { if (!app.EraseBrushActive) app.Camera.Orbit(d.X, d.Y); }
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
        if (Environment.GetEnvironmentVariable("SF6_ERASE_BRUSH") is { } eraseSpec) { SF6Viewer.App.Rendering.Snapshot.Capture(gl, 1024, 1024, (w, h) => app.RenderScene(w, h), cli[1] + ".before.png"); app.EraseForSnapshot(eraseSpec, 1024, 1024); }
        if (Environment.GetEnvironmentVariable("SF6_BODY_SHAPE") is { } shapeSpec) { SF6Viewer.App.Rendering.Snapshot.Capture(gl, 1024, 1024, (w, h) => app.RenderScene(w, h), cli[1] + ".before.png"); app.BodyShapeForSnapshot(shapeSpec); }
        SF6Viewer.App.Rendering.Snapshot.Capture(gl, 1024, 1024, (w, h) => app.RenderScene(w, h), cli[1]);
        if (Environment.GetEnvironmentVariable("SF6_PAINT_BRUSH") is { } paintSpec)
        {
            foreach (var dab in paintSpec.Split(';')) app.PaintForSnapshot(dab, 1024, 1024);
            SF6Viewer.App.Rendering.Snapshot.Capture(gl, 1024, 1024, (w, h) => app.RenderScene(w, h), cli[1] + ".painted.png");
        }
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
        if (app.IsLoading || ++uiFrames < 30 || !app.RealModeForTest()) { imgui.Render(); app.PlaceRealView(); return; }
        SF6Viewer.App.Rendering.Snapshot.Capture(gl, fb.X, fb.Y, (w, h) => { app.RenderScene(w, h); imgui.Render(); }, cli[1]);
        window.Close();
        return;
    }
    app.RenderScene(fb.X, fb.Y);
    app.DrawUi();
    SF6Viewer.App.Ui.CrashGuard.Started();
    imgui.Render();
    app.PlaceRealView();
};

window.FramebufferResize += size => gl.Viewport(size);
window.Move += _ => app?.PlaceRealView();   // also while the window is being dragged, when nothing is drawn

window.Closing += () =>
{
    app.Dispose();
    imgui.Dispose();
    input.Dispose();
    gl.Dispose();
};

window.Run();

// The window at the screen's scaling (a 4K screen at 150 % gets 2400 x 1350), at most 90 % of the screen; tests: 1600 x 900
static Vector2D<int> WindowSize(bool onScreen)
{
    if (Environment.GetEnvironmentVariable("SF6_UI_SIZE") is { } us && us.Split('x') is [var a, var b] && int.TryParse(a, out int tw) && int.TryParse(b, out int th))
        return new(tw, th);   // tests: a 4K window
    if (!onScreen) return new(1600, 900);
    var st = SF6Viewer.App.Ui.ViewerSettings.Load();
    float s = st.EffectiveUiScale;
    var (sw, sh) = SF6Viewer.App.Ui.Dpi.ScreenSize();
    int w = (int)(1600 * s), h = (int)(900 * s);
    if (sw > 0 && sh > 0) { w = Math.Min(w, (int)(sw * 0.9f)); h = Math.Min(h, (int)(sh * 0.9f)); }
    return new(Math.Max(w, 800), Math.Max(h, 500));
}
