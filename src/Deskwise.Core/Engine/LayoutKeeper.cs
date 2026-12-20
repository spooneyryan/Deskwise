using Deskwise.Core.Interop;
using Deskwise.Core.Windowing;

namespace Deskwise.Core.Engine;

/// <summary>
/// Remembers where every window is for each arrangement of monitors, and puts the windows back when an arrangement
/// returns: a monitor unplugged and plugged back in, or a PC waking with its displays re-detected, after which
/// Windows has usually pushed everything onto one screen. Call <see cref="Tick"/> every couple of seconds and
/// <see cref="DisplayChanged"/> when Windows reports a display change or a wake. One thread only.
/// </summary>
public sealed class LayoutKeeper
{
    const int SW_SHOWMINIMIZED = 2, SW_SHOWMAXIMIZED = 3, SW_SHOWNOACTIVATE = 4, WPF_RESTORETOMAXIMIZED = 2;
    /// <summary>How long the monitors must stay as they are before windows are put back: displays come back one at a time.</summary>
    public static TimeSpan Settle { get; set; } = TimeSpan.FromSeconds(2.5);

    readonly Dictionary<string, Dictionary<IntPtr, WINDOWPLACEMENT>> _layouts = new();
    readonly uint _ownPid = (uint)Environment.ProcessId;
    string _seen = "";
    DateTime? _restoreAt;

    public bool Enabled { get; set; }
    public event Action<string>? Log;
    /// <summary>For the developer test: also remember and restore this process's own windows.</summary>
    public bool IncludeOwn { get; set; }

    /// <summary>Names an arrangement of monitors: which ones, and where each is.</summary>
    public static string KeyFor(IEnumerable<MonitorInfo> monitors) =>
        string.Join(";", monitors.OrderBy(m => m.DeviceName, StringComparer.OrdinalIgnoreCase).Select(m => $"{m.DeviceName}:{m.Bounds.Left},{m.Bounds.Top},{m.Bounds.Width},{m.Bounds.Height}"));

    /// <summary>Windows changed its displays, or the PC woke: stop remembering until things settle, then put windows back.</summary>
    public void DisplayChanged() { if (Enabled) _restoreAt = DateTime.UtcNow + Settle; }

    public void Tick()
    {
        if (!Enabled) { _layouts.Clear(); _seen = ""; _restoreAt = null; return; }
        var monitors = Monitors.GetAll();
        if (monitors.Count == 0) return;
        string key = KeyFor(monitors);
        if (key != _seen)
        {
            if (_seen.Length > 0) _restoreAt = DateTime.UtcNow + Settle; // noticed here first, or still changing
            _seen = key;
        }
        if (_restoreAt is { } at)
        {
            if (DateTime.UtcNow < at) return;
            _restoreAt = null;
            int moved = Restore(key);
            if (moved > 0) Log?.Invoke($"Put {moved} window{(moved == 1 ? "" : "s")} back after the displays changed ({monitors.Count} monitor{(monitors.Count == 1 ? "" : "s")}).");
            return; // remembered again on the next tick
        }
        Capture(key);
    }

    public void Capture(string key)
    {
        var layout = new Dictionary<IntPtr, WINDOWPLACEMENT>();
        foreach (var w in WindowEnumerator.GetAppWindows())
        {
            if (w.ProcessId == _ownPid && !IncludeOwn) continue;
            var wp = new WINDOWPLACEMENT { length = System.Runtime.InteropServices.Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (Native.GetWindowPlacement(w.Handle, ref wp)) layout[w.Handle] = wp;
        }
        _layouts[key] = layout;
        if (_layouts.Count > 8) _layouts.Remove(_layouts.Keys.First(k => k != key));
    }

    static bool Maximized(WINDOWPLACEMENT wp) =>
        wp.showCmd == SW_SHOWMAXIMIZED || (wp.showCmd == SW_SHOWMINIMIZED && (wp.flags & WPF_RESTORETOMAXIMIZED) != 0);

    static bool Same(RECT a, RECT b) => a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    /// <summary>Puts the windows remembered for this arrangement back. Returns how many had moved.</summary>
    public int Restore(string key)
    {
        if (!_layouts.TryGetValue(key, out var layout)) return 0;
        var foreground = Native.GetForegroundWindow();
        int moved = 0;
        foreach (var (hwnd, saved) in layout)
        {
            if (!Native.IsWindow(hwnd)) continue;
            var now = new WINDOWPLACEMENT { length = saved.length };
            if (!Native.GetWindowPlacement(hwnd, ref now)) continue;
            bool minimized = now.showCmd == SW_SHOWMINIMIZED, wantMax = Maximized(saved), isMax = Maximized(now);
            bool sameRect = Same(now.rcNormalPosition, saved.rcNormalPosition);
            if (sameRect && wantMax == isMax) continue;

            var wp = saved;
            if (minimized)
            {
                // Stays minimized; it comes back in its old place when restored.
                wp.showCmd = SW_SHOWMINIMIZED;
                wp.flags = wantMax ? WPF_RESTORETOMAXIMIZED : 0;
            }
            else if (wantMax)
            {
                if (isMax && !sameRect)
                {
                    // A maximized window only changes monitor once it has been un-maximized onto it.
                    var step = saved;
                    step.showCmd = SW_SHOWNOACTIVATE;
                    step.flags = 0;
                    Native.SetWindowPlacement(hwnd, ref step);
                }
                wp.showCmd = SW_SHOWMAXIMIZED;
                wp.flags = 0;
            }
            else
            {
                wp.showCmd = SW_SHOWNOACTIVATE;
                wp.flags = 0;
            }
            if (Native.SetWindowPlacement(hwnd, ref wp)) moved++;
        }
        if (moved > 0 && foreground != IntPtr.Zero && Native.IsWindow(foreground) && Native.GetForegroundWindow() != foreground)
            Native.SetForegroundWindow(foreground);
        return moved;
    }
}
