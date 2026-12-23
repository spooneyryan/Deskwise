using System.Text.Json;
using Deskwise.Core.Interop;
using Deskwise.Core.Rules;
using Deskwise.Core.Windowing;

namespace Deskwise.Core.Engine;

/// <summary>
/// Watches windows and applies the config's desktop, monitor and sticky-monitor rules to them.
/// Runs on one STA thread with a message loop; every public member must be called from that thread.
/// </summary>
public sealed class RuleEngine : IDisposable
{
    readonly VirtualDesktopService _vd;
    readonly WindowWatcher _watcher;
    readonly uint _ownPid = (uint)Environment.ProcessId;
    RuleConfig _config;

    // What rules have already done to each window (rules without "enforce" act once per window), as Key() describes it.
    readonly Dictionary<IntPtr, HashSet<string>> _applied = new();
    readonly Dictionary<(Rule, char), string> _keys = new();
    bool _paused;
    // Windows we pinned because they were on a sticky monitor; we unpin them when they leave it.
    readonly HashSet<IntPtr> _stickyPinned = new();
    readonly Dictionary<IntPtr, WindowEvent> _queued = new();
    // When each window appeared. Title changes count as "opening" only during the first SettleTime.
    readonly Dictionary<IntPtr, DateTime> _shownAt = new();
    static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(15);
    // Windows created since Deskwise started, so a window that was only hidden (an app restored from the tray) is not "new".
    readonly HashSet<IntPtr> _created = new();
    // New windows waiting to be placed by NewWindowsOn, with when each first showed.
    readonly Dictionary<IntPtr, DateTime> _fresh = new();
    static readonly TimeSpan FreshTime = TimeSpan.FromSeconds(3);
    // Windows an app opens this soon after it starts count as the app starting up (NewWindowsIncludeStartup).
    static readonly TimeSpan StartupTime = TimeSpan.FromSeconds(10);
    readonly HashSet<string> _warned = new();

    public event Action<string>? Log;
    /// <summary>While paused no window is touched. Coming off pause catches up with the windows and rules missed meanwhile.</summary>
    public bool Paused
    {
        get => _paused;
        set
        {
            if (_paused == value) return;
            _paused = value;
            if (!value) ApplyAll();
        }
    }
    /// <summary>Report what would happen without moving anything.</summary>
    public bool DryRun { get; set; }
    public RuleConfig Config => _config;

    public RuleEngine(VirtualDesktopService vd, RuleConfig config)
    {
        _vd = vd;
        _config = config;
        _watcher = new WindowWatcher(OnWindowEvent);
    }

    public void Start()
    {
        _watcher.Start();
        if (_config.ApplyOnStartup) ApplyAll();
        else LeaveOpenWindows();
    }

    /// <summary>
    /// Switches to a changed config and applies it to the open windows. A rule that still puts the same windows in
    /// the same place isn't applied again, so a window moved by hand stays put when something else is changed.
    /// </summary>
    public void UpdateConfig(RuleConfig config)
    {
        if (!config.StickyMonitors.SequenceEqual(_config.StickyMonitors)) UnpinSticky();
        _config = config;
        _keys.Clear();
        _warned.Clear();
        var current = config.Rules.Where(r => !r.Disabled).SelectMany(r => new[] { Key(r, 'm'), Key(r, 'p'), Key(r, 'd') }).ToHashSet();
        foreach (var done in _applied.Values) done.IntersectWith(current);
        Write($"Config loaded: {config.Rules.Count(r => !r.Disabled)} active rules.");
        if (!Paused) ApplyAll();
    }

    /// <summary>What a rule does to a window's monitor ('m'), position ('p') or desktop ('d'), and to which windows.</summary>
    string Key(Rule rule, char part)
    {
        if (_keys.TryGetValue((rule, part), out var key)) return key;
        string? to = part switch { 'm' => rule.Monitor, 'p' => rule.Position, _ => rule.Desktop };
        // A monitor's name given to another monitor is a different place.
        if (part == 'm') to += "@" + _config.MonitorNames?.FirstOrDefault(n => n.Value.Equals(rule.Monitor, StringComparison.OrdinalIgnoreCase)).Key;
        return _keys[(rule, part)] = $"{part} {to} {JsonSerializer.Serialize(rule.Match, ConfigStore.Options)}";
    }

    /// <summary>With ApplyOnStartup off: counts the rules as already applied to the windows that are open now.</summary>
    void LeaveOpenWindows()
    {
        foreach (var w in WindowEnumerator.GetAppWindows())
        {
            var r = _config.Resolve(w);
            var done = _applied[w.Handle] = new();
            if (r.MonitorRule is { } m) done.Add(Key(m, 'm'));
            if (r.PositionRule is { } p) done.Add(Key(p, 'p'));
            if (r.DesktopRule is { } d) done.Add(Key(d, 'd'));
        }
    }

    /// <summary>Runs every rule against every open window now.</summary>
    public void ApplyAll()
    {
        foreach (var w in WindowEnumerator.GetAppWindows())
            if (w.ProcessId != _ownPid) Process(w.Handle, 0);
    }

    void OnWindowEvent(IntPtr hwnd, WindowEvent e)
    {
        if (e == WindowEvent.Created) { _created.Add(hwnd); return; }
        if (e == WindowEvent.Destroyed)
        {
            _created.Remove(hwnd);
            _fresh.Remove(hwnd);
            _applied.Remove(hwnd);
            _stickyPinned.Remove(hwnd);
            _shownAt.Remove(hwnd);
            return;
        }
        if (e == WindowEvent.Shown && !_shownAt.ContainsKey(hwnd))
        {
            _shownAt[hwnd] = DateTime.UtcNow;
            if (_created.Remove(hwnd)) _fresh[hwnd] = DateTime.UtcNow;
        }
        if (e == WindowEvent.MoveEnded) _fresh.Remove(hwnd); // moved by hand: leave it there
        if (Paused) return;

        // Coalesce bursts of events for one window; any event other than a title change wins.
        if (_queued.TryGetValue(hwnd, out var queued))
        {
            if (queued == WindowEvent.TitleChanged) _queued[hwnd] = e;
            return;
        }
        _queued[hwnd] = e;
        // A brief delay lets a new window finish appearing (Explorer registers its view slightly after it shows).
        ThreadTimers.After(e == WindowEvent.TitleChanged ? 250 : 80, () =>
        {
            _queued.Remove(hwnd, out var kind);
            bool lateTitleChange = kind == WindowEvent.TitleChanged
                && (!_shownAt.TryGetValue(hwnd, out var at) || DateTime.UtcNow - at > SettleTime);
            Process(hwnd, 0, lateTitleChange);
        });
    }

    /// <param name="lateTitleChange">
    /// The title changed on a window that finished opening a while ago (e.g. switching tabs in a browser).
    /// Only "enforce" rules react to that, so a browsing window does not jump desktops when you change tabs.
    /// </param>
    void Process(IntPtr hwnd, int attempt, bool lateTitleChange = false)
    {
        try
        {
            if (!WindowEnumerator.IsAppWindow(hwnd) || WindowInfo.From(hwnd) is not { } w) return;
            var resolved = _config.Resolve(w);
            if (!_applied.TryGetValue(hwnd, out var applied)) _applied[hwnd] = applied = new();
            bool retry = false;

            if (resolved.MonitorRule is { } mr && (mr.Enforce || (!lateTitleChange && !applied.Contains(Key(mr, 'm')))))
            {
                // Newly put on a monitor: its position rule places it there afresh.
                if (ApplyMonitor(w, mr) && applied.Add(Key(mr, 'm'))) applied.RemoveWhere(k => k[0] == 'p');
            }
            if (resolved.MonitorRule is null) PlaceNewWindow(w);
            else _fresh.Remove(hwnd);

            if (resolved.PositionRule is { } pr && (pr.Enforce || (!lateTitleChange && !applied.Contains(Key(pr, 'p')))))
            {
                if (ApplyPosition(w, pr)) applied.Add(Key(pr, 'p'));
            }

            if (resolved.DesktopRule is { } dr)
            {
                if (dr.Enforce || (!lateTitleChange && !applied.Contains(Key(dr, 'd'))))
                {
                    if (ApplyDesktop(w, dr, attempt == 0)) applied.Add(Key(dr, 'd'));
                    else retry = true;
                }
            }
            else
            {
                ApplySticky(w);
            }

            if (retry && attempt < 4)
                ThreadTimers.After(150 << attempt, () => Process(hwnd, attempt + 1, lateTitleChange));
            else if (retry)
                Write($"Could not move {w} to desktop '{resolved.DesktopRule!.Desktop}' (Explorer refused it).");
        }
        catch (Exception ex)
        {
            Write($"Error handling {hwnd:X}: {ex.Message}");
        }
    }

    bool ApplyMonitor(WindowInfo w, Rule rule)
    {
        var all = Monitors.GetAll();
        var target = Monitors.Resolve(rule.Monitor!, all);
        if (target is null)
        {
            WarnOnce($"Rule '{rule}': no monitor '{rule.Monitor}' (have {string.Join(", ", all.Select(m => m.Number))}).");
            return true;
        }
        var current = Monitors.ForWindow(w.Handle);
        if (current?.Handle == target.Handle) return true;
        if (w.Minimized) return false; // try again when it is restored

        if (DryRun) { Write($"would move {w} to {target.LogName} ({rule})"); return true; }
        if (Monitors.MoveWindowTo(w.Handle, target)) Write($"Moved {w} to {target.LogName} ({rule})");
        return true;
    }

    /// <summary>Sizes and places a window on the monitor it is on (after any monitor rule). False: try again when it is restored.</summary>
    bool ApplyPosition(WindowInfo w, Rule rule)
    {
        string spec = rule.Position!;
        if (!Placement.IsValid(spec))
        {
            WarnOnce($"Rule '{rule}': position '{spec}' isn't one Deskwise knows.");
            return true;
        }
        if (Native.IsIconic(w.Handle)) return false;
        if (Monitors.ForWindow(w.Handle) is not { } monitor) return true;
        if (DryRun) { Write($"would place {w} {spec} on {monitor.LogName} ({rule})"); return true; }
        if (Placement.Apply(w.Handle, spec, monitor)) Write($"Placed {w} {spec} on {monitor.LogName} ({rule})");
        return true;
    }

    /// <summary>Moves a window that just opened to the NewWindowsOn monitor, if it has one and no rule picked another.</summary>
    void PlaceNewWindow(WindowInfo w)
    {
        if (!_fresh.TryGetValue(w.Handle, out var shown)) return;
        var spec = _config.NewWindowsOn?.Trim();
        if (string.IsNullOrEmpty(spec) || DateTime.UtcNow - shown > FreshTime) { _fresh.Remove(w.Handle); return; }
        if (w.Minimized) return; // it may be restored in a moment; otherwise it expires
        _fresh.Remove(w.Handle);

        // A window that opens under a held mouse button was dragged out (a browser tab): it goes where it was dropped.
        if (Native.MouseButtonDown()) return;
        // Dialogs and other owned windows belong next to their owner.
        if (Native.GetWindow(w.Handle, Native.GW_OWNER) != IntPtr.Zero) return;
        if (!_config.NewWindowsIncludeStartup && Native.GetProcessStartTime(w.ProcessId) is { } started
            && shown - started < StartupTime) return;

        var all = Monitors.GetAll();
        MonitorInfo? target;
        if (spec.Equals("mouse", StringComparison.OrdinalIgnoreCase) || spec.Equals("cursor", StringComparison.OrdinalIgnoreCase))
        {
            Native.GetCursorPos(out var p);
            var r = new RECT(p.X, p.Y, p.X + 1, p.Y + 1);
            var h = Native.MonitorFromRect(ref r, Native.MONITOR_DEFAULTTONEAREST);
            target = all.FirstOrDefault(m => m.Handle == h);
        }
        else target = Monitors.Resolve(spec, all);
        if (target is null) { WarnOnce($"New windows: no monitor '{spec}' (have {string.Join(", ", all.Select(m => m.Number))})."); return; }
        if (Monitors.ForWindow(w.Handle, all)?.Handle == target.Handle) return;

        if (DryRun) { Write($"would move new window {w} to {target.LogName}"); return; }
        if (Monitors.MoveWindowTo(w.Handle, target)) Write($"Moved new window {w} to {target.LogName}");
    }

    /// <summary>Returns false if the window was not ready yet and should be retried.</summary>
    bool ApplyDesktop(WindowInfo w, Rule rule, bool firstAttempt)
    {
        var spec = rule.Desktop!.Trim();
        if (spec.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            if (_vd.IsWindowPinned(w.Handle)) return true;
            if (DryRun) { Write($"would show {w} on all desktops ({rule})"); return true; }
            if (!_vd.SetWindowPinned(w.Handle, true)) return false;
            _stickyPinned.Remove(w.Handle);
            Write($"Showing {w} on all desktops ({rule})");
            return true;
        }

        var target = ResolveDesktop(spec, rule);
        if (target is null) return true; // warned; nothing to retry

        if (_vd.IsWindowPinned(w.Handle))
        {
            if (DryRun) { Write($"would unpin {w} so it lives only on desktop {target.Number}"); }
            else _vd.SetWindowPinned(w.Handle, false);
            _stickyPinned.Remove(w.Handle);
        }
        if (_vd.GetWindowDesktopId(w.Handle) == target.Id) return true;

        if (DryRun) { Write($"would move {w} to desktop {target.Number} '{target.Name}' ({rule})"); return true; }
        if (!_vd.MoveWindowToDesktop(w.Handle, target.Id)) return false;
        Write($"Moved {w} to desktop {target.Number} '{target.Name}' ({rule})");
        if (rule.Follow && firstAttempt)
        {
            if (_config.InstantDesktopSwitch) { _vd.SwitchTo(target.Id); Native.SetForegroundWindow(w.Handle); }
            else _vd.ActivateWindow(w.Handle); // Explorer's switch, with its slide
        }
        return true;
    }

    DesktopInfo? ResolveDesktop(string spec, Rule rule)
    {
        var desktops = _vd.GetDesktops();
        if (int.TryParse(spec, out int n))
        {
            if (n < 1) { WarnOnce($"Rule '{rule}': desktop numbers start at 1."); return null; }
            if (n > desktops.Count && _config.CreateMissingDesktops && !DryRun)
            {
                while (_vd.GetDesktops().Count < n) _vd.CreateDesktop();
                desktops = _vd.GetDesktops();
                Write($"Created desktops up to {n}.");
            }
            if (n <= desktops.Count) return desktops[n - 1];
            WarnOnce($"Rule '{rule}': desktop {n} does not exist (there are {desktops.Count}).");
            return null;
        }
        var byName = desktops.FirstOrDefault(d => d.Name.Equals(spec, StringComparison.OrdinalIgnoreCase));
        if (byName is null) WarnOnce($"Rule '{rule}': no desktop named '{spec}' (have {string.Join(", ", desktops.Select(d => d.Name))}).");
        return byName;
    }

    void ApplySticky(WindowInfo w)
    {
        if (_config.StickyMonitors.Count == 0 && _stickyPinned.Count == 0) return;
        var all = Monitors.GetAll();
        var current = Monitors.ForWindow(w.Handle);
        bool onSticky = current is not null && _config.StickyMonitors
            .Select(s => Monitors.Resolve(s, all)).Any(m => m?.Handle == current.Handle);

        if (onSticky && !_stickyPinned.Contains(w.Handle) && !_vd.IsWindowPinned(w.Handle))
        {
            if (DryRun) { Write($"would show {w} on all desktops (sticky {current!.LogName})"); return; }
            if (_vd.SetWindowPinned(w.Handle, true))
            {
                _stickyPinned.Add(w.Handle);
                Write($"Showing {w} on all desktops (sticky {current!.LogName})");
            }
        }
        else if (!onSticky && _stickyPinned.Remove(w.Handle) && !DryRun)
        {
            _vd.SetWindowPinned(w.Handle, false);
            Write($"{w} left the sticky monitor; now only on this desktop");
        }
    }

    void UnpinSticky()
    {
        foreach (var h in _stickyPinned)
            if (Native.IsWindow(h)) _vd.SetWindowPinned(h, false);
        _stickyPinned.Clear();
    }

    void WarnOnce(string message) { if (_warned.Add(message)) Write("Warning: " + message); }
    void Write(string message) => Log?.Invoke(message);

    public void Dispose()
    {
        _watcher.Dispose();
        try { UnpinSticky(); } catch { /* Explorer may be gone */ }
    }
}
