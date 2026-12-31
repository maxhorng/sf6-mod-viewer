using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SF6Viewer.App.RealMode;

/// <summary>
/// The game's window laid over the viewer's 3D view: without a frame, owned by the viewer's window (it moves, minimizes
/// and stays above it, and has no taskbar button), and transparent for the mouse, so the viewer keeps handling clicks and
/// drags. The game keeps drawing 16:9; the window is as large as needed to cover the view and cut to it with a region,
/// which also leaves out the viewer's own popups. Nothing is hooked or changed inside the game.
/// </summary>
public sealed class GameWindow(nint viewer)
{
    private const int Style = -16, ExStyle = -20, Owner = -8;
    private const long Caption = 0xC00000, SizeFrame = 0x40000, SysMenu = 0x80000, MinMax = 0x30000, Popup = 0x80000000;
    private const long Layered = 0x80000, ClickThrough = 0x20, NoActivate = 0x8000000, ToolWindow = 0x80, AppWindow = 0x40000, TopMost = 8;

    [StructLayout(LayoutKind.Sequential)] public struct Rect(int l, int t, int r, int b) { public int L = l, T = t, R = r, B = b; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    private delegate bool EnumProc(nint hwnd, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc f, nint data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint hwnd, char[] name, int max);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtrW(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern nint SetWindowLongPtrW(nint hwnd, int index, nint value);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect r);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref Point p);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int l, int t, int r, int b);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(nint dst, nint a, nint b, int mode);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint o);

    private nint _game;
    private DateTime _looked;
    private string _cut = "";

    /// <summary>The game's window, with or without a viewer over it (0: none)</summary>
    public static nint Find()
    {
        var pids = new HashSet<uint>();
        foreach (var p in Process.GetProcessesByName(RealModeHost.GameProcess)) { pids.Add((uint)p.Id); p.Dispose(); }
        nint found = 0;
        if (pids.Count > 0)
            EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out var pid);
                if (!pids.Contains(pid)) return true;
                var name = new char[16];
                int n = GetClassNameW(h, name, name.Length);
                if (new string(name, 0, n) != "via") return true;
                found = h;
                return false;
            }, 0);
        return found;
    }

    /// <summary>Asks the game to close; false when it has no window (yet)</summary>
    public static bool Close()
    {
        var h = Find();
        if (h == 0) return false;
        SetWindowLongPtrW(h, Owner, 0);
        return PostMessageW(h, 0x10, 0, 0);   // WM_CLOSE
    }

    /// <summary>The game's window was inside a viewer that no longer runs</summary>
    public static bool Orphaned() => Find() is not 0 and var h && ((long)GetWindowLongPtrW(h, ExStyle) & ClickThrough) != 0 && !IsWindow(GetWindowLongPtrW(h, Owner));

    /// <summary>This viewer has the game's window (another viewer or editor window may have taken it over)</summary>
    public bool Attached => _game != 0 && IsWindow(_game) && GetWindowLongPtrW(_game, Owner) == viewer;

    /// <summary>Takes the game's window as soon as it exists. Invisible until <see cref="Place"/> shows it.</summary>
    public bool Attach()
    {
        if (Attached) return true;
        if ((DateTime.UtcNow - _looked).TotalMilliseconds < 60) return false;
        _looked = DateTime.UtcNow;
        _game = Find();
        if (_game == 0) return false;
        bool front = GetForegroundWindow() == _game;
        _cut = "";
        Cut([], 0, 0);
        long s = GetWindowLongPtrW(_game, Style), x = GetWindowLongPtrW(_game, ExStyle);
        SetWindowLongPtrW(_game, Style, (nint)(s & ~(Caption | SizeFrame | SysMenu | MinMax) | Popup));
        SetWindowLongPtrW(_game, ExStyle, (nint)(x & ~(AppWindow | TopMost) | Layered | ClickThrough | NoActivate | ToolWindow));
        SetLayeredWindowAttributes(_game, 0, 255, 2);
        SetWindowLongPtrW(_game, Owner, viewer);
        SetWindowPos(_game, 0, 0, 0, 0, 0, 0x33);   // frame changed; keeps size, place and focus
        if (front) SetForegroundWindow(viewer);
        return true;
    }

    /// <summary>
    /// Over the part <paramref name="view"/> of the viewer's client area, leaving out <paramref name="holes"/>.
    /// Not visible: the window stays where it is with nothing of it shown (the game goes on drawing).
    /// Returns how much taller the game's picture is than the view (for the camera's angle).
    /// </summary>
    public float Place(Rect view, IReadOnlyList<Rect> holes, bool visible)
    {
        int vw = view.R - view.L, vh = view.B - view.T;
        if (vw < 16 || vh < 16) { Cut([], 0, 0); return 1; }
        // 16:9 and at least as large as the view in both directions
        int h = Math.Max(vh, (vw * 9 + 15) / 16), w = (h * 16 + 8) / 9;
        int dx = (w - vw) / 2, dy = (h - vh) / 2;
        var o = new Point { X = view.L, Y = view.T };
        ClientToScreen(viewer, ref o);
        if (GetWindowRect(_game, out var r) && (r.L != o.X - dx || r.T != o.Y - dy || r.R - r.L != w || r.B - r.T != h))
            SetWindowPos(_game, 0, o.X - dx, o.Y - dy, w, h, 0x4214);   // no z-order change, no focus, not waiting for the game
        if (!visible) Cut([], 0, 0);
        else Cut([new(dx, dy, dx + vw, dy + vh), .. holes.Select(q => new Rect(q.L - view.L + dx, q.T - view.T + dy, q.R - view.L + dx, q.B - view.T + dy))], w, h);
        return h / (float)vh;
    }

    private void Cut(List<Rect> parts, int w, int h)
    {
        var key = $"{w}x{h}:" + string.Join(";", parts.Select(p => $"{p.L},{p.T},{p.R},{p.B}"));
        if (key == _cut) return;
        _cut = key;
        var region = parts.Count == 0 ? CreateRectRgn(0, 0, 0, 0) : CreateRectRgn(parts[0].L, parts[0].T, parts[0].R, parts[0].B);
        foreach (var p in parts.Skip(1))
        {
            var hole = CreateRectRgn(p.L, p.T, p.R, p.B);
            CombineRgn(region, region, hole, 4);   // RGN_DIFF
            DeleteObject(hole);
        }
        if (SetWindowRgn(_game, region, true) == 0) DeleteObject(region);   // else it belongs to the window
    }
}
