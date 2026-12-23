using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Deskwise.Core.Engine;
using Deskwise.Core.Interop;
using Deskwise.Core.Rules;
using Deskwise.Core.Windowing;
using Deskwise.Editor;
using Deskwise.Switcher;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace Deskwise;

/// <summary>Tray app: runs the rule engine, the switcher hotkey and config hot-reload.</summary>
public partial class App : Application, ISwitcherHost
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string SingleInstanceName = @"Local\Deskwise.SingleInstance";

    Mutex? _single;
    bool _settingsDeleted; // after "Remove Deskwise from this PC…" deleted them: write no more log lines
    VirtualDesktopService _vd = null!;
    RuleEngine _engine = null!;
    KeyboardHook _hook = null!;
    WindowSwitcher _switcher = null!;
    Forms.NotifyIcon _tray = null!;
    readonly LayoutKeeper _layout = new();
    DispatcherTimer? _layoutTimer;
    bool _moveFollows;
    FileSystemWatcher? _watcher;
    DispatcherTimer _reloadTimer = null!;
    int _reloadRetries;
    string _configPath = ConfigStore.DefaultPath;
    readonly List<string> _recent = new();
    RulesEditorWindow? _editor;
    string? _loadedText; // the config file text currently in effect, to ignore saves that change nothing

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string? renderEditorTo = null, renderSwitcherTo = null, testAltTabTo = null;
        // The editor runs this as administrator to change which display a touchscreen's touches go to.
        if (e.Args is ["--map-touch", var device, var display]) { Shutdown(Touch.TouchScreens.ApplyMapping(device, display)); return; }
        for (int i = 0; i < e.Args.Length - 1; i++)
        {
            if (e.Args[i] == "--config") _configPath = Path.GetFullPath(e.Args[i + 1]);
            if (e.Args[i] == "--render-editor") renderEditorTo = Path.GetFullPath(e.Args[i + 1]);
            if (e.Args[i] == "--render-switcher") renderSwitcherTo = Path.GetFullPath(e.Args[i + 1]);
            if (e.Args[i] == "--test-alt-tab") testAltTabTo = Path.GetFullPath(e.Args[i + 1]);
            if (e.Args[i] == "--render-media") { DevTools.RenderMedia(_configPath, Path.GetFullPath(e.Args[i + 1])); Shutdown(); return; }
            if (e.Args[i] == "--render-tray") { DevTools.RenderTrayMenu(BuildTrayMenu(), Path.GetFullPath(e.Args[i + 1])); Shutdown(); return; }
            if (e.Args[i] == "--test-touch") { DevTools.TestTouch(Path.GetFullPath(e.Args[i + 1])); Shutdown(); return; }
            if (e.Args[i] == "--render-looks") { DevTools.RenderLooks(_configPath, Path.GetFullPath(e.Args[i + 1])); Shutdown(); return; }
            if (e.Args[i] == "--test-new-windows") { DevTools.TestNewWindows(_configPath, Path.GetFullPath(e.Args[i + 1])); Shutdown(); return; }
            if (e.Args[i] == "--open-test-windows") { DevTools.OpenTestWindows(int.Parse(e.Args[i + 1])); Shutdown(); return; }
            // Windows starts this for a clicked link when Deskwise is the default for links.
            if (e.Args[i] == "--open-link") { Shutdown(Links.LinkOpener.Open(e.Args[i + 1], _configPath)); return; }
            if (e.Args[i] == "--test-links") { DevTools.TestLinks(Path.GetFullPath(e.Args[i + 1])); Shutdown(); return; }
            if (e.Args[i] == "--open-test-window") { ExtraTests.OpenOne(e.Args[i + 1]); Shutdown(); return; }
            if (e.Args[i] == "--probe-backdrop") { BackdropProbe.Run(Path.GetFullPath(e.Args[i + 1])); Shutdown(); return; }
            if (e.Args[i] == "--test-see-through") { SeeThroughTest.Run(_configPath, Path.GetFullPath(e.Args[i + 1])); Shutdown(); return; }
            if (e.Args[i] == "--test-extras") { ExtraTests.Run(Path.GetFullPath(e.Args[i + 1])); Shutdown(); return; }
            if (e.Args[i] == "--test-drag") { DevTools.TestDrag(_configPath, Path.GetFullPath(e.Args[i + 1])); Shutdown(); return; }
            if (e.Args[i] == "--test-mute") { DevTools.TestMute(e.Args[i + 1]); Shutdown(); return; }
            if (e.Args[i] == "--media-probe") { DevTools.MediaProbe(Path.GetFullPath(e.Args[i + 1])); Shutdown(); return; }
        }
        // Developer renders run alongside a running Deskwise and change nothing on screen.
        if (renderEditorTo is not null) { DevTools.RenderEditor(_configPath, renderEditorTo); Shutdown(); return; }
        if (renderSwitcherTo is not null) { DevTools.RenderSwitcher(_configPath, renderSwitcherTo); Shutdown(); return; }
        if (testAltTabTo is not null) { DevTools.TestAltTab(testAltTabTo); Shutdown(); return; }

        // The tray menu's "Remove Deskwise from this PC…", for when Deskwise isn't running. --quiet asks nothing and
        // keeps the settings unless --delete-settings is given too; the exit code says whether it all went.
        if (e.Args.Contains("--uninstall"))
        {
            bool quiet = e.Args.Contains("--quiet");
            if (Mutex.TryOpenExisting(SingleInstanceName, out var running))
            {
                running.Dispose();
                if (!quiet) MessageBox.Show("Deskwise is running. Use Remove Deskwise from this PC… instead, under Utilities in its tray menu.", "Remove Deskwise");
                Shutdown(2);
                return;
            }
            if (quiet) Shutdown(Removal.Remove(_configPath, e.Args.Contains("--delete-settings")).Count == 0 ? 0 : 1);
            else Shutdown(Removal.AskAndRemove(_configPath, () => { }) ? 0 : 1);
            return;
        }

        _single = new Mutex(true, SingleInstanceName, out bool first);
        if (!first) { Shutdown(); return; }

        RuleConfig config;
        try { config = ConfigStore.Load(_configPath); _loadedText = File.ReadAllText(_configPath); }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not read {_configPath}:\n\n{ex.Message}\n\nStarting with no rules.", "Deskwise");
            config = new RuleConfig();
        }

        Monitors.SetNames(config.MonitorNames);
        _vd = new VirtualDesktopService();
        _engine = new RuleEngine(_vd, config);
        _engine.Log += Remember;
        Remember($"Started. Config {_configPath}; virtual desktops: {(_vd.IsAvailable ? _vd.LayoutName : "unavailable")}.");
        _switcher = new WindowSwitcher(_vd, this);
        _hook = new KeyboardHook(Dispatcher);
        _hook.Pressed += (view, reverse) => _switcher.Toggle(view, reverse);
        _hook.Released += _switcher.ModifierReleased;
        _hook.ClaimAltTab = () => _switcher.WantsAltTab;
        _hook.DesktopArrow += SwitchAdjacentDesktop;
        _hook.DesktopNumber += DesktopKey;
        _layout.Log += Remember;
        _layoutTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _layoutTimer.Tick += (_, _) => { try { _layout.Tick(); } catch (Exception ex) { Remember($"Layout: {ex.Message}"); } };
        _layoutTimer.Start();
        // Raised on another thread; the keeper belongs to this one.
        SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
        SystemEvents.PowerModeChanged += OnPowerChanged;

        CreateTray();
        if (!_vd.IsAvailable)
            Notify("Virtual desktop API not available on this Windows build; desktop rules are off. Monitor rules and the switcher still work.", Forms.ToolTipIcon.Warning);

        ApplySwitcherSettings(config);
        _engine.Start();
        WatchConfig();
        if (e.Args.Contains("--edit")) OpenEditor();
        // Build the switcher once, unseen, so its first real open is as quick as the rest.
        Dispatcher.BeginInvoke(() => _switcher.WarmUp(), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    void OnDisplaysChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(_layout.DisplayChanged);
    void OnPowerChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) Dispatcher.BeginInvoke(_layout.DisplayChanged);
    }

    /// <summary>A desktop shortcut: go to desktop <paramref name="number"/>, or send the window in front there.</summary>
    void DesktopKey(int number, bool move)
    {
        try
        {
            var desktops = _vd.GetDesktops();
            if (number > desktops.Count) return;
            var target = desktops[number - 1];
            if (!move)
            {
                if (target.IsCurrent) return;
                if (_switcher.IsOpen) _switcher.Hide();
                _vd.SwitchTo(target.Id);
                return;
            }
            var hwnd = Native.GetForegroundWindow();
            if (!WindowEnumerator.IsAppWindow(hwnd) || WindowInfo.From(hwnd) is not { } w || w.ProcessId == (uint)Environment.ProcessId) return;
            if (_vd.IsWindowPinned(hwnd)) { Notify($"{w.ProcessName} is shown on every desktop, so it can't be sent to one.", Forms.ToolTipIcon.Info); return; }
            if (_vd.GetWindowDesktopId(hwnd) == target.Id) return;
            if (!_vd.MoveWindowToDesktop(hwnd, target.Id)) { Remember($"Could not move {w} to desktop {target.Number} (Explorer refused it)."); return; }
            Remember($"Sent {w} to desktop {target.Number} '{target.Name}' (shortcut)");
            if (_moveFollows)
            {
                _vd.SwitchTo(target.Id);
                ShellInterop.ForceForeground(hwnd);
            }
            else
            {
                // The keyboard would otherwise stay with a window that is no longer here.
                var next = WindowEnumerator.GetAppWindows().FirstOrDefault(x => x.Handle != hwnd && !x.OnOtherDesktop && !x.Minimized && x.ProcessId != (uint)Environment.ProcessId);
                if (next is not null) ShellInterop.ForceForeground(next.Handle);
            }
        }
        catch (Exception ex) { Remember($"Desktop shortcut failed: {ex.Message}"); }
    }

    void ApplySwitcherSettings(RuleConfig config)
    {
        Monitors.SetNames(config.MonitorNames);
        _layout.Enabled = config.RestoreLayout;
        _moveFollows = config.DesktopKeys?.MoveFollows ?? false;
        _hook.DesktopSwitchKeys = _hook.DesktopMoveKeys = null;
        if (_vd.IsAvailable && config.DesktopKeys is { IsEmpty: false } keys)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(keys.Switch)) _hook.DesktopSwitchKeys = Hotkey.ParseModifiers(keys.Switch);
                if (!string.IsNullOrWhiteSpace(keys.Move)) _hook.DesktopMoveKeys = Hotkey.ParseModifiers(keys.Move);
                if (_hook.DesktopSwitchKeys is { } s && _hook.DesktopMoveKeys is { } m && s with { VirtualKey = 0 } == m with { VirtualKey = 0 })
                {
                    _hook.DesktopMoveKeys = null;
                    Notify("Desktop shortcuts: switching and sending a window use the same keys, so only switching is on.", Forms.ToolTipIcon.Warning);
                }
            }
            catch (Exception ex) { Notify($"Desktop shortcuts: {ex.Message}", Forms.ToolTipIcon.Error); }
        }
        _hook.TakeDesktopArrows = config.InstantDesktopSwitch && _vd.IsAvailable;
        _hook.Hotkey = null;
        _hook.AltTab = _hook.WinTab = KeyAction.Windows;
        if (config.Switcher.Enabled)
        {
            if (config.Switcher.ExtraHotkey is { } extra)
            {
                try { _hook.Hotkey = Hotkey.Parse(extra); }
                catch (Exception ex) { Notify($"Switcher shortcut: {ex.Message}", Forms.ToolTipIcon.Error); }
            }
            _hook.AltTab = KeyActionFor(config.Switcher.AltTabAction, windows: "alttab");
            _hook.WinTab = KeyActionFor(config.Switcher.WinTabAction, windows: "taskview");
        }
        if (!_hook.Needed) { _hook.Dispose(); return; }
        try { _hook.Start(); }
        catch (Exception ex) { Notify(ex.Message, Forms.ToolTipIcon.Error); }
    }

    /// <param name="windows">The setting that means the key's own Windows switcher.</param>
    static KeyAction KeyActionFor(string setting, string windows) => setting switch
    {
        "quick" => KeyAction.Quick,
        "full" => KeyAction.Full,
        _ => setting == windows ? KeyAction.Windows : KeyAction.Other,
    };

    /// <summary>Ctrl+Win+Left/Right with instant switching on: the next desktop over, without the slide.</summary>
    void SwitchAdjacentDesktop(int dir)
    {
        try
        {
            var desktops = _vd.GetDesktops();
            int i = desktops.ToList().FindIndex(d => d.IsCurrent) + dir;
            if (i < 0 || i >= desktops.Count) return; // like Windows: no wrapping round
            if (_switcher.IsOpen) _switcher.Hide();
            _vd.SwitchTo(desktops[i].Id);
        }
        catch (Exception ex) { Remember($"Desktop switch failed: {ex.Message}"); }
    }

    // ---------- Config ----------

    void WatchConfig()
    {
        _reloadTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _reloadTimer.Tick += (_, _) => { _reloadTimer.Stop(); Reload(); };
        var dir = Path.GetDirectoryName(_configPath)!;
        _watcher = new FileSystemWatcher(dir, Path.GetFileName(_configPath))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            EnableRaisingEvents = true,
        };
        void Changed(object? s, FileSystemEventArgs a) => Dispatcher.BeginInvoke(() => { _reloadTimer.Stop(); _reloadTimer.Start(); });
        _watcher.Changed += Changed;
        _watcher.Created += Changed;
        _watcher.Renamed += (s, a) => Changed(s, a);
        // Windows dropped some change notices; one may have been ours.
        _watcher.Error += (_, _) => Dispatcher.BeginInvoke(() => { _reloadTimer.Stop(); _reloadTimer.Start(); });
    }

    /// <param name="fromEditor">The editor just saved; it reports success itself, so no balloon.</param>
    /// <param name="quiet">No balloon (the change came from the switcher, which shows its own result).</param>
    void Reload(bool fromEditor = false, bool quiet = false)
    {
        try
        {
            var text = File.ReadAllText(_configPath);
            if (text == _loadedText) { _reloadRetries = 0; return; } // e.g. the watcher seeing the editor's own save
            var config = ConfigStore.Load(_configPath);
            _reloadRetries = 0;
            _loadedText = text;
            _engine.UpdateConfig(config);
            ApplySwitcherSettings(config);
            if (_editor is { IsDirty: false } && !fromEditor) _editor.LoadFromDisk();
            // Builds the switcher again unseen, so a new look doesn't slow its next open.
            Dispatcher.BeginInvoke(() => _switcher.WarmUp(), DispatcherPriority.ApplicationIdle);
            if (!fromEditor && !quiet) Notify($"Config reloaded: {config.Rules.Count(r => !r.Disabled)} active rules.", Forms.ToolTipIcon.Info);
        }
        catch (IOException) when (_reloadRetries < 5)
        {
            // Another program is still writing the file, or is swapping in a new one.
            _reloadRetries++;
            _reloadTimer.Stop();
            _reloadTimer.Start();
        }
        catch (Exception ex)
        {
            _reloadRetries = 0;
            Notify($"Config not loaded, keeping the previous one:\n{ex.Message}", Forms.ToolTipIcon.Error);
        }
    }

    // ---------- Switcher host ----------

    RuleConfig ISwitcherHost.Config => _engine.Config;

    RuleConfig? ISwitcherHost.ChangeRules(Func<RuleConfig, bool> change)
    {
        RuleConfig config;
        try { config = ConfigStore.Load(_configPath); }
        catch (Exception ex)
        {
            Notify($"Nothing changed: the config file has an error. Fix it or open Settings.\n{ex.Message}", Forms.ToolTipIcon.Warning);
            return null;
        }
        if (!change(config)) return null;
        try { ConfigStore.Save(_configPath, config); }
        catch (Exception ex)
        {
            Notify($"Could not save the rule: {ex.Message}", Forms.ToolTipIcon.Error);
            return null;
        }
        Remember("Rules changed from the switcher.");
        if (_editor is { IsDirty: true })
            Notify("Saved. The settings window has unsaved changes; saving them there will replace this change.", Forms.ToolTipIcon.Warning);
        Reload(quiet: true);
        return config;
    }

    void ISwitcherHost.EditRule(WindowInfo window, RuleScope scope, string appName)
    {
        OpenEditor();
        _editor?.ShowRuleFor(window, scope, appName);
    }

    void ISwitcherHost.OpenSettings() => OpenEditor();

    void ISwitcherHost.Notify(string message, bool warning) =>
        Notify(message, warning ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);

    void OpenEditor()
    {
        if (_editor is null)
        {
            _editor = new RulesEditorWindow(_vd, _configPath, () => _engine.Config, _ => Reload(fromEditor: true));
            _editor.Closed += (_, _) => _editor = null;
            _editor.Show();
        }
        if (_editor.WindowState == WindowState.Minimized) _editor.WindowState = WindowState.Normal;
        _editor.Activate();
    }

    // ---------- Tray ----------

    Forms.ContextMenuStrip BuildTrayMenu()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open switcher", null, (_, _) => _switcher.Toggle(SwitcherView.Full, false));
        menu.Items.Add("Settings…", null, (_, _) => OpenEditor());
        var pause = new Forms.ToolStripMenuItem("Pause rules") { CheckOnClick = true };
        pause.CheckedChanged += (_, _) => _engine.Paused = pause.Checked;
        menu.Items.Add(pause);
        var recent = new Forms.ToolStripMenuItem("Recent activity");
        recent.DropDownOpening += (_, _) =>
        {
            recent.DropDownItems.Clear();
            if (_recent.Count == 0) recent.DropDownItems.Add(new Forms.ToolStripMenuItem("Nothing yet") { Enabled = false });
            foreach (var line in Enumerable.Reverse(_recent)) recent.DropDownItems.Add(new Forms.ToolStripMenuItem(line) { Enabled = false });
        };
        recent.DropDownItems.Add("…");
        menu.Items.Add(recent);
        var utilities = new Forms.ToolStripMenuItem("Utilities");
        utilities.DropDownItems.Add("Open config file", null, (_, _) => Process.Start(new ProcessStartInfo(_configPath) { UseShellExecute = true }));
        var startup = new Forms.ToolStripMenuItem("Start with Windows") { Checked = IsStartupEnabled() };
        startup.Click += (_, _) => { SetStartup(!startup.Checked); startup.Checked = IsStartupEnabled(); };
        utilities.DropDownItems.Add(startup);
        utilities.DropDownItems.Add(new Forms.ToolStripSeparator());
        utilities.DropDownItems.Add("Remove Deskwise from this PC…", null, (_, _) => RemoveFromPc());
        menu.Items.Add(utilities);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Shutdown());
        return menu;
    }

    void CreateTray()
    {
        _tray = new Forms.NotifyIcon
        {
            Icon = MakeTrayIcon(),
            Text = "Deskwise",
            ContextMenuStrip = BuildTrayMenu(),
            Visible = true,
        };
        _tray.MouseClick += (_, a) => { if (a.Button == Forms.MouseButtons.Left) _switcher.Toggle(SwitcherView.Full, false); };
    }

    /// <summary>Four small panes, drawn at runtime so the project needs no binary assets.</summary>
    static Drawing.Icon MakeTrayIcon()
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var on = new Drawing.SolidBrush(Drawing.Color.FromArgb(0x5B, 0x9B, 0xFF));
            using var off = new Drawing.SolidBrush(Drawing.Color.FromArgb(0xC8, 0xC8, 0xD0));
            g.FillRectangle(on, 2, 2, 13, 13);
            g.FillRectangle(off, 17, 2, 13, 13);
            g.FillRectangle(off, 2, 17, 13, 13);
            g.FillRectangle(off, 17, 17, 13, 13);
        }
        return Drawing.Icon.FromHandle(bmp.GetHicon());
    }

    void Remember(string line)
    {
        var entry = $"{DateTime.Now:HH:mm}  {line}";
        if (entry.Length > 120) entry = entry[..117] + "…";
        _recent.Add(entry);
        if (_recent.Count > 15) _recent.RemoveAt(0);
        Debug.WriteLine(line);
        if (!_settingsDeleted) try
        {
            var log = Path.Combine(Path.GetDirectoryName(_configPath)!, "deskwise.log");
            if (File.Exists(log) && new FileInfo(log).Length > 1_000_000) File.Delete(log);
            File.AppendAllText(log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}{Environment.NewLine}");
        }
        catch (IOException) { /* logging is best effort */ }
        if (line.StartsWith("Warning") || line.StartsWith("Error") || line.StartsWith("Could not"))
            Notify(line, Forms.ToolTipIcon.Warning);
    }

    void Notify(string text, Forms.ToolTipIcon icon)
    {
        if (_tray is null) return;
        _tray.ShowBalloonTip(4000, "Deskwise", text.Length > 250 ? text[..247] + "…" : text, icon);
    }

    /// <summary>Undoes what Deskwise set up in Windows, after asking, and quits.</summary>
    void RemoveFromPc()
    {
        bool removed = Removal.AskAndRemove(_configPath, () =>
        {
            // Stop anything that would write the settings folder back: the config watcher's reload and the log.
            _watcher?.Dispose();
            _watcher = null;
            _reloadTimer.Stop();
            _settingsDeleted = true;
        });
        if (removed) Shutdown();
    }

    static string ExePath => Environment.ProcessPath!;

    static bool IsStartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue("Deskwise") is string s && s.Contains(ExePath, StringComparison.OrdinalIgnoreCase);
    }

    static void SetStartup(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue("Deskwise", $"\"{ExePath}\"");
        else key.DeleteValue("Deskwise", false);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
        SystemEvents.PowerModeChanged -= OnPowerChanged;
        _layoutTimer?.Stop();
        _watcher?.Dispose();
        _hook?.Dispose();
        _engine?.Dispose();
        _vd?.Dispose();
        if (_tray is not null) { _tray.Visible = false; _tray.Dispose(); }
        _single?.Dispose();
        base.OnExit(e);
    }
}
