using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SF6Viewer.App.Ui;
using SF6Viewer.Formats.Vfs;

namespace SF6Viewer.App.RealMode;

/// <summary>What to show: a scene of the game (one costume), its color (1 = first) and the move</summary>
public sealed record RealModeView(string Scene, int Character, int Costume, int Color, RealModeMove Move);
/// <summary>A body clip and the facial clip with it, as bank and number (FaceMotion -1: the face keeps still)</summary>
public sealed record RealModeMove(uint Bank, int Motion, uint FaceBank, int FaceMotion);

/// <summary>
/// Real mode: the game itself shows the costume. The game is started through Steam with REFramework (the usual mod loader)
/// and a small script that puts just the fighter in front of the camera instead of the title screen; no stage, no menus,
/// no match. The files go into the game folder as loose files, listed in <see cref="RealModeManifest"/> first; when the
/// game closes, a helper process removes everything and puts back what was there.
/// </summary>
public static class RealModeHost
{
    internal const string GameProcess = "StreetFighter6";
    private const string AppId = "1364780", CleanerMutex = "SF6MV_RealModeCleaner", WorkMutex = "SF6MV_RealModeWork";
    private const string Script = "reframework/autorun/sf6mv_real.lua", RequestFile = "reframework/data/sf6mv_request.json", StatusFile = "reframework/data/sf6mv_status.json";
    private const string Config = "re2_fw_config.txt", Loader = "dinput8.dll";
    /// <summary>Files REFramework or the game's start writes next to the game</summary>
    private const string MotionFile = "reframework/data/sf6mv_motion.json", CameraFile = "reframework/data/sf6mv_camera.json", GameConfig = "config.ini";
    private static readonly string[] SideFiles = [Config, "re2_framework_log.txt", "re2_framework_log.prev.txt", "ref_ui.ini", "ref_dropdown_status.ini", "reframework_accessed_files.txt", "reframework_crash.dmp", "reframework_loose_files.txt"];
    private static readonly string[] LoaderFolders = ["reframework", "reframework/autorun", "reframework/data", "reframework/data/reframework", "reframework/data/reframework/data", "reframework/fonts", "reframework/plugins"];

    private static string CacheDir => Path.Combine(AppContext.BaseDirectory, "realmode");
    private static string CachedLoader => Path.Combine(CacheDir, Loader);

    public static bool GameRunning
    {
        get
        {
            var ps = Process.GetProcessesByName(GameProcess);
            foreach (var p in ps) p.Dispose();
            return ps.Length > 0;
        }
    }

    /// <summary>The game is running with real mode's files in it</summary>
    public static bool Active(string root) => File.Exists(RealModeManifest.FilePath(root)) && GameRunning;

    /// <summary>REFramework must be downloaded first (asked once): neither the game folder nor the viewer has it</summary>
    public static bool NeedsDownload(string root) => !File.Exists(Path.Combine(root, Loader)) && !File.Exists(CachedLoader);

    // ------------------------------------------------------------------ showing a costume

    /// <summary>Writes the files and tells the game to show them; starts the game when it isn't running. Throws with a readable message.</summary>
    public static void Show(string root, Func<Func<string, bool>, RealModeFiles> collect, Func<RealModeFiles, RealModeView> view, Action<string> progress)
    {
        using var work = new Mutex(false, WorkMutex);
        Take(work);
        try
        {
            bool running = GameRunning;
            var m = RealModeManifest.Load(root);
            if (running && m is null) throw new InvalidOperationException(Loc.T("Street Fighter 6 is already running. Close it first, then start the in-game view again."));
            if (!running)
            {
                if (m is not null && !Clean(root)) throw new IOException(Loc.T("Files of the last in-game view couldn't be removed from the game folder. Close programs that use them and try again."));
                PrepareLoader(root, progress);
                m = Install(root);
                // The game needs about 10 s until it can show something: the costume is read and written meanwhile
                try
                {
                    SharedWrite(RealModeManifest.Full(root, RequestFile), Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() })));
                    StartCleaner(root);
                    StartGame(root);
                }
                catch { Clean(root); throw; }
            }
            try
            {
                progress(Loc.T("Reading the costume..."));
                var files = collect(p => m!.Find(p) is not null);
                foreach (var n in files.Notes) progress(n);
                progress(Loc.T("Writing the files..."));
                Sync(root, m!, files.Files);
                WriteRequest(root, view(files));
            }
            catch when (!running) { CloseGame(); throw; }   // the helper cleans when it is gone
        }
        finally { work.ReleaseMutex(); }
    }

    /// <summary>Straight from its folder when Steam is running (about 2 s sooner), else through Steam, which starts first</summary>
    private static void StartGame(string root)
    {
        var steam = Process.GetProcessesByName("steam");
        foreach (var p in steam) p.Dispose();
        if (steam.Length > 0 && Environment.GetEnvironmentVariable("SF6_REAL_STEAM") is null)
            try
            {
                foreach (var v in new[] { "SteamAppId", "SteamGameId" }) Environment.SetEnvironmentVariable(v, AppId.ToString());   // passed on to the game
                Process.Start(new ProcessStartInfo(Path.Combine(root, GameProcess + ".exe")) { UseShellExecute = true, WorkingDirectory = root })?.Dispose();
                return;
            }
            catch (System.ComponentModel.Win32Exception) { }
        Process.Start(new ProcessStartInfo($"steam://rungameid/{AppId}") { UseShellExecute = true });
    }

    private static void Take(Mutex m) { try { m.WaitOne(); } catch (AbandonedMutexException) { } }

    /// <summary>What the game was asked for last (see <see cref="ShowsLastRequest"/>)</summary>
    public static string LastRequest { get; private set; } = "";

    public static void WriteRequest(string root, RealModeView v)
    {
        var f = RealModeManifest.Full(root, RequestFile);
        LastRequest = DateTime.UtcNow.Ticks.ToString();
        var json = JsonSerializer.Serialize(new { id = LastRequest, time = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), scene = v.Scene, character = v.Character, costume = v.Costume, color = v.Color, bank = v.Move.Bank, motion = v.Move.Motion, face_bank = v.Move.FaceBank, face_motion = v.Move.FaceMotion });
        SharedWrite(f + ".tmp", Encoding.UTF8.GetBytes(json));
        Retry(() => File.Move(f + ".tmp", f, true));
    }

    public static void WriteMotion(string root, RealModeMove m)
    {
        var f = RealModeManifest.Full(root, MotionFile);
        SharedWrite(f + ".tmp", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { id = DateTime.UtcNow.Ticks.ToString(), bank = m.Bank, motion = m.Motion, face_bank = m.FaceBank, face_motion = m.FaceMotion })));
        Retry(() => File.Move(f + ".tmp", f, true));
    }

    /// <summary>The costume asked for last is on screen (not the one before it)</summary>
    public static bool ShowsLastRequest(string root)
    {
        try
        {
            using var fs = new FileStream(RealModeManifest.Full(root, StatusFile), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            return doc.RootElement.GetProperty("state").GetString() == "shown" && doc.RootElement.TryGetProperty("id", out var i) && i.ToString() == LastRequest;
        }
        catch { return false; }
    }

    /// <summary>The script's state ("waiting", "loading", "shown", "error", ...) and its text</summary>
    public static (string state, string info)? Status(string root)
    {
        try
        {
            using var fs = new FileStream(RealModeManifest.Full(root, StatusFile), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            return (doc.RootElement.GetProperty("state").GetString() ?? "", doc.RootElement.TryGetProperty("info", out var i) ? i.ToString() : "");
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ files in the game folder

    private static RealModeManifest Install(string root)
    {
        bool looseFirst;
        try { looseFirst = File.ReadLines(Path.Combine(root, Config)).Any(l => l.Replace(" ", "").Equals("LooseFileLoader_Enabled=true", StringComparison.OrdinalIgnoreCase)); }
        catch (IOException) { looseFirst = false; }
        var m = new RealModeManifest { LooseFirst = looseFirst };
        foreach (var d in LoaderFolders) if (!Directory.Exists(RealModeManifest.Full(root, d))) m.Folders.Add(d);
        if (!File.Exists(Path.Combine(root, Loader))) m.Add(new() { Path = Loader });
        foreach (var f in SideFiles) m.Add(new() { Path = f, Always = true, HadFile = File.Exists(Path.Combine(root, f)) });
        // The user's own scripts rest while real mode runs (they'd draw over the picture or change the scene)
        var auto = RealModeManifest.Full(root, "reframework/autorun");
        var scripts = Directory.Exists(auto) ? Directory.GetFiles(auto, "*.lua").Select(f => "reframework/autorun/" + Path.GetFileName(f)).Where(f => !f.Equals(Script, StringComparison.OrdinalIgnoreCase)).ToList() : [];
        foreach (var f in scripts) m.Add(new() { Path = f, Always = true, HadFile = true });
        foreach (var f in new[] { Script, RequestFile, StatusFile, MotionFile, CameraFile, CameraFile + ".tmp" }) m.Add(new() { Path = f, Always = true });
        // Exclusive fullscreen can't be shown inside another window: borderless for this run
        var display = File.Exists(Path.Combine(root, GameConfig)) ? File.ReadAllText(Path.Combine(root, GameConfig)) : "";
        var windowed = System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(display, @"(?m)^WindowMode=(?!Borderless|Normal)[^\r\n]*", "WindowMode=Borderless"), @"(?mi)^FullScreenMode=true", "FullScreenMode=false");
        if (windowed != display) m.Add(new() { Path = GameConfig, Always = true, HadFile = true });
        m.Save(root);   // listed first, then changed: an interruption at any point can be undone

        foreach (var d in LoaderFolders) Directory.CreateDirectory(RealModeManifest.Full(root, d));
        foreach (var f in SideFiles.Where(f => m.Find(f)!.HadFile)) { Backup(root, f); File.Copy(Path.Combine(root, f), RealModeManifest.BackupPath(root, f), true); }
        foreach (var f in scripts) { Backup(root, f); File.Move(RealModeManifest.Full(root, f), RealModeManifest.BackupPath(root, f), true); }
        if (windowed != display) { Backup(root, GameConfig); File.Copy(Path.Combine(root, GameConfig), RealModeManifest.BackupPath(root, GameConfig), true); File.WriteAllText(Path.Combine(root, GameConfig), windowed); }
        if (m.Find(Loader) is { } le) Write(root, le, File.ReadAllBytes(CachedLoader));
        using (var s = typeof(RealModeHost).Assembly.GetManifestResourceStream("sf6mv_real.lua")!)
        using (var o = File.Create(RealModeManifest.Full(root, Script))) s.CopyTo(o);

        var set = new Dictionary<string, string>
        {
            ["LooseFileLoader_Enabled"] = "true", ["REFrameworkConfig_MenuOpen"] = "false", ["REFrameworkConfig_RememberMenuState"] = "true",
            ["Camera_Enabled"] = "false", ["FreeCam_Enabled"] = "false", ["GameObjectsDisplay_Enabled"] = "false", ["ChainViewer_Enabled"] = "false", ["Graphics_DisableGUI"] = "false",
        };
        var cfg = Path.Combine(root, Config);
        var lines = (File.Exists(cfg) ? File.ReadAllLines(cfg) : []).Where(l => !set.ContainsKey(l.Split('=')[0].Trim())).Concat(set.Select(k => $"{k.Key}={k.Value}")).Order(StringComparer.Ordinal);
        File.WriteAllLines(cfg, lines);
        m.Save(root);
        return m;
    }

    private static void Backup(string root, string rel) => Directory.CreateDirectory(Path.GetDirectoryName(RealModeManifest.BackupPath(root, rel))!);

    private static void Sync(string root, RealModeManifest m, Dictionary<string, byte[]> files)
    {
        var todo = new List<(RealModeManifest.Entry e, byte[] data)>();
        var aside = new List<RealModeManifest.Entry>();   // the user's own files, moved out of the way first
        foreach (var (path, data) in files)
        {
            var full = RealModeManifest.Full(root, path);
            bool exists = File.Exists(full);
            if (exists && new FileInfo(full).Length == data.Length && SharedRead(full).AsSpan().SequenceEqual(data)) continue;
            var e = m.Find(path);
            if (e is null)
            {
                e = m.Add(new() { Path = path, HadFile = exists });
                if (exists) aside.Add(e);
                for (var d = Path.GetDirectoryName(path)!.Replace('\\', '/'); d.Length > 0 && !Directory.Exists(RealModeManifest.Full(root, d)); d = Path.GetDirectoryName(d)!.Replace('\\', '/'))
                    if (!m.Folders.Contains(d, StringComparer.OrdinalIgnoreCase)) m.Folders.Add(d);
            }
            else if (exists && (e.WrittenUtc != default ? !RealModeManifest.IsOurs(root, e) : e.HadFile && !File.Exists(RealModeManifest.BackupPath(root, path))))
            {
                e.HadFile = true;   // a mod manager wrote it meanwhile, or the last try stopped before moving it
                aside.Add(e);
            }
            e.WrittenUtc = default;
            todo.Add((e, data));
        }
        if (todo.Count == 0) return;
        long need = todo.Sum(t => (long)t.data.Length), free = new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace;
        if (free < need + (1L << 30)) throw new IOException(Loc.T("Not enough free space on the game's drive"));
        m.Save(root);
        foreach (var e in aside) { Backup(root, e.Path); Retry(() => File.Move(RealModeManifest.Full(root, e.Path), RealModeManifest.BackupPath(root, e.Path), true)); }
        foreach (var (e, data) in todo) Write(root, e, data);
        m.Save(root);
    }

    private static void Write(string root, RealModeManifest.Entry e, byte[] data)
    {
        var full = RealModeManifest.Full(root, e.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        SharedWrite(full, data);
        var f = new FileInfo(full);
        e.Length = f.Length; e.WrittenUtc = f.LastWriteTimeUtc;
    }

    private static byte[] SharedRead(string file)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var b = new byte[fs.Length]; fs.ReadExactly(b); return b;
    }

    private static void SharedWrite(string file, byte[] data) => Retry(() => File.WriteAllBytes(file, data));

    /// <summary>The game or a virus scanner may hold a file for a moment</summary>
    private static void Retry(Action a)
    {
        for (int i = 0; ; i++)
            try { a(); return; }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && i < 40) { Thread.Sleep(50); }
    }

    /// <summary>Takes everything of real mode out of the game folder and puts the user's files back; false = something is left (tried again next time)</summary>
    public static bool Clean(string root)
    {
        if (RealModeManifest.Load(root) is not { } m) return true;
        if (GameRunning) return false;
        var left = new List<RealModeManifest.Entry>();
        foreach (var e in m.Entries)
        {
            string full = RealModeManifest.Full(root, e.Path), backup = RealModeManifest.BackupPath(root, e.Path);
            try
            {
                bool saved = e.HadFile && File.Exists(backup);
                bool ours = e.Always || (e.WrittenUtc == default ? !e.HadFile || saved : RealModeManifest.IsOurs(root, e));
                if (!ours) continue;   // changed or removed by a mod manager while real mode ran: its state stands (a set-aside copy stays in our folder)
                if (saved) { Directory.CreateDirectory(Path.GetDirectoryName(full)!); File.Move(backup, full, true); }
                else if (!e.HadFile && File.Exists(full)) File.Delete(full);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { left.Add(e); }
        }
        foreach (var d in m.Folders.OrderByDescending(d => d.Length)) RemoveEmpty(RealModeManifest.Full(root, d));
        if (left.Count > 0) { m.Entries = left; m.Save(root); return false; }
        File.Delete(RealModeManifest.FilePath(root));
        var own = RealModeManifest.Dir(root);
        foreach (var d in Directory.GetDirectories(own, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length)) RemoveEmpty(d);
        RemoveEmpty(own);
        try { Directory.Delete(Path.Combine(Path.GetTempPath(), "sf6mv_realmode_helper"), true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return true;
    }

    private static void RemoveEmpty(string dir)
    {
        try { if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ------------------------------------------------------------------ helper process

    private static void StartCleaner(string root)
    {
        var exe = Environment.ProcessPath!;
        var args = new List<string>();
        // It runs as long as the game: from a copy of the few files it needs, so the viewer can be rebuilt meanwhile
        // (a single-file release has nothing to copy, and its update renames the running file)
        var lib = Path.Combine(AppContext.BaseDirectory, "SF6Viewer.App.dll");
        if (File.Exists(lib))
        {
            var dir = Path.Combine(Path.GetTempPath(), "sf6mv_realmode_helper");
            try
            {
                Directory.CreateDirectory(dir);
                foreach (var f in new[] { "SF6Viewer.App.exe", "SF6Viewer.App.dll", "SF6Viewer.Formats.dll", "SF6Viewer.App.runtimeconfig.json" })
                    File.Copy(Path.Combine(AppContext.BaseDirectory, f), Path.Combine(dir, f), true);
                exe = Path.Combine(dir, "SF6Viewer.App.exe");
            }
            catch (IOException) { if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) args.Add(lib); }
        }
        args.Add("--realmode-clean");
        args.Add(root);
        Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Path.GetDirectoryName(exe)! });
    }

    /// <summary>--realmode-clean &lt;game folder&gt;: runs before the program's own start, whose libraries the helper's folder doesn't have</summary>
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void HelperStart()
    {
        if (Environment.GetCommandLineArgs() is not [_, "--realmode-clean", var root, ..]) return;
        try { RunCleaner(root); } catch (Exception) { /* the viewer's next start cleans */ }
        Environment.Exit(0);
    }

    /// <summary>--realmode-clean: waits for the game to close (or for it not to start at all), then cleans</summary>
    public static void RunCleaner(string root)
    {
        using var only = new Mutex(false, CleanerMutex);
        try { if (!only.WaitOne(0)) return; } catch (AbandonedMutexException) { }
        try
        {
            // Steam may update the game or ask something first; the script does nothing outside a fresh start, so waiting is harmless
            var until = DateTime.UtcNow.AddMinutes(5);
            while (!GameRunning && DateTime.UtcNow < until) Thread.Sleep(1000);
            for (int quiet = 0, lost = 0; quiet < 3;)
            {
                Thread.Sleep(1000);
                quiet = GameRunning ? 0 : quiet + 1;
                // The viewer around it is gone (it crashed): nobody could click or close the game's window any more
                lost = GameWindow.Orphaned() ? lost + 1 : 0;
                if (lost >= 3) { GameWindow.Close(); lost = -10; }
            }
            using var work = new Mutex(false, WorkMutex);
            for (int i = 0; i < 30; i++)
            {
                Take(work);
                try { if (Clean(root)) return; } finally { work.ReleaseMutex(); }
                Thread.Sleep(2000);
                if (GameRunning) { while (GameRunning) Thread.Sleep(1000); }
            }
        }
        finally { only.ReleaseMutex(); }
    }

    /// <summary>At the viewer's start: what an interrupted run left (the PC was switched off, ...)</summary>
    public static void CleanLeftovers(string root)
    {
        if (!File.Exists(RealModeManifest.FilePath(root)) || GameRunning) return;
        using (var cleaner = new Mutex(false, CleanerMutex))
        {
            try { if (!cleaner.WaitOne(0)) return; } catch (AbandonedMutexException) { }
            cleaner.ReleaseMutex();
        }
        using var work = new Mutex(false, WorkMutex);
        Take(work);
        try { Clean(root); } finally { work.ReleaseMutex(); }
    }

    public static void CloseGame()
    {
        if (GameWindow.Close()) return;
        foreach (var p in Process.GetProcessesByName(GameProcess)) { try { p.Kill(); } catch { } p.Dispose(); }
    }

    /// <summary>The viewer's camera for the game's picture (never written: the game window's own mouse control)</summary>
    public static bool WriteCamera(string root, float yaw, float pitch, float distance, System.Numerics.Vector3 target, float fovDegrees)
    {
        var f = RealModeManifest.Full(root, CameraFile);
        try
        {
            File.WriteAllText(f + ".tmp", JsonSerializer.Serialize(new { yaw, pitch, dist = distance, x = target.X, y = target.Y, z = target.Z, fov = fovDegrees }));
            File.Move(f + ".tmp", f, true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }   // the game is reading it: again with the next frame
    }

    // ------------------------------------------------------------------ REFramework

    private static void PrepareLoader(string root, Action<string> progress)
    {
        var own = Path.Combine(root, Loader);
        if (File.Exists(own))
        {
            // Another program's dinput8.dll can't run the script
            if (File.ReadAllBytes(own).AsSpan().IndexOf("REFramework"u8) < 0) throw new InvalidOperationException(Loc.T("The game folder has a dinput8.dll that isn't REFramework, so the in-game view can't start. Move it away and try again."));
            return;
        }
        // A game update usually needs a newer REFramework
        var exe = Path.Combine(root, "StreetFighter6.exe");
        bool have = File.Exists(CachedLoader);
        if (have && (!File.Exists(exe) || File.GetLastWriteTimeUtc(exe) < File.GetLastWriteTimeUtc(CachedLoader))) return;
        progress(Loc.T("Downloading REFramework..."));
        try { Download().GetAwaiter().GetResult(); }
        catch (Exception e) when (have) { progress(Loc.F("REFramework couldn't be updated ({0}); the version already here is used", e.Message)); }
        catch (Exception e) { throw new IOException(Loc.F("REFramework couldn't be downloaded: {0}", e.Message)); }
    }

    /// <summary>The newest official build from GitHub, checked against the checksum GitHub lists; only dinput8.dll is taken from it</summary>
    private static async Task Download()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SF6ModViewer", Updater.Current.ToString()));
        using var doc = JsonDocument.Parse(await http.GetStringAsync("https://api.github.com/repos/praydog/REFramework-nightly/releases/latest"));
        JsonElement? pick = null;
        foreach (var a in doc.RootElement.GetProperty("assets").EnumerateArray())
            if (a.GetProperty("name").GetString() is { } n && (n.Equals("REFramework.zip", StringComparison.OrdinalIgnoreCase) || (pick is null && n.Equals("SF6.zip", StringComparison.OrdinalIgnoreCase)))) pick = a;
        if (pick is not { } asset) throw new InvalidDataException(Loc.T("no REFramework file in the newest release"));
        var data = await http.GetByteArrayAsync(asset.GetProperty("browser_download_url").GetString());
        if (!asset.TryGetProperty("digest", out var dg) || dg.GetString() is not { } digest || digest != "sha256:" + Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant())
            throw new InvalidDataException(Loc.T("the download is damaged (checksum differs)"));
        using var zip = new ZipArchive(new MemoryStream(data));
        var entry = zip.Entries.FirstOrDefault(e => e.Name.Equals(Loader, StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidDataException(Loc.T("no REFramework file in the newest release"));
        Directory.CreateDirectory(CacheDir);
        var tmp = CachedLoader + ".tmp";
        entry.ExtractToFile(tmp, true);
        File.SetLastWriteTimeUtc(tmp, DateTime.UtcNow);
        File.Move(tmp, CachedLoader, true);
    }
}
