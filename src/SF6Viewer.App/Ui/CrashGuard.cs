using System.Text;

namespace SF6Viewer.App.Ui;

/// <summary>
/// Finds the mod behind a crash. While a costume loads (and for its first frames on screen) a marker file next to the
/// program names the costume and every mod file read so far. A clean finish deletes it; if the program dies instead,
/// even in a way no handler can catch, the next start finds the marker, says which mod files were involved and does
/// not open that costume again by itself. Managed crashes also write crash_log.txt.
/// </summary>
public static class CrashGuard
{
    private static readonly object Lock = new();
    private static readonly List<string> _modFiles = [];
    private static string _what = "";
    private static bool _active;

    /// <summary>Only the main viewer window uses the marker (the pet, editor and test runs share the folder)</summary>
    public static bool MarkerEnabled { get; set; }

    private static string MarkerPath => Path.Combine(AppContext.BaseDirectory, "loading_marker.txt");
    public static string LogPath { get; private set; } = Path.Combine(AppContext.BaseDirectory, "crash_log.txt");
    private static string StartLogPath => Path.Combine(AppContext.BaseDirectory, "startup_log.txt");
    private static bool _onScreen, _started;

    /// <summary>Writes crash_log.txt (and keeps the marker) when the program dies from an unhandled exception.</summary>
    /// <param name="onScreen">The user started it (not a test run): a failure shows a message</param>
    public static void Install(bool onScreen)
    {
        _onScreen = onScreen;
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => e.SetObserved();   // a failed background task is not a crash
    }

    /// <summary>How far the start got: startup_log.txt stays behind only when the first picture never came (a graphics
    /// driver that takes the program down leaves no other trace)</summary>
    public static void Stage(string what)
    {
        if (_onScreen && !_started)
            try { File.AppendAllText(StartLogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {Updater.CurrentText}, {Environment.OSVersion.VersionString}: {what}{Environment.NewLine}"); } catch (Exception) { }
    }

    /// <summary>The first picture is on screen</summary>
    public static void Started()
    {
        if (_started) return;
        _started = true;
        if (_onScreen) try { File.Delete(StartLogPath); } catch (Exception) { }
    }

    /// <summary>Why the program couldn't start, in words the user can act on; null for anything else</summary>
    private static string? StartProblem(Exception? ex) => ex switch
    {
        _ when _started => null,
        NativeLibs.BlockedException => Loc.T("Windows or an antivirus program (360, Tencent, Defender...) doesn't let the program use its own files. Allow SF6ModViewer.exe there, or unzip it into another folder (for example D:\\SF6ModViewer), and start it again."),
        Silk.NET.GLFW.GlfwException or PlatformNotSupportedException => Loc.T("The graphics driver doesn't offer OpenGL 3.3. Install the newest driver from NVIDIA, AMD or Intel and restart the PC. (It also doesn't work over some remote desktop connections.)"),
        _ => null,
    };

    /// <summary>Mod files of the costume on screen, for messages (copy)</summary>
    public static List<string> ModFiles { get { lock (Lock) return [.. _modFiles]; } }

    public static void BeginLoad(string what)
    {
        lock (Lock)
        {
            _what = what;
            _modFiles.Clear();
            _active = true;
            WriteMarker();
        }
    }

    /// <summary>Called by the file system for every file that comes from a mod (any thread).</summary>
    public static void NoteModFile(string description)
    {
        lock (Lock)
        {
            if (_modFiles.Contains(description)) return;
            _modFiles.Add(description);
            if (_active && MarkerEnabled)
                try { File.AppendAllText(MarkerPath, description + Environment.NewLine); } catch (Exception) { }
        }
    }

    /// <summary>The costume showed without a problem: no marker any more.</summary>
    public static void EndLoad()
    {
        lock (Lock)
        {
            if (!_active) return;
            _active = false;
            if (MarkerEnabled) try { File.Delete(MarkerPath); } catch (Exception) { }
        }
    }

    private static void WriteMarker()
    {
        if (!MarkerEnabled) return;
        var sb = new StringBuilder();
        sb.AppendLine(_what);
        foreach (var f in _modFiles) sb.AppendLine(f);
        try { File.WriteAllText(MarkerPath, sb.ToString()); } catch (Exception) { }
    }

    /// <summary>
    /// What the last run was loading when it died: the first line names the costume, the rest are its mod files.
    /// Null when the last run ended normally. Reading it removes the marker.
    /// </summary>
    public static string[]? TakePreviousCrash()
    {
        if (!MarkerEnabled) return null;
        try
        {
            if (!File.Exists(MarkerPath)) return null;
            var lines = File.ReadAllLines(MarkerPath).Where(l => l.Length > 0).ToArray();
            File.Delete(MarkerPath);
            return lines.Length > 0 ? lines : null;
        }
        catch (Exception) { return null; }
    }

    private static void Report(Exception? ex)
    {
        string[] files;
        string what;
        lock (Lock) { files = [.. _modFiles]; what = _what; }
        var sb = new StringBuilder();
        sb.AppendLine($"SF6 Mod & Costume Viewer {Updater.CurrentText} crashed at {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Showing: {(what.Length > 0 ? what : "(nothing loaded yet)")}");
        sb.AppendLine(files.Length > 0 ? "Mod files of this costume:" : "No mod files in this costume.");
        foreach (var f in files) sb.AppendLine("  " + f);
        sb.AppendLine();
        sb.AppendLine(ex?.ToString() ?? "(no exception details)");
        try { File.WriteAllText(LogPath, sb.ToString()); }
        catch (Exception)
        {
            // The program's folder can't be written to
            LogPath = Path.Combine(Path.GetTempPath(), "sf6modviewer_crash_log.txt");
            try { File.WriteAllText(LogPath, sb.ToString()); } catch (Exception) { }
        }

        // The next start warns about this costume even when the crash came after loading
        lock (Lock)
        {
            if (MarkerEnabled && what.Length > 0) { _active = true; WriteMarker(); }
        }
        if (!_onScreen) return;
        try { if (!_started) Loc.Set(ViewerSettings.Load().Language); } catch (Exception) { }
        var text = StartProblem(ex) is { } problem
            ? Loc.T("The viewer could not start.") + "\n\n" + problem + "\n\n" + Loc.F("Details were saved to {0}", LogPath)
            : Loc.F("The viewer has to close: {0}\n\nShowing: {1}\n{2}\n\nDetails were saved to {3}", ex?.Message ?? "?", what.Length > 0 ? what : "-",
                files.Length > 0 ? Loc.T("Mod files in this costume:") + "\n" + string.Join("\n", files.Take(10)) : "", LogPath);
        if (Environment.GetEnvironmentVariable("SF6_GUARD_TEST") is not null) { try { File.AppendAllText(LogPath, "\nMessage: " + text); } catch (Exception) { } return; }   // no message box in tests
        const uint error = 0x10, foreground = 0x10000, topmost = 0x40000;
        MessageBoxW(0, text, "SF6 Mod & Costume Viewer", error | foreground | topmost);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int MessageBoxW(nint owner, string text, string caption, uint type);
}
