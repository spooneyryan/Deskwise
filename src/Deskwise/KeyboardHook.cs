using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Threading;
using Deskwise.Switcher;

namespace Deskwise;

/// <summary>What Alt+Tab or Win+Tab does.</summary>
public enum KeyAction
{
    /// <summary>Left to Windows: its own Alt+Tab for Alt+Tab, Task View for Win+Tab.</summary>
    Windows,
    /// <summary>Windows' other switcher: Task View for Alt+Tab, Alt+Tab (staying open) for Win+Tab.</summary>
    Other,
    Quick,
    Full,
}

/// <summary>A key plus modifiers, parsed from text like "Win+Tab" or "Ctrl+Alt+Space".</summary>
public sealed record Hotkey(int VirtualKey, bool Win, bool Ctrl, bool Alt, bool Shift)
{
    public static Hotkey Parse(string text)
    {
        bool win = false, ctrl = false, alt = false, shift = false;
        int vk = 0;
        foreach (var raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "win": case "windows": win = true; break;
                case "ctrl": case "control": ctrl = true; break;
                case "alt": alt = true; break;
                case "shift": shift = true; break;
                default:
                    if (!Enum.TryParse<Key>(raw, true, out var key))
                        throw new FormatException($"Unknown key '{raw}' in hotkey '{text}'.");
                    vk = KeyInterop.VirtualKeyFromKey(key);
                    break;
            }
        }
        if (vk == 0) throw new FormatException($"Hotkey '{text}' has no key, only modifiers.");
        return new Hotkey(vk, win, ctrl, alt, shift);
    }

    /// <summary>Parses modifier keys alone ("Ctrl+Win"), for shortcuts that add a number. Needs Ctrl, Alt or Win.</summary>
    public static Hotkey ParseModifiers(string text)
    {
        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => !p.Equals("1-9", StringComparison.OrdinalIgnoreCase) && !p.Equals("number", StringComparison.OrdinalIgnoreCase));
        var h = Parse(string.Join("+", parts.Append("D1")));
        if (!h.Win && !h.Ctrl && !h.Alt) throw new FormatException($"'{text}' needs Ctrl, Alt or Win, or the number keys would stop typing numbers.");
        return h;
    }
}

/// <summary>
/// Low-level keyboard hook that claims one hotkey before Windows sees it, which is the only way to take over
/// shell shortcuts such as Win+Tab (RegisterHotKey cannot). Note: like every unelevated hook, it does not see
/// keys while an elevated (administrator) window has focus.
/// </summary>
public sealed class KeyboardHook : IDisposable
{
    const int WH_KEYBOARD_LL = 13, WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105;
    const int VK_LWIN = 0x5B, VK_RWIN = 0x5C, VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12;
    const int VK_TAB = 0x09, VK_LMENU = 0xA4, VK_RMENU = 0xA5, VK_LEFT = 0x25, VK_RIGHT = 0x27;
    // Marks the keys we inject ourselves, so the hook ignores them (other injected input, e.g. AutoHotkey, still counts).
    static readonly UIntPtr OwnMarker = new(0xD35C);
    // An unassigned virtual key: tapping it while Win is held stops the Win release from opening Start.
    const byte VK_MASK = 0xE8;

    [StructLayout(LayoutKind.Sequential)]
    struct KBDLLHOOKSTRUCT { public int vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }
    delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr hMod, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string? name);

    readonly HookProc _proc;
    readonly Dispatcher _dispatcher;
    IntPtr _hook;
    bool _winDown;
    int _swallowKeyUp;
    /// <summary>Alt+Tab (or Win+Tab, for the quick view) moved the switcher's highlight: releasing the key switches to it.</summary>
    bool _altCycling, _winCycling;

    /// <summary>An extra shortcut that opens the full view.</summary>
    public Hotkey? Hotkey { get; set; }
    public KeyAction AltTab { get; set; }
    public KeyAction WinTab { get; set; }
    /// <summary>True when the hook has anything to do.</summary>
    public bool Needed => Hotkey is not null || AltTab != KeyAction.Windows || WinTab != KeyAction.Windows || TakeDesktopArrows
        || DesktopSwitchKeys is not null || DesktopMoveKeys is not null;
    /// <summary>The modifiers that, with 1 to 9, switch to that desktop (only the modifiers of the hotkey count).</summary>
    public Hotkey? DesktopSwitchKeys { get; set; }
    /// <summary>The modifiers that, with 1 to 9, send the window in front to that desktop.</summary>
    public Hotkey? DesktopMoveKeys { get; set; }
    /// <summary>Raised on the UI thread: the desktop's number, and true to send the window in front there.</summary>
    public event Action<int, bool>? DesktopNumber;
    /// <summary>Raised on the UI thread: the view to open (or move through, if open), and true when Shift is also held.</summary>
    public event Action<SwitcherView, bool>? Pressed;
    /// <summary>Raised on the UI thread when Alt (or Win, for the quick view) is let go after moving through the switcher.</summary>
    public event Action? Released;
    /// <summary>
    /// Asked (on the UI thread, which runs this hook) when Alt+Tab is pressed: true claims it from Windows and
    /// raises <see cref="Pressed"/>, as the switcher does while it has the keyboard.
    /// </summary>
    public Func<bool>? ClaimAltTab { get; set; }
    /// <summary>Take Ctrl+Win+Left/Right from Windows and raise <see cref="DesktopArrow"/> instead.</summary>
    public bool TakeDesktopArrows { get; set; }
    /// <summary>Raised on the UI thread for Ctrl+Win+Left (-1) or Right (+1) when <see cref="TakeDesktopArrows"/> is on.</summary>
    public event Action<int>? DesktopArrow;

    public KeyboardHook(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _proc = Callback;
    }

    public void Start()
    {
        if (_hook != IntPtr.Zero) return;
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero) throw new InvalidOperationException($"Keyboard hook failed (error {Marshal.GetLastWin32Error()}).");
    }

    static bool Held(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            int msg = (int)wParam;
            bool down = msg is WM_KEYDOWN or WM_SYSKEYDOWN, up = msg is WM_KEYUP or WM_SYSKEYUP;
            bool injected = k.dwExtraInfo == (IntPtr)(nint)OwnMarker;

            if (!injected && k.vkCode is VK_LWIN or VK_RWIN)
                _winDown = down || (!up && _winDown);

            if (!injected && up && k.vkCode == _swallowKeyUp)
            {
                _swallowKeyUp = 0;
                return 1;
            }

            // Letting go of Alt after Alt+Tab: switch to the highlighted window. The key itself goes on to Windows,
            // so the system never thinks Alt is still held.
            if (!injected && up && ((k.vkCode is VK_LMENU or VK_RMENU && _altCycling) || (k.vkCode is VK_LWIN or VK_RWIN && _winCycling)))
            {
                _altCycling = _winCycling = false;
                _dispatcher.BeginInvoke(() => Released?.Invoke());
            }

            if (!injected && down && k.vkCode == VK_TAB && !Held(VK_CONTROL))
            {
                bool alt = Held(VK_MENU), reverse = Held(VK_SHIFT);
                if (alt && !_winDown)
                {
                    // While the switcher has the keyboard, Alt+Tab moves its highlight instead of opening Windows' own.
                    var action = ClaimAltTab?.Invoke() == true ? KeyAction.Full : AltTab;
                    switch (action)
                    {
                        case KeyAction.Quick or KeyAction.Full:
                            _altCycling = true;
                            var view = action == KeyAction.Quick ? SwitcherView.Quick : SwitcherView.Full;
                            return Claim(VK_TAB, () => Pressed?.Invoke(view, reverse), mask: true);
                        case KeyAction.Other:
                            var claimed = Claim(VK_TAB, () => { }, mask: true);
                            SendTaskView();
                            return claimed;
                    }
                }
                else if (_winDown && !alt)
                {
                    switch (WinTab)
                    {
                        case KeyAction.Quick:
                            _winCycling = true; // like Alt+Tab: hold Win, tap Tab, let go to switch
                            return Claim(VK_TAB, () => Pressed?.Invoke(SwitcherView.Quick, reverse), mask: true);
                        case KeyAction.Full:
                            return Claim(VK_TAB, () => Pressed?.Invoke(SwitcherView.Full, reverse), mask: true);
                        case KeyAction.Other:
                            var claimed = Claim(VK_TAB, () => { }, mask: true);
                            SendStickyAltTab();
                            _winDown = false; // Windows now thinks Win is up, so the next Tab moves through its list
                            return claimed;
                    }
                }
            }

            if (!injected && down && Hotkey is { } hk && k.vkCode == hk.VirtualKey
                && _winDown == hk.Win && Held(VK_CONTROL) == hk.Ctrl && Held(VK_MENU) == hk.Alt
                && (Held(VK_SHIFT) == hk.Shift || (!hk.Shift && hk.VirtualKey == VK_TAB)))
            {
                if (hk.Alt) _altCycling = true; // e.g. a hotkey of Alt+Tab: hold Alt, tap Tab, let go to switch
                bool reverse = Held(VK_SHIFT) && !hk.Shift;
                return Claim(k.vkCode, () => Pressed?.Invoke(SwitcherView.Full, reverse), mask: hk.Win || hk.Alt);
            }

            // Modifiers + 1 to 9: switch to that desktop, or send the window in front there.
            if (!injected && down && k.vkCode is >= 0x31 and <= 0x39 && (DesktopSwitchKeys ?? DesktopMoveKeys) is not null)
            {
                bool ctrl = Held(VK_CONTROL), alt = Held(VK_MENU), shift = Held(VK_SHIFT);
                bool Fits(Hotkey? h) => h is not null && h.Win == _winDown && h.Ctrl == ctrl && h.Alt == alt && h.Shift == shift;
                bool move = Fits(DesktopMoveKeys);
                if (move || Fits(DesktopSwitchKeys))
                {
                    int number = k.vkCode - 0x30;
                    return Claim(k.vkCode, () => DesktopNumber?.Invoke(number, move), mask: _winDown || alt);
                }
            }

            // Ctrl+Win+Left/Right: Deskwise switches desktop itself, without the slide.
            if (!injected && down && TakeDesktopArrows && k.vkCode is VK_LEFT or VK_RIGHT
                && _winDown && Held(VK_CONTROL) && !Held(VK_MENU) && !Held(VK_SHIFT))
            {
                int dir = k.vkCode == VK_LEFT ? -1 : 1;
                return Claim(k.vkCode, () => DesktopArrow?.Invoke(dir), mask: true);
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    /// <summary>Swallows a key press (and its release) and runs <paramref name="then"/> on the UI thread.</summary>
    IntPtr Claim(int vk, Action then, bool mask)
    {
        if (mask)
        {
            // A key between Win/Alt going down and up stops their release from opening Start or a menu bar.
            keybd_event(VK_MASK, 0, 0, OwnMarker);
            keybd_event(VK_MASK, 0, 2 /* KEYUP */, OwnMarker);
        }
        _swallowKeyUp = vk;
        _dispatcher.BeginInvoke(then);
        return 1; // swallow: Windows never sees it
    }

    /// <summary>Sends one of our own key events (the hook ignores them).</summary>
    static void Send(byte vk, bool up) =>
        keybd_event(vk, 0, (up ? 2u : 0u) | (vk is VK_LWIN or VK_RWIN or VK_RMENU ? 1u /* extended */ : 0u), OwnMarker);

    /// <summary>Alt is held: lets it go as far as Windows knows, then presses Win+Tab.</summary>
    static void SendTaskView()
    {
        if (Held(VK_LMENU)) Send(VK_LMENU, true);
        if (Held(VK_RMENU)) Send(VK_RMENU, true);
        Send(VK_LWIN, false);
        Send(VK_TAB, false);
        Send(VK_TAB, true);
        Send(VK_LWIN, true);
    }

    /// <summary>Win is held: lets it go as far as Windows knows, then presses Ctrl+Alt+Tab, the Alt+Tab that stays open.</summary>
    static void SendStickyAltTab()
    {
        const byte VK_LCONTROL = 0xA2;
        if (Held(VK_LWIN)) Send(VK_LWIN, true);
        if (Held(VK_RWIN)) Send(VK_RWIN, true);
        Send(VK_LCONTROL, false);
        Send(VK_LMENU, false);
        Send(VK_TAB, false);
        Send(VK_TAB, true);
        Send(VK_LMENU, true);
        Send(VK_LCONTROL, true);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }
}
