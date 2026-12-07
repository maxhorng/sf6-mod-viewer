using System.Runtime.InteropServices;
using System.Text;

namespace SF6Viewer.App.Ui;

/// <summary>
/// On-demand Windows debug console. The app builds as WinExe so no black console window pops up for normal users;
/// clicking the "Debug console" button in the Character tab allocates/shows the console on demand, and CLI modes
/// (--snapshot, --physcmp, --check, ...) attach to the parent terminal without spawning a popup window.
/// </summary>
public static class DebugConsole
{
    private const uint AttachParentProcess = 0xFFFFFFFF;
    private const int SwHide = 0;
    private const int SwShow = 5;
    private const uint ScClose = 0xF060;
    private const uint MfByCommand = 0x0000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern IntPtr GetSystemMenu(IntPtr hWnd, bool bRevert);

    [DllImport("user32.dll")]
    private static extern bool DeleteMenu(IntPtr hMenu, uint uPosition, uint uFlags);

    private static readonly object Lock = new();
    private static readonly Queue<string> Buffer = new();
    private const int MaxBuffered = 200;
    private static bool _hasConsole;

    public static bool Visible { get; private set; }

    /// <summary>For CLI subcommands (--snapshot, --physcmp, --check, ...): attach to the caller's terminal when stdout isn't redirected.</summary>
    public static void AttachParentForCli()
    {
        if (Console.IsOutputRedirected || GetConsoleWindow() != IntPtr.Zero) return;
        if (AttachConsole(AttachParentProcess))
        {
            RebindStdIo();
            _hasConsole = true;
        }
    }

    public static void Log(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        lock (Lock)
        {
            if (Buffer.Count >= MaxBuffered) Buffer.Dequeue();
            Buffer.Enqueue(line);
            if (Visible || Console.IsOutputRedirected)
            {
                try { Console.WriteLine(line); } catch { }
            }
        }
    }

    public static void Toggle(Func<IEnumerable<string>>? dumpState = null)
    {
        if (Visible) Hide();
        else Show(dumpState);
    }

    public static void Show(Func<IEnumerable<string>>? dumpState = null)
    {
        lock (Lock)
        {
            var hwnd = GetConsoleWindow();
            bool fresh = false;
            if (hwnd == IntPtr.Zero)
            {
                if (!AllocConsole()) return;
                hwnd = GetConsoleWindow();
                fresh = true;
                _hasConsole = true;
                RebindStdIo();
                try { Console.Title = $"SF6 Mod Viewer {Updater.CurrentText} - Debug"; } catch { }
                // Prevent clicking the console's X button from terminating the whole viewer process
                if (hwnd != IntPtr.Zero)
                {
                    var menu = GetSystemMenu(hwnd, false);
                    if (menu != IntPtr.Zero) DeleteMenu(menu, ScClose, MfByCommand);
                }
            }
            else
            {
                ShowWindow(hwnd, SwShow);
            }
            Visible = true;
            try
            {
                if (fresh)
                {
                    Console.WriteLine($"=== SF6 Mod Viewer {Updater.CurrentText} Debug Console ===");
                    Console.WriteLine("Use the 'Hide debug' button in the viewer to hide this window.");
                    if (Buffer.Count > 0)
                    {
                        Console.WriteLine("--- Recent log ---");
                        foreach (var l in Buffer) Console.WriteLine(l);
                    }
                }
                if (dumpState is not null)
                {
                    Console.WriteLine($"--- Current state ({DateTime.Now:HH:mm:ss}) ---");
                    foreach (var l in dumpState()) Console.WriteLine(l);
                }
            }
            catch { }
        }
    }

    public static void Hide()
    {
        lock (Lock)
        {
            var hwnd = GetConsoleWindow();
            if (hwnd != IntPtr.Zero && _hasConsole) ShowWindow(hwnd, SwHide);
            Visible = false;
        }
    }

    private static void RebindStdIo()
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
            Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });
        }
        catch { }
    }
}
