using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Deskwise.Core.Interop;
using Deskwise.Core.Rules;
using Deskwise.Core.Windowing;
using Deskwise.Media;

namespace Deskwise.Switcher;

/// <summary>
/// Full: search, groups, desktops, every option. Quick: a strip of the current desktop's windows, most recent first,
/// for holding Alt (or Win), tapping Tab and letting go.
/// </summary>
public enum SwitcherView { Full, Quick }

/// <summary>What the switcher needs from the app around it.</summary>
public interface ISwitcherHost
{
    /// <summary>The rules in effect.</summary>
    RuleConfig Config { get; }

    /// <summary>
    /// Reads the config file, lets <paramref name="change"/> edit it (returning false to cancel), saves and applies it.
    /// Returns the saved config, or null if nothing was saved (the host says why).
    /// </summary>
    RuleConfig? ChangeRules(Func<RuleConfig, bool> change);

    /// <summary>Opens the rules editor on the rule for this window and scope, adding it if there is none.</summary>
    void EditRule(WindowInfo window, RuleScope scope, string appName);

    void OpenSettings();

    void Notify(string message, bool warning);
}

/// <summary>
/// The Win+Tab replacement: every app window (optionally from all desktops) as cards with live previews,
/// grouped and filtered by the config's rules, on one monitor or on each. Type to filter, arrows/Tab to move,
/// Enter or click to switch, right-click (or the menu key) for window and rule options, Delete or middle-click to
/// close a window, Ctrl+1..9 to switch desktop, Esc to cancel.
/// </summary>
public sealed partial class WindowSwitcher
{
    internal sealed class Entry
    {
        public required WindowInfo Window { get; init; }
        public required string Group { get; init; }
        public required DesktopInfo? Desktop { get; init; }
        public required bool Pinned { get; init; }
        public required int Mru { get; init; }
        public required MonitorInfo? Monitor { get; init; }
        public SwitcherPanel Panel = null!;
        public Border Card = null!;
        /// <summary>Where the live preview goes; null in a text-only group.</summary>
        public Border? Preview;
        public Thumbnail? Thumb;
        /// <summary>Where the live preview was last drawn (pixels, relative to the switcher window), if it shows.</summary>
        public Rect? ThumbRect;
        /// <summary>Its group's size (1 is normal).</summary>
        public double Scale = 1;
        public ImageSource? LargeIcon;
        public bool LargeIconLoaded;
        /// <summary>Sound and media-player state, updated a few times a second while the switcher is open.</summary>
        public WindowMedia? Media;
        public TextBlock? SoundBadge, MediaBadge;
        public Border? CloseButton;
        /// <summary>How many windows its group has (on its monitor, when the switcher is split by monitor), shown or not.</summary>
        public int GroupTotal;
        /// <summary>How many of them a collapsed group shows; 0 when the group has no limit or fits within it.</summary>
        public int GroupLimit;
        /// <summary>Left out because its group is collapsed.</summary>
        public bool Collapsed;
    }

    readonly VirtualDesktopService _vd;
    readonly ISwitcherHost _host;
    readonly List<SwitcherPanel> _panels = new();
    List<Entry> _all = new();
    List<Entry> _visible = new();
    IReadOnlyList<DesktopInfo> _desktops = [];
    List<MonitorInfo> _monitors = new();
    SwitcherPanel _main = null!;
    string _filter = "";
    int _selected;
    bool _sections;
    /// <summary>A window is being activated or a menu is open: losing focus must not close the switcher.</summary>
    bool _busy;
    bool _offScreen;

    readonly MediaMonitor _media;
    readonly DispatcherTimer _mediaTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    int _mediaTicks;

    public WindowSwitcher(VirtualDesktopService vd, ISwitcherHost host)
    {
        _vd = vd;
        _host = host;
        _media = new MediaMonitor(Dispatcher.CurrentDispatcher, vd);
        _media.Changed += () => { if (IsOpen) UpdateMedia(); };
        _mediaTimer.Tick += (_, _) =>
        {
            UpdateMedia();
            if (++_mediaTicks % 7 == 0) _ = _media.RefreshAsync(); // titles change when the track does
        };
    }

    /// <summary>Reads who's playing sound and media and updates the cards' badges.</summary>
    void UpdateMedia()
    {
        if (_all.Count == 0) return;
        Dictionary<IntPtr, WindowMedia> map;
        try { map = _media.Map(_all.Select(e => e.Window).ToList()); }
        catch (Exception) { return; } // audio devices changing under us: try again next tick
        foreach (var e in _all)
        {
            e.Media = map.GetValueOrDefault(e.Window.Handle);
            SwitcherPanel.ShowMedia(e, AppName(e.Window));
        }
    }

    public bool IsOpen => !_warming && _panels.Any(p => p.IsVisible);

    /// <summary>The start-up warm-up is running: the panels are built and drawn but hidden from the screen.</summary>
    bool _warming;
    internal bool Warming => _warming;

    /// <summary>
    /// Opens the switcher once without showing it, then closes it, so the first real open doesn't pay for loading
    /// the code, fonts, icons and previews. Called when the app has gone idle after starting.
    /// </summary>
    public void WarmUp()
    {
        if (IsOpen || _warming) return;
        try { Open(warm: true); }
        catch (Exception) { _warming = false; try { Hide(); } catch (Exception) { } return; }
        _main.Dispatcher.BeginInvoke(() => { if (_warming) { Hide(); _warming = false; } }, DispatcherPriority.ContextIdle);
    }
    internal bool Thumbnails => ShowsPreviews(_host.Config.Switcher, Quick);

    /// <summary>Whether this view has live previews. The quick view can differ from the full one.</summary>
    internal static bool ShowsPreviews(SwitcherConfig settings, bool quick) =>
        quick && settings.QuickView.SafeStyle is { } style ? style == "previews" : settings.Thumbnails;
    internal bool LargeIcons => _host.Config.Switcher.LargeIcons;

    /// <summary>The big icon for a card's preview corner, looked up once per window while the switcher is open.</summary>
    internal ImageSource? BigIcon(Entry e)
    {
        if (e.LargeIconLoaded) return e.LargeIcon;
        e.LargeIconLoaded = true;
        string? view = null;
        try { view = _vd.IsAvailable ? _vd.GetWindowAppId(e.Window.Handle) : null; } catch { /* no shell view */ }
        return e.LargeIcon = ShellInterop.GetBigIcon(e.Window.Handle, e.Window.ProcessPath, [view, e.Window.AppId], 128);
    }

    /// <summary>Opens the switcher, or moves the selection if it is already open (pressing Win+Tab again).</summary>
    public void Toggle(SwitcherView view, bool reverse)
    {
        if (IsOpen) { Move(reverse ? -1 : 1); return; }
        Open(view);
    }

    SwitcherView _view;
    string? _lookKey;
    bool Quick => _view == SwitcherView.Quick;

    /// <summary>
    /// True while the switcher has the keyboard (not behind its menu or a dialog), so Alt+Tab belongs to it.
    /// Called from the keyboard hook, on the UI thread.
    /// </summary>
    public bool WantsAltTab => !_menuOpen && _panels.Any(p => p.IsVisible && p.IsActive);

    /// <summary>Alt (or Win) was let go after moving through the switcher: switch to the highlighted window, like Windows' Alt+Tab.</summary>
    public void ModifierReleased()
    {
        if (!IsOpen || _menuOpen || _visible.Count == 0) return;
        ActivateEntry(_visible[_selected]);
    }

    void Open(SwitcherView view = SwitcherView.Full, bool warm = false)
    {
        if (_warming) Hide(); // the hotkey beat the warm-up: start over for real
        _warming = warm;
        _view = view;
        var settings = _host.Config.Switcher;
        // A new look needs new windows: their frame, corners and see-through are set when they are made.
        string look = SwitcherTheme.Key(settings.Appearance);
        if (look != _lookKey)
        {
            foreach (var p in _panels) { p.DisposeThumbnails(); p.Close(); }
            _panels.Clear();
            SwitcherTheme.Apply(settings.Appearance);
            _lookKey = look;
        }
        _monitors = Monitors.GetAll();
        var home = HomeMonitor(settings);
        var inFront = Native.GetForegroundWindow();
        if (Quick && settings.QuickView.ActiveMonitor) home = Monitors.ForWindow(inFront, _monitors) ?? home;
        SetUpPanels(settings.OnEachMonitor && !Quick ? _monitors : [home], home);
        _sections = !Quick && !settings.OnEachMonitor && settings.MonitorSections && _monitors.Count > 1;
        if (!warm) foreach (var p in _panels) p.StartBackdrop(); // frosted glass: read the screen while the cards are built

        LoadEntries();
        _filter = "";
        _expanded.Clear();
        foreach (var p in _panels) p.SetFilterText("");
        Rebuild();
        // Preselect the window you were on before the current one, so Win+Tab, Enter flips between two windows.
        // If the window you're in isn't listed (on the quick view's exclude list, say), the one before it comes first.
        bool leftOut = _leftOut.Contains(inFront);
        var second = _visible.OrderBy(e => e.Mru).Skip(leftOut ? 0 : 1).FirstOrDefault() ?? _visible.FirstOrDefault();
        _selected = second is null ? 0 : _visible.IndexOf(second);
        UpdateSelection();
        _media.ForgetTabs();
        UpdateMedia();
        _ = _media.RefreshAsync();
        _mediaTimer.Start();

        _busy = true;
        foreach (var p in _panels) p.ShowOnMonitor(reveal: !warm);
        if (!warm) _main.Activate(force: true);
        _busy = false;
        foreach (var p in _panels) p.RunLater(p.PlaceThumbnails);
    }

    public void Hide()
    {
        _mediaTimer.Stop();
        EndDrag();
        _pressed = null;
        foreach (var p in _panels) { p.DisposeThumbnails(); p.Hide(); }
    }

    /// <summary>The switcher's gear.</summary>
    internal void OpenSettings()
    {
        Hide();
        _host.OpenSettings();
    }

    void SetUpPanels(IReadOnlyList<MonitorInfo> monitors, MonitorInfo home)
    {
        while (_panels.Count > monitors.Count) { _panels[^1].Close(); _panels.RemoveAt(_panels.Count - 1); }
        while (_panels.Count < monitors.Count) _panels.Add(new SwitcherPanel(this) { OffScreen = _offScreen });
        bool each = monitors.Count > 1;
        for (int i = 0; i < monitors.Count; i++)
        {
            var p = _panels[i];
            p.Monitor = monitors[i];
            p.IsMain = monitors[i].Handle == home.Handle;
            p.SetQuick(Quick);
        }
        _main = _panels.FirstOrDefault(p => p.IsMain) ?? _panels[0];
        _main.IsMain = true;
        _desktops = _vd.IsAvailable ? _vd.GetDesktops() : [];
        foreach (var p in _panels)
            p.SetHeader(each ? MonitorLabel(p.Monitor) : "", p.IsMain && !Quick ? _desktops : null);
    }

    static string MonitorLabel(MonitorInfo m) => m.Title;

    [StructLayout(LayoutKind.Sequential)] struct PT { public int X, Y; }
    [DllImport("user32.dll")] static extern bool GetCursorPos(out PT p);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(PT p, uint flags);

    /// <summary>The monitor the switcher opens on (with one per monitor, the one that takes the keyboard).</summary>
    MonitorInfo HomeMonitor(SwitcherConfig settings)
    {
        GetCursorPos(out var pt);
        var underCursor = MonitorFromPoint(pt, Native.MONITOR_DEFAULTTONEAREST);
        var cursor = _monitors.FirstOrDefault(m => m.Handle == underCursor);
        var spec = (settings.ShowOn ?? "cursor").Trim();
        MonitorInfo? chosen = spec.ToLowerInvariant() switch
        {
            "" or "cursor" or "mouse" => cursor,
            "active" or "focus" => Monitors.ForWindow(Native.GetForegroundWindow(), _monitors),
            _ => Monitors.Resolve(spec, _monitors),
        };
        return chosen ?? cursor ?? _monitors.First();
    }

    // ---------- Data ----------

    /// <summary>App windows the last <see cref="LoadEntries"/> saw but didn't list.</summary>
    readonly HashSet<IntPtr> _leftOut = new();

    void LoadEntries()
    {
        _leftOut.Clear();
        var cfg = _host.Config;
        var quick = cfg.Switcher.QuickView;
        uint ownPid = (uint)Environment.ProcessId;
        var current = _desktops.FirstOrDefault(d => d.IsCurrent);
        var ruleGroupOrder = cfg.Rules.Where(r => r.Group is not null && !r.Disabled).Select(r => r.Group!).Distinct().ToList();

        var list = new List<Entry>();
        int mru = 0;
        foreach (var w in WindowEnumerator.GetAppWindows())
        {
            _leftOut.Add(w.Handle);
            if (Quick && quick.Limit > 0 && list.Count == quick.Limit) continue; // they come most recent first
            if (w.ProcessId == ownPid && w.Handle != TestWindow) continue;
            if (Quick && (quick.SkipMinimized && w.Minimized || quick.Excludes(w))) continue;
            var resolved = cfg.Resolve(w);
            if (resolved.HideFromSwitcher) continue;
            bool pinned = _vd.IsAvailable && _vd.IsWindowPinned(w.Handle);
            var did = _vd.GetWindowDesktopId(w.Handle);
            var desktop = _desktops.FirstOrDefault(d => d.Id == did);
            if (!(Quick ? quick.AllDesktops : cfg.Switcher.AllDesktops) && !pinned && desktop is not null && desktop.Id != current?.Id) continue;
            var monitor = Monitors.ForWindow(w.Handle, _monitors);
            if (Quick && quick.ActiveMonitor && monitor?.Handle != _main.Monitor.Handle) continue;

            string group = Quick ? "" : cfg.Switcher.GroupBy.ToLowerInvariant() switch
            {
                "none" => "",
                "desktop" => pinned ? "All desktops" : desktop is null ? "Other" : $"{desktop.Number}  {desktop.Name}",
                "app" => resolved.Group ?? (w.ProcessName.Length > 0 ? w.ProcessName : "Other"),
                _ => resolved.Group ?? "Windows",
            };
            _leftOut.Remove(w.Handle);
            list.Add(new Entry
            {
                Window = w, Group = group, Desktop = desktop, Pinned = pinned, Mru = mru++,
                Monitor = monitor,
            });
        }

        // Order groups: rule-defined groups in config order, then the rest by their most recent window.
        int GroupRank(string g)
        {
            int i = ruleGroupOrder.IndexOf(g);
            return i >= 0 ? i : ruleGroupOrder.Count;
        }
        var ordered = Quick ? list // most recent first, nothing else
            : cfg.Switcher.GroupBy.Equals("desktop", StringComparison.OrdinalIgnoreCase)
            ? list.OrderBy(e => e.Pinned ? 0 : e.Desktop?.Number ?? 99).ThenBy(e => e.Mru).ToList()
            : list.GroupBy(e => e.Group)
                  .OrderBy(g => g.Key == "Windows" ? 1 : 0).ThenBy(g => GroupRank(g.Key)).ThenBy(g => g.Min(e => e.Mru))
                  .SelectMany(g => g.OrderBy(e => e.Mru)).ToList();
        // Split by monitor (a stable sort, so the grouping above holds within each monitor).
        if (_sections || _panels.Count > 1) ordered = ordered.OrderBy(e => e.Monitor?.Number ?? 99).ToList();

        foreach (var e in ordered)
            e.Panel = _panels.FirstOrDefault(p => p.Monitor.Handle == e.Monitor?.Handle && _panels.Count > 1) ?? _main;
        _all = ordered;
    }

    // ---------- UI ----------

    internal void SetFilter(string text, SwitcherPanel source)
    {
        if (text == _filter) return;
        _filter = text;
        foreach (var p in _panels) if (p != source) p.SetFilterText(text);
        Rebuild();
        if (text.Length > 0) { _selected = 0; UpdateSelection(); }
    }

    /// <summary>The groups opened up with their "Show all" button, until the switcher is next opened.</summary>
    readonly HashSet<string> _expanded = new();

    /// <summary>A group is per monitor where the switcher is split by monitor.</summary>
    string GroupKey(Entry e) => $"{(_sections || _panels.Count > 1 ? e.Monitor?.Handle ?? IntPtr.Zero : IntPtr.Zero)}|{e.Group}";

    internal bool IsExpanded(Entry e) => _expanded.Contains(GroupKey(e));

    /// <summary>Shows all of a limited group's windows, or only its most recent again.</summary>
    internal void ToggleGroup(Entry e)
    {
        if (e.GroupLimit == 0) return;
        string key = GroupKey(e);
        if (!_expanded.Remove(key)) _expanded.Add(key);
        var keep = _visible.Count > 0 ? _visible[_selected] : null;
        Rebuild();
        int i = keep is null ? -1 : _visible.IndexOf(keep);
        if (i < 0) i = _visible.FindIndex(x => GroupKey(x) == key); // the highlighted window was folded away
        if (i >= 0) { _selected = i; UpdateSelection(); }
        foreach (var p in _panels) p.RunLater(p.Recenter);
    }

    void Rebuild()
    {
        var words = _filter.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var matches = _all.Where(e => words.All(w =>
            e.Window.Title.Contains(w, StringComparison.OrdinalIgnoreCase) ||
            e.Window.ProcessName.Contains(w, StringComparison.OrdinalIgnoreCase) ||
            e.Group.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
        // A group with a limit shows its most recent windows (they are in that order); typing searches them all.
        foreach (var g in matches.GroupBy(GroupKey))
        {
            string name = g.First().Group;
            int total = g.Count();
            int limit = _filter.Length > 0 || name.Length == 0 ? 0 : _host.Config.Switcher.LookFor(name).Limit;
            if (limit >= total) limit = 0;
            bool collapsed = limit > 0 && !_expanded.Contains(g.Key);
            int i = 0;
            foreach (var e in g)
            {
                e.GroupTotal = total;
                e.GroupLimit = limit;
                e.Collapsed = collapsed && i++ >= limit;
            }
        }
        _visible = matches.Where(e => !e.Collapsed).ToList();

        foreach (var p in _panels)
        {
            string empty = _filter.Length > 0 ? "No matching windows" : _panels.Count > 1 ? "No windows on this monitor" : "No windows";
            p.Render(_visible.Where(e => e.Panel == p).ToList(), _sections, _host.Config.Switcher, empty);
        }
        _selected = Math.Clamp(_selected, 0, Math.Max(0, _visible.Count - 1));
        UpdateSelection();
        foreach (var p in _panels) p.RunLater(p.PlaceThumbnails); // the top edge stays put while you filter
    }

    void UpdateSelection()
    {
        for (int i = 0; i < _visible.Count; i++)
        {
            var card = _visible[i].Card;
            if (card is null) continue;
            bool sel = i == _selected;
            card.BorderBrush = sel ? SwitcherPanel.Accent : Brushes.Transparent;
            if (sel) card.BringIntoView();
        }
    }

    void Select(Entry e)
    {
        int i = _visible.IndexOf(e);
        if (i < 0) return;
        _selected = i;
        UpdateSelection();
    }

    void Move(int delta)
    {
        if (_visible.Count == 0) return;
        _selected = (_selected + delta + _visible.Count) % _visible.Count;
        UpdateSelection();
    }

    /// <summary>Moves to the nearest card in the row above or below, within the same switcher window.</summary>
    void MoveVertical(int dir)
    {
        if (_visible.Count == 0) return;
        var panel = _visible[_selected].Panel;
        Point Center(Entry e) => e.Card.TransformToAncestor(panel).Transform(new Point(e.Card.ActualWidth / 2, e.Card.ActualHeight / 2));
        var cur = Center(_visible[_selected]);
        var candidates = _visible.Select((e, i) => (e, i)).Where(c => c.e.Panel == panel)
            .Select(c => (c.i, p: Center(c.e)))
            .Where(c => dir < 0 ? c.p.Y < cur.Y - 10 : c.p.Y > cur.Y + 10).ToList();
        if (candidates.Count == 0) return;
        double rowY = dir < 0 ? candidates.Max(c => c.p.Y) : candidates.Min(c => c.p.Y);
        _selected = candidates.Where(c => Math.Abs(c.p.Y - rowY) < 10).OrderBy(c => Math.Abs(c.p.X - cur.X)).First().i;
        UpdateSelection();
    }

    internal void OnKey(KeyEventArgs e, SwitcherPanel panel)
    {
        if (_menuOpen) return; // the menu handles its own keys
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        bool ctrl = (mods & ModifierKeys.Control) != 0;
        switch (key)
        {
            case Key.Escape when _dragging is not null: EndDrag(); break;
            case Key.Escape: Hide(); break;
            case Key.Enter: if (_visible.Count > 0) ActivateEntry(_visible[_selected]); break;
            case Key.Right: Move(1); break;
            case Key.Left: Move(-1); break;
            case Key.Tab: Move((mods & ModifierKeys.Shift) != 0 ? -1 : 1); break;
            case Key.Down: MoveVertical(1); break;
            case Key.Up: MoveVertical(-1); break;
            case Key.E when ctrl && _visible.Count > 0: ToggleGroup(_visible[_selected]); break;
            case Key.Delete when _visible.Count > 0: CloseEntry(_visible[_selected]); break;
            case Key.Apps or Key.F10 when _visible.Count > 0 && (key == Key.Apps || (mods & ModifierKeys.Shift) != 0):
                ShowMenu(_visible[_selected], atMouse: false);
                break;
            case >= Key.D1 and <= Key.D9 when ctrl:
                int n = key - Key.D1;
                if (n < _desktops.Count) SwitchDesktop(_desktops[n].Id);
                break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>Closes the switcher when focus has gone to something that isn't one of its windows or menus.</summary>
    internal void OnPanelDeactivated()
    {
        if (_panels.Count == 0) return;
        _panels[0].Dispatcher.BeginInvoke(() =>
        {
            if (!_busy && !_menuOpen && IsOpen && !_panels.Any(p => p.IsActive)) Hide();
        }, DispatcherPriority.Background);
    }

    /// <summary>Reloads the windows after a change, keeping the same window selected.</summary>
    void Refresh(IntPtr keep)
    {
        if (!IsOpen) return;
        _desktops = _vd.IsAvailable ? _vd.GetDesktops() : [];
        _main.SetHeader(_panels.Count > 1 ? MonitorLabel(_main.Monitor) : "", Quick ? null : _desktops);
        LoadEntries();
        Rebuild();
        int i = _visible.FindIndex(e => e.Window.Handle == keep);
        if (i >= 0) { _selected = i; UpdateSelection(); }
    }

    /// <summary>Refreshes once windows have had a moment to move.</summary>
    void RefreshSoon(IntPtr keep, int ms = 350)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); Refresh(keep); };
        timer.Start();
    }

    // ---------- Actions ----------

    internal void ActivateEntry(Entry e)
    {
        var hwnd = e.Window.Handle;
        bool otherDesktop = !e.Pinned && e.Desktop is { IsCurrent: false };
        Hide();
        if (!Native.IsWindow(hwnd)) return;
        if (otherDesktop)
        {
            // Explorer's own "switch to this view" changes desktop and focuses the window in one step, but slides.
            if (_host.Config.InstantDesktopSwitch || !_vd.ActivateWindow(hwnd))
            {
                _vd.SwitchTo(e.Desktop!.Id);
                ShellInterop.ForceForeground(hwnd);
            }
        }
        else ShellInterop.ForceForeground(hwnd);
    }

    internal void CloseEntry(Entry e)
    {
        ShellInterop.CloseWindow(e.Window.Handle);
        e.Thumb?.Dispose();
        e.Thumb = null;
        _all.Remove(e);
        Rebuild();
    }

    internal void SwitchDesktop(Guid id)
    {
        Hide();
        _vd.SwitchTo(id);
    }

    // ---------- Developer render ----------

    /// <summary>Opens the switcher off-screen without taking focus, for <see cref="DevTools"/>.</summary>
    internal IReadOnlyList<SwitcherPanel> OpenOffScreen(SwitcherView view = SwitcherView.Full)
    {
        _offScreen = true;
        foreach (var p in _panels) p.OffScreen = true;
        Open(view);
        return _panels;
    }

    internal IReadOnlyList<Entry> VisibleEntries => _visible;
    internal Entry? SelectedEntry => _visible.ElementAtOrDefault(_selected);
    internal IReadOnlyList<SwitcherPanel> Panels => _panels;

    /// <summary>For <see cref="DevTools"/>: one of Deskwise's own windows to list (its others never are).</summary>
    internal IntPtr TestWindow { get; set; }
}
