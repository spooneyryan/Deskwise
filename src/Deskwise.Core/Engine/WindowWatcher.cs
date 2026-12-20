using System.Runtime.InteropServices;
using Deskwise.Core.Interop;

namespace Deskwise.Core.Engine;

public enum WindowEvent { Created, Shown, TitleChanged, MoveEnded, Restored, Destroyed }

/// <summary>
/// Reports top-level window events through out-of-context WinEvent hooks. Callbacks arrive on the thread that
/// called <see cref="Start"/>, which must run a message loop (a WPF/WinForms UI thread, or <see cref="MessageLoop"/>).
/// </summary>
public sealed class WindowWatcher : IDisposable
{
    const uint EVENT_SYSTEM_MOVESIZEEND = 0x000B, EVENT_SYSTEM_MINIMIZEEND = 0x0017,
               EVENT_OBJECT_CREATE = 0x8000, EVENT_OBJECT_DESTROY = 0x8001, EVENT_OBJECT_SHOW = 0x8002, EVENT_OBJECT_NAMECHANGE = 0x800C;
    const uint WINEVENT_OUTOFCONTEXT = 0, WINEVENT_SKIPOWNPROCESS = 2;
    const uint GA_ROOT = 2;

    readonly Action<IntPtr, WindowEvent> _handler;
    readonly Native.WinEventProc _proc; // kept alive for as long as the hooks exist
    readonly List<IntPtr> _hooks = new();

    public WindowWatcher(Action<IntPtr, WindowEvent> handler)
    {
        _handler = handler;
        _proc = Callback;
    }

    public void Start()
    {
        if (_hooks.Count > 0) return;
        foreach (var e in new[] { EVENT_OBJECT_CREATE, EVENT_SYSTEM_MOVESIZEEND, EVENT_SYSTEM_MINIMIZEEND, EVENT_OBJECT_DESTROY, EVENT_OBJECT_SHOW, EVENT_OBJECT_NAMECHANGE })
            _hooks.Add(Native.SetWinEventHook(e, e, IntPtr.Zero, _proc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS));
    }

    void Callback(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (hwnd == IntPtr.Zero || idObject != 0 || idChild != 0) return; // OBJID_WINDOW, CHILDID_SELF only
        if (evt != EVENT_OBJECT_DESTROY && Native.GetAncestor(hwnd, GA_ROOT) != hwnd) return; // top-level only
        var kind = evt switch
        {
            EVENT_OBJECT_CREATE => WindowEvent.Created,
            EVENT_OBJECT_SHOW => WindowEvent.Shown,
            EVENT_OBJECT_NAMECHANGE => WindowEvent.TitleChanged,
            EVENT_SYSTEM_MOVESIZEEND => WindowEvent.MoveEnded,
            EVENT_SYSTEM_MINIMIZEEND => WindowEvent.Restored,
            _ => WindowEvent.Destroyed,
        };
        _handler(hwnd, kind);
    }

    public void Dispose()
    {
        foreach (var h in _hooks) Native.UnhookWinEvent(h);
        _hooks.Clear();
    }
}

/// <summary>One-shot timers on the current thread's message loop (works under WPF, WinForms or <see cref="MessageLoop"/>).</summary>
public static class ThreadTimers
{
    delegate void TimerProc(IntPtr hwnd, uint msg, UIntPtr id, uint time);
    [DllImport("user32.dll")] static extern UIntPtr SetTimer(IntPtr hwnd, UIntPtr id, uint ms, TimerProc proc);
    [DllImport("user32.dll")] static extern bool KillTimer(IntPtr hwnd, UIntPtr id);

    [ThreadStatic] static Dictionary<UIntPtr, Action>? _pending;
    static readonly TimerProc Proc = OnTimer;

    public static void After(int ms, Action action)
    {
        _pending ??= new();
        var id = SetTimer(IntPtr.Zero, UIntPtr.Zero, (uint)Math.Max(ms, 1), Proc);
        if (id != UIntPtr.Zero) _pending[id] = action;
    }

    static void OnTimer(IntPtr hwnd, uint msg, UIntPtr id, uint time)
    {
        KillTimer(IntPtr.Zero, id);
        if (_pending is not null && _pending.Remove(id, out var action)) action();
    }
}

/// <summary>A plain Win32 message loop for console hosts.</summary>
public static class MessageLoop
{
    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }
    [DllImport("user32.dll")] static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] static extern bool TranslateMessage(in MSG msg);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(in MSG msg);
    [DllImport("user32.dll")] static extern bool PostThreadMessage(uint thread, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

    /// <summary>Runs until <paramref name="cancel"/> fires.</summary>
    public static void Run(CancellationToken cancel)
    {
        uint tid = GetCurrentThreadId();
        using var reg = cancel.Register(() => PostThreadMessage(tid, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero));
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(msg);
            DispatchMessage(msg);
        }
    }
}
