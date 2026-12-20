using Deskwise.Core.Interop;

namespace Deskwise.Core.Windowing;

/// <summary>A snapshot of the facts about a top-level window that rules can match on.</summary>
public sealed class WindowInfo
{
    public required IntPtr Handle { get; init; }
    public required string Title { get; init; }
    public required string ClassName { get; init; }
    public required uint ProcessId { get; init; }
    /// <summary>Executable name without extension, e.g. "chrome".</summary>
    public required string ProcessName { get; init; }
    public string? ProcessPath { get; init; }
    /// <summary>Explicit AppUserModelID on the window (set by Chrome/Edge app windows and PWAs, among others).</summary>
    public string? AppId { get; init; }
    /// <summary>True when the shell cloaked it, i.e. it lives on another virtual desktop.</summary>
    public bool OnOtherDesktop { get; init; }
    public bool Minimized { get; init; }

    public override string ToString() => $"0x{Handle.ToInt64():X} [{ProcessName}] \"{Title}\" ({ClassName})";

    public static WindowInfo? From(IntPtr hwnd)
    {
        if (!Native.IsWindow(hwnd)) return null;
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        var className = Native.GetClass(hwnd);

        // UWP apps are hosted in ApplicationFrameHost; report the real app's process instead.
        uint realPid = pid;
        if (className == "ApplicationFrameWindow")
        {
            Native.EnumChildWindows(hwnd, (child, _) =>
            {
                if (Native.GetClass(child) == "Windows.UI.Core.CoreWindow")
                {
                    Native.GetWindowThreadProcessId(child, out realPid);
                    return false;
                }
                return true;
            }, IntPtr.Zero);
        }

        var path = Native.GetProcessPath(realPid);
        return new WindowInfo
        {
            Handle = hwnd,
            Title = Native.GetText(hwnd),
            ClassName = className,
            ProcessId = realPid,
            ProcessName = path is null ? "" : Path.GetFileNameWithoutExtension(path),
            ProcessPath = path,
            AppId = Native.GetWindowAppUserModelId(hwnd),
            OnOtherDesktop = (Native.GetCloaked(hwnd) & Native.DWM_CLOAKED_SHELL) != 0,
            Minimized = Native.IsIconic(hwnd),
        };
    }
}

public static class WindowEnumerator
{
    /// <summary>
    /// True for windows a person would think of as "an app window": the ones Alt+Tab and Task View show.
    /// Windows on other virtual desktops count (they are cloaked by the shell); windows hidden by the app itself don't.
    /// </summary>
    public static bool IsAppWindow(IntPtr hwnd)
    {
        if (!Native.IsWindowVisible(hwnd)) return false;
        long style = Native.GetWindowLongPtr(hwnd, Native.GWL_STYLE).ToInt64();
        long ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
        if ((style & Native.WS_CHILD) != 0) return false;
        if ((ex & Native.WS_EX_TOOLWINDOW) != 0) return false;

        var owner = Native.GetWindow(hwnd, Native.GW_OWNER);
        if (owner != IntPtr.Zero && (ex & Native.WS_EX_APPWINDOW) == 0) return false;
        if ((ex & Native.WS_EX_NOACTIVATE) != 0 && (ex & Native.WS_EX_APPWINDOW) == 0) return false;

        int cloaked = Native.GetCloaked(hwnd);
        if (cloaked != 0 && (cloaked & Native.DWM_CLOAKED_SHELL) == 0) return false; // hidden by the app (e.g. suspended UWP)

        if (Native.GetWindowTextLength(hwnd) == 0) return false;
        var cls = Native.GetClass(hwnd);
        // Top-level CoreWindows are shell surfaces (input host, Start, search); real UWP apps sit in ApplicationFrameWindow.
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow") return false;
        return true;
    }

    /// <summary>App windows in Z-order (most recently active first).</summary>
    public static List<WindowInfo> GetAppWindows()
    {
        var handles = new List<IntPtr>();
        Native.EnumWindows((h, _) => { if (IsAppWindow(h)) handles.Add(h); return true; }, IntPtr.Zero);
        var result = new List<WindowInfo>(handles.Count);
        foreach (var h in handles)
            if (WindowInfo.From(h) is { } w) result.Add(w);
        return result;
    }
}
