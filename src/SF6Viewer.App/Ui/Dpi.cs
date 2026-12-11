using System.Runtime.InteropServices;

namespace SF6Viewer.App.Ui;

/// <summary>
/// Windows display scaling (100 % on a 1080p screen, often 150-200 % on 4K). GLFW makes the program DPI-aware, so
/// windows are in real pixels and the interface would be tiny on a 4K screen; the default interface size follows this.
/// </summary>
public static partial class Dpi
{
    [LibraryImport("user32.dll")] private static partial nint SetProcessDpiAwarenessContext(nint value);
    [LibraryImport("user32.dll")] private static partial uint GetDpiForSystem();
    [LibraryImport("user32.dll")] private static partial int GetSystemMetrics(int index);

    private static float? _scale;

    /// <summary>Call before any window: real pixels everywhere (what GLFW sets as well), so the numbers below are real</summary>
    public static void Init()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { SetProcessDpiAwarenessContext(-4); } catch { }   // PER_MONITOR_AWARE_V2
    }

    /// <summary>The primary screen's scaling, 1 = 100 % (tests: SF6_UI_DPI=1.5)</summary>
    public static float SystemScale
    {
        get
        {
            if (_scale is { } s) return s;
            if (float.TryParse(Environment.GetEnvironmentVariable("SF6_UI_DPI"), System.Globalization.CultureInfo.InvariantCulture, out var t)) return (_scale = t).Value;
            float v = 1;
            if (OperatingSystem.IsWindows())
                try { uint dpi = GetDpiForSystem(); if (dpi >= 96) v = dpi / 96f; } catch { }
            return (_scale = Math.Clamp(v, 1f, 3f)).Value;
        }
    }

    /// <summary>Primary screen size in real pixels (0 when unknown)</summary>
    public static (int w, int h) ScreenSize()
    {
        if (!OperatingSystem.IsWindows()) return (0, 0);
        try { return (GetSystemMetrics(0), GetSystemMetrics(1)); } catch { return (0, 0); }
    }
}
