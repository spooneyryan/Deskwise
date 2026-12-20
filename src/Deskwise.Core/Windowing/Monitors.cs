using Deskwise.Core.Interop;

namespace Deskwise.Core.Windowing;

public sealed record MonitorInfo(int Number, IntPtr Handle, string DeviceName, RECT Bounds, RECT WorkArea, bool IsPrimary)
{
    public override string ToString() => $"#{Number} {DeviceName} {Bounds}{(IsPrimary ? " primary" : "")}";

    /// <summary>"DISPLAY2": the device name without Windows' "\\.\" in front, which is how names are kept.</summary>
    public string ShortName => DeviceName.TrimStart('\\', '.');
    /// <summary>The name you gave it, if any.</summary>
    public string? Name => Monitors.NameOf(this);
    /// <summary>Its name, or "Monitor 2".</summary>
    public string Title => Name ?? $"Monitor {Number}";
    /// <summary>For the activity log: "monitor 2", or "monitor 2 (Touch)".</summary>
    public string LogName => Name is null ? $"monitor {Number}" : $"monitor {Number} ({Name})";

    /// <summary>"Touch (monitor 2): 1024×600" or "Monitor 1: 5120×1440, primary", with <paramref name="name"/> in place of the saved one.</summary>
    public string Describe(string? name) =>
        (string.IsNullOrWhiteSpace(name) ? $"Monitor {Number}" : $"{name.Trim()} (monitor {Number})")
        + $": {Bounds.Width}×{Bounds.Height}{(IsPrimary ? ", primary" : "")}";
    public string Describe() => Describe(Name);
}

public static class Monitors
{
    static Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The names you gave monitors, by device ("DISPLAY2" → "Touch"), from the config's "monitorNames".</summary>
    public static void SetNames(IReadOnlyDictionary<string, string>? names)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (device, name) in names ?? new Dictionary<string, string>())
            if (!string.IsNullOrWhiteSpace(name)) map[device.Trim().TrimStart('\\', '.')] = name.Trim();
        _names = map;
    }

    public static string? NameOf(MonitorInfo m) => _names.GetValueOrDefault(m.ShortName);

    /// <summary>Words that already mean something where a monitor is named, so a monitor can't be called them.</summary>
    public static readonly string[] Reserved = ["primary", "secondary", "mouse", "cursor", "active", "focus", "off", "browser", "all", "each", "one"];

    /// <summary>
    /// All monitors, numbered from 1: the primary monitor is always 1, the rest follow left to right, then top to bottom.
    /// Windows' own display numbers can change after driver updates, so rules can also name a monitor by device name.
    /// </summary>
    public static List<MonitorInfo> GetAll()
    {
        var raw = new List<(IntPtr h, MONITORINFOEX mi)>();
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr hdc, ref RECT rc, IntPtr data) =>
        {
            var mi = new MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFOEX>() };
            if (Native.GetMonitorInfo(h, ref mi)) raw.Add((h, mi));
            return true;
        }, IntPtr.Zero);

        return raw
            .OrderByDescending(m => (m.mi.dwFlags & 1) != 0)
            .ThenBy(m => m.mi.rcMonitor.Left)
            .ThenBy(m => m.mi.rcMonitor.Top)
            .Select((m, i) => new MonitorInfo(i + 1, m.h, m.mi.szDevice, m.mi.rcMonitor, m.mi.rcWork, (m.mi.dwFlags & 1) != 0))
            .ToList();
    }

    /// <summary>The monitor a window is on; for a minimized window, the one it goes back to when restored.</summary>
    public static MonitorInfo? ForWindow(IntPtr hwnd, IReadOnlyList<MonitorInfo>? all = null)
    {
        all ??= GetAll();
        IntPtr h;
        if (Native.IsIconic(hwnd) && GetRestoredRect(hwnd, all) is { } rect)
            h = Native.MonitorFromRect(ref rect, Native.MONITOR_DEFAULTTONEAREST);
        else
            h = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
        return all.FirstOrDefault(m => m.Handle == h);
    }

    /// <summary>
    /// Where a window sits when restored, in screen coordinates. Windows keeps this in "workspace" coordinates,
    /// which are offset by the primary monitor's taskbar when it is on the left or top.
    /// </summary>
    static RECT? GetRestoredRect(IntPtr hwnd, IReadOnlyList<MonitorInfo> all)
    {
        var wp = new WINDOWPLACEMENT { length = System.Runtime.InteropServices.Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!Native.GetWindowPlacement(hwnd, ref wp)) return null;
        var (dx, dy) = WorkspaceOffset(all);
        var r = wp.rcNormalPosition;
        return new RECT(r.Left + dx, r.Top + dy, r.Right + dx, r.Bottom + dy);
    }

    static (int dx, int dy) WorkspaceOffset(IReadOnlyList<MonitorInfo> all) =>
        all.FirstOrDefault(m => m.IsPrimary) is { } p ? (p.WorkArea.Left - p.Bounds.Left, p.WorkArea.Top - p.Bounds.Top) : (0, 0);

    /// <summary>Resolves "primary", "secondary", a number ("2"), a name you gave it ("Touch") or a device name ("\\.\DISPLAY2").</summary>
    public static MonitorInfo? Resolve(string spec, IReadOnlyList<MonitorInfo>? all = null)
    {
        all ??= GetAll();
        if (spec.Equals("primary", StringComparison.OrdinalIgnoreCase)) return all.FirstOrDefault(m => m.IsPrimary);
        if (spec.Equals("secondary", StringComparison.OrdinalIgnoreCase)) return all.FirstOrDefault(m => !m.IsPrimary);
        if (int.TryParse(spec, out int n)) return all.FirstOrDefault(m => m.Number == n);
        if (all.FirstOrDefault(m => m.Name?.Equals(spec.Trim(), StringComparison.OrdinalIgnoreCase) == true) is { } named) return named;
        return all.FirstOrDefault(m => m.DeviceName.Equals(spec, StringComparison.OrdinalIgnoreCase)
                                    || m.DeviceName.EndsWith(spec, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Moves a window onto another monitor, keeping its relative position, clamped to the new work area.
    /// A maximized window is restored, moved, and maximized again so it maximizes on the new monitor.
    /// Minimized windows are left alone (the caller can retry when they are restored), unless
    /// <paramref name="evenIfMinimized"/>: then the window stays minimized and is restored onto the new monitor.
    /// </summary>
    public static bool MoveWindowTo(IntPtr hwnd, MonitorInfo target, bool evenIfMinimized = false)
    {
        if (Native.IsIconic(hwnd))
            return evenIfMinimized && MoveMinimized(hwnd, target);
        var from = ForWindow(hwnd);
        if (from is null || from.Handle == target.Handle) return false;

        bool wasMaximized = Native.IsZoomed(hwnd);
        if (wasMaximized) Native.ShowWindow(hwnd, Native.SW_RESTORE);
        if (!Native.GetWindowRect(hwnd, out var r)) return false;

        var fw = from.WorkArea; var tw = target.WorkArea;
        int width = Math.Min(r.Width, tw.Width), height = Math.Min(r.Height, tw.Height);
        double fx = fw.Width > r.Width ? (double)(r.Left - fw.Left) / (fw.Width - r.Width) : 0;
        double fy = fw.Height > r.Height ? (double)(r.Top - fw.Top) / (fw.Height - r.Height) : 0;
        int newLeft = tw.Left + (int)(Math.Clamp(fx, 0, 1) * (tw.Width - width));
        int newTop = tw.Top + (int)(Math.Clamp(fy, 0, 1) * (tw.Height - height));

        Native.SetWindowPos(hwnd, IntPtr.Zero, newLeft, newTop, width, height,
            Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
        if (wasMaximized) Native.ShowWindow(hwnd, Native.SW_SHOWMAXIMIZED);
        return true;
    }

    static bool MoveMinimized(IntPtr hwnd, MonitorInfo target)
    {
        var all = GetAll();
        var from = ForWindow(hwnd, all);
        if (from is null || from.Handle == target.Handle) return false;
        var wp = new WINDOWPLACEMENT { length = System.Runtime.InteropServices.Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!Native.GetWindowPlacement(hwnd, ref wp)) return false;
        var (dx, dy) = WorkspaceOffset(all);
        var r = wp.rcNormalPosition;
        r = new RECT(r.Left + dx, r.Top + dy, r.Right + dx, r.Bottom + dy);

        var fw = from.WorkArea; var tw = target.WorkArea;
        int width = Math.Min(r.Width, tw.Width), height = Math.Min(r.Height, tw.Height);
        double fx = fw.Width > r.Width ? (double)(r.Left - fw.Left) / (fw.Width - r.Width) : 0;
        double fy = fw.Height > r.Height ? (double)(r.Top - fw.Top) / (fw.Height - r.Height) : 0;
        int left = tw.Left + (int)(Math.Clamp(fx, 0, 1) * (tw.Width - width)) - dx;
        int top = tw.Top + (int)(Math.Clamp(fy, 0, 1) * (tw.Height - height)) - dy;
        wp.rcNormalPosition = new RECT(left, top, left + width, top + height);
        return Native.SetWindowPlacement(hwnd, ref wp);
    }
}
