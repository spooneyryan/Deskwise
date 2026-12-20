using System.Globalization;
using System.Runtime.InteropServices;
using Deskwise.Core.Interop;

namespace Deskwise.Core.Windowing;

/// <summary>
/// Where on its monitor a rule puts a window: "maximized", a named part of the screen ("left", "right-third"…), or
/// "x,y,width,height" in percent of the monitor's work area ("25,0,50,100" is the middle half).
/// </summary>
public static class Placement
{
    public static readonly (string Value, string Label, string Box)[] Presets =
    [
        ("maximized", "Maximized", ""),
        ("left", "Left half", "0,0,50,100"), ("right", "Right half", "50,0,50,100"),
        ("top", "Top half", "0,0,100,50"), ("bottom", "Bottom half", "0,50,100,50"),
        ("left-third", "Left third", "0,0,33.3333,100"), ("middle-third", "Middle third", "33.3333,0,33.3334,100"),
        ("right-third", "Right third", "66.6667,0,33.3333,100"),
        ("left-two-thirds", "Left two thirds", "0,0,66.6667,100"), ("right-two-thirds", "Right two thirds", "33.3333,0,66.6667,100"),
        ("top-left", "Top left quarter", "0,0,50,50"), ("top-right", "Top right quarter", "50,0,50,50"),
        ("bottom-left", "Bottom left quarter", "0,50,50,50"), ("bottom-right", "Bottom right quarter", "50,50,50,50"),
        ("center", "Centred (70% × 80%)", "15,10,70,80"),
    ];

    static string Clean(string spec) => spec.Trim().ToLowerInvariant().Replace(' ', '-').Replace("centre", "center").Replace("maximised", "maximized");

    public static bool IsMaximized(string spec) => Clean(spec) == "maximized";

    /// <summary>The spec as fractions of the work area (left, top, width, height), or null if it isn't one.</summary>
    public static (double X, double Y, double W, double H)? Box(string spec)
    {
        string s = Clean(spec);
        foreach (var p in Presets) if (p.Value == s && p.Box.Length > 0) s = p.Box;
        var parts = s.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 4) return null;
        var n = new double[4];
        for (int i = 0; i < 4; i++)
            if (!double.TryParse(parts[i].TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out n[i])) return null;
        if (n[0] < 0 || n[1] < 0 || n[2] < 5 || n[3] < 5 || n[0] + n[2] > 100.01 || n[1] + n[3] > 100.01) return null;
        return (n[0] / 100, n[1] / 100, n[2] / 100, n[3] / 100);
    }

    public static bool IsValid(string spec) => IsMaximized(spec) || Box(spec) is not null;

    /// <summary>The rectangle the window's visible frame should fill.</summary>
    public static RECT? Resolve(string spec, RECT work)
    {
        if (Box(spec) is not { } b) return null;
        int l = work.Left + (int)Math.Round(work.Width * b.X), t = work.Top + (int)Math.Round(work.Height * b.Y);
        int r = work.Left + (int)Math.Round(work.Width * (b.X + b.W)), btm = work.Top + (int)Math.Round(work.Height * (b.Y + b.H));
        return new RECT(l, t, Math.Min(r, work.Right), Math.Min(btm, work.Bottom));
    }

    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT value, int size);
    const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

    /// <summary>
    /// The window rectangle that makes the visible frame fill <paramref name="frame"/>: Windows gives most windows
    /// invisible borders for resizing, which would otherwise leave gaps.
    /// </summary>
    static RECT Outer(IntPtr hwnd, RECT frame)
    {
        if (!Native.GetWindowRect(hwnd, out var r) || DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out var f, Marshal.SizeOf<RECT>()) != 0) return frame;
        static int M(int v) => Math.Clamp(v, 0, 24);
        return new RECT(frame.Left - M(f.Left - r.Left), frame.Top - M(f.Top - r.Top), frame.Right + M(r.Right - f.Right), frame.Bottom + M(r.Bottom - f.Bottom));
    }

    static bool Near(RECT a, RECT b) =>
        Math.Abs(a.Left - b.Left) <= 2 && Math.Abs(a.Top - b.Top) <= 2 && Math.Abs(a.Right - b.Right) <= 2 && Math.Abs(a.Bottom - b.Bottom) <= 2;

    /// <summary>Puts a window (not minimized) in place on a monitor. Returns false if it was already there or the spec is bad.</summary>
    public static bool Apply(IntPtr hwnd, string spec, MonitorInfo monitor)
    {
        if (Native.IsIconic(hwnd)) return false;
        bool here = Monitors.ForWindow(hwnd)?.Handle == monitor.Handle;
        if (IsMaximized(spec))
        {
            if (Native.IsZoomed(hwnd) && here) return false;
            if (!here) Monitors.MoveWindowTo(hwnd, monitor);
            Native.ShowWindow(hwnd, Native.SW_SHOWMAXIMIZED);
            return true;
        }
        if (Resolve(spec, monitor.WorkArea) is not { } frame) return false;
        bool wasMaximized = Native.IsZoomed(hwnd);
        if (!wasMaximized && Native.GetWindowRect(hwnd, out var now) && Near(now, Outer(hwnd, frame))) return false;
        if (wasMaximized) Native.ShowWindow(hwnd, Native.SW_RESTORE);
        // Twice: a window that lands on a monitor with another scale resizes itself, and its borders change with it.
        for (int pass = 0; pass < 2; pass++)
        {
            var want = Outer(hwnd, frame);
            if (pass > 0 && Native.GetWindowRect(hwnd, out var got) && Near(got, want)) break;
            Native.SetWindowPos(hwnd, IntPtr.Zero, want.Left, want.Top, want.Width, want.Height,
                Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
        }
        return true;
    }

    /// <summary>The visible frame of a window, for the developer test.</summary>
    public static RECT? FrameOf(IntPtr hwnd) =>
        DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out var f, Marshal.SizeOf<RECT>()) == 0 ? f : null;
}
