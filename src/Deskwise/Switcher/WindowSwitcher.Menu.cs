using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Deskwise.Core.Rules;
using Deskwise.Core.Windowing;
using Deskwise.Media;

namespace Deskwise.Switcher;

/// <summary>
/// The right-click menu on a window card: things to do to this window now (desktop, all desktops, monitor, close),
/// and "Always for …" submenus that save a rule for the window's app, or for the site a browser window shows.
/// </summary>
public sealed partial class WindowSwitcher
{
    bool _menuOpen;
    static ResourceDictionary? _menuTheme;
    static readonly Dictionary<string, string> AppNames = new(StringComparer.OrdinalIgnoreCase);

    internal void ShowMenu(Entry e, bool atMouse)
    {
        Select(e);
        var menu = BuildMenu(e);
        menu.PlacementTarget = e.Card;
        menu.Placement = atMouse ? PlacementMode.MousePoint : PlacementMode.Bottom;
        menu.Closed += (_, _) =>
        {
            _menuOpen = false;
            // If the menu closed because you clicked outside the switcher, close the switcher too.
            OnPanelDeactivated();
        };
        _menuOpen = true;
        menu.IsOpen = true;
    }

    /// <summary>A friendly app name: the program's description ("Google Chrome"), else its file name ("chrome").</summary>
    internal static string AppName(WindowInfo w)
    {
        if (w.ProcessPath is null) return w.ProcessName;
        if (AppNames.TryGetValue(w.ProcessPath, out var cached)) return cached;
        string name = w.ProcessName;
        try
        {
            var desc = FileVersionInfo.GetVersionInfo(w.ProcessPath).FileDescription?.Trim();
            if (desc is { Length: > 0 and <= 40 } && !desc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = desc;
        }
        catch { /* keep the file name */ }
        return AppNames[w.ProcessPath] = name;
    }

    internal ContextMenu BuildMenu(Entry e)
    {
        var w = e.Window;
        var app = AppName(w);
        var menu = new ContextMenu();
        if (Theme() is { } theme) menu.Resources.MergedDictionaries.Add(theme);

        var open = Item("Switch to this window", () => ActivateEntry(e));
        open.FontWeight = FontWeights.SemiBold;
        open.InputGestureText = "Enter";
        menu.Items.Add(open);
        menu.Items.Add(new Separator());

        // Sound and media.
        int before = menu.Items.Count;
        if (e.Media?.Source is { } src)
        {
            bool playing = src.Status == MediaStatus.Playing;
            string what = src.Title.Length > 0 ? $" “{Shorten(src.Title, 40)}”" : "";
            var toggle = Item((playing ? "Pause" : "Play") + what, () => MediaAction(src.Session.TryTogglePlayPauseAsync()));
            toggle.ToolTip = (src.IsCurrent ? "The media keys control this player. " : "")
                + (e.Media.AppLevel ? $"It's in one of {app}'s windows; Windows doesn't say which." : "");
            if (toggle.ToolTip is "") toggle.ToolTip = null;
            menu.Items.Add(toggle);
            if (src.CanSkip) menu.Items.Add(Item("Next track", () => MediaAction(src.Session.TrySkipNextAsync())));
        }
        if (e.Media is { HasAudio: true } audio)
        {
            var mute = Item(audio.Muted ? $"Unmute {app}" : $"Mute {app}", () => SetMuted(audio, !audio.Muted));
            mute.ToolTip = $"Mutes {app} in the volume mixer: all its windows, until you unmute it.";
            menu.Items.Add(mute);
        }
        if (menu.Items.Count > before) menu.Items.Add(new Separator());

        // This window, now.
        var desktops = Sub("Move to desktop");
        desktops.IsEnabled = _vd.IsAvailable && _desktops.Count > 0;
        foreach (var d in _desktops)
        {
            var id = d.Id;
            desktops.Items.Add(Item($"{d.Number}  {d.Name}", () => MoveToDesktop(e, id), check: !e.Pinned && e.Desktop?.Id == d.Id));
        }
        desktops.Items.Add(new Separator());
        desktops.Items.Add(Item("New desktop", () => MoveToDesktop(e, _vd.CreateDesktop())));
        menu.Items.Add(desktops);

        var pin = Item("Show on all desktops", () => SetPinned(e, !e.Pinned), check: e.Pinned);
        pin.IsEnabled = _vd.IsAvailable;
        menu.Items.Add(pin);

        if (_monitors.Count > 1)
        {
            var monitors = Sub("Move to monitor");
            foreach (var m in _monitors)
            {
                var target = m;
                monitors.Items.Add(Item(MonitorText(m), () => MoveToMonitor(e, target), check: e.Monitor?.Handle == m.Handle));
            }
            menu.Items.Add(monitors);
        }

        var close = Item("Close window", () => CloseEntry(e));
        close.InputGestureText = "Del";
        menu.Items.Add(close);
        menu.Items.Add(new Separator());

        // How this window's group looks in the switcher.
        if (e.Group.Length > 0)
        {
            menu.Items.Add(GroupLookMenu(e));
            menu.Items.Add(new Separator());
        }

        // Every window like this one, from now on.
        if (w.ProcessName.Length == 0)
            menu.Items.Add(new MenuItem { Header = "Always for this app (Deskwise can't see which app this is)", IsEnabled = false });
        else
        {
            menu.Items.Add(RuleMenu(e, RuleScope.App, $"Always for {app}", app,
                $"Saves a rule for every {app} window, including the ones already open."));
            if (QuickRules.SiteName(w) is { } site)
                menu.Items.Add(RuleMenu(e, RuleScope.Site, $"Always for “{site}” in {app}", app,
                    $"Saves a rule for {app} windows whose title contains “{site}”. A browser window's title is its current tab's, "
                    + "so this works best for a site in its own window (Chrome: ⋮ > Cast, save and share > Install page as app)."));
        }
        menu.Resources[SystemParameters.MenuPopupAnimationKey] = PopupAnimation.None;
        OpenSubmenusOnHover(menu);
        return menu;
    }

    /// <summary>
    /// WPF waits the system's menu delay (400 ms unless changed) before opening a submenu, and as long before closing
    /// one you've moved off. Here both happen as soon as the pointer has rested on an item for a moment. The short
    /// wait means passing over another item on the way into a submenu doesn't swap it.
    /// </summary>
    static void OpenSubmenusOnHover(ItemsControl parent)
    {
        foreach (var item in parent.Items.OfType<MenuItem>())
        {
            item.MouseEnter += (_, _) =>
            {
                var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
                t.Tick += (_, _) =>
                {
                    t.Stop();
                    if (!item.IsMouseOver) return;
                    foreach (var other in parent.Items.OfType<MenuItem>())
                        if (other != item && other.IsSubmenuOpen) other.IsSubmenuOpen = false;
                    if (item.HasItems && item.IsEnabled && !item.IsSubmenuOpen) item.IsSubmenuOpen = true;
                };
                t.Start();
            };
            if (item.HasItems)
            {
                item.Resources[SystemParameters.MenuPopupAnimationKey] = PopupAnimation.None;
                OpenSubmenusOnHover(item);
            }
        }
    }

    MenuItem RuleMenu(Entry e, RuleScope scope, string header, string app, string tooltip)
    {
        var w = e.Window;
        var rule = QuickRules.Find(_host.Config, QuickRules.MatchFor(w, scope));
        var sub = Sub(header);
        sub.ToolTip = tooltip;

        void Change(Action<Rule> change, string setting) => ChangeRule(e, scope, app, change, setting);

        // Desktop
        var desk = Sub("Open on desktop");
        desk.IsEnabled = _vd.IsAvailable;
        desk.Items.Add(Item("Wherever it opens", () => Change(r => r.Desktop = null, "desktop"), check: rule?.Desktop is null));
        desk.Items.Add(Item("All desktops", () => Change(r => r.Desktop = "all", "desktop"),
            check: string.Equals(rule?.Desktop, "all", StringComparison.OrdinalIgnoreCase)));
        foreach (var d in _desktops)
        {
            // Name a desktop the person renamed by its name (so it survives reordering), others by number.
            string value = d.Name != $"Desktop {d.Number}" ? d.Name : d.Number.ToString();
            bool on = rule?.Desktop is { } v && (v.Equals(d.Name, StringComparison.OrdinalIgnoreCase) || v == d.Number.ToString());
            desk.Items.Add(Item($"{d.Number}  {d.Name}", () => Change(r => r.Desktop = value, "desktop"), check: on));
        }
        sub.Items.Add(desk);

        // Monitor
        var mon = Sub("Open on monitor");
        mon.Items.Add(Item("Wherever it opens", () => Change(r => r.Monitor = null, "monitor"), check: rule?.Monitor is null));
        var ruleMonitor = rule?.Monitor is { } spec ? Monitors.Resolve(spec, _monitors) : null;
        foreach (var m in _monitors)
        {
            string value = m.Number.ToString();
            mon.Items.Add(Item(MonitorText(m), () => Change(r => r.Monitor = value, "monitor"), check: ruleMonitor?.Handle == m.Handle));
        }
        sub.Items.Add(mon);

        var keep = Item("Keep it there", () => Change(r => r.Enforce = !r.Enforce, "desktop"), check: rule?.Enforce == true);
        keep.IsEnabled = rule is { Desktop: not null } or { Monitor: not null };
        keep.ToolTip = "On: whenever it's moved away, it's put back. Off: it's placed when it opens, then you can move it.";
        ToolTipService.SetShowOnDisabled(keep, true);
        sub.Items.Add(keep);
        sub.Items.Add(new Separator());

        // Switcher
        var group = Sub("Switcher group");
        group.Items.Add(Item("No group", () => Change(r => r.Group = null, "group"), check: rule?.Group is null));
        foreach (var g in _host.Config.Rules.Where(r => r.Group is not null && !r.Disabled).Select(r => r.Group!)
                     .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(g => g, StringComparer.OrdinalIgnoreCase))
        {
            var name = g;
            group.Items.Add(Item(g, () => Change(r => r.Group = name, "group"),
                check: string.Equals(rule?.Group, g, StringComparison.OrdinalIgnoreCase)));
        }
        group.Items.Add(new Separator());
        group.Items.Add(Item("New group…", () =>
        {
            Hide();
            var name = InputDialog.Ask("New switcher group", $"Group {app} windows under:", rule?.Group ?? app);
            if (!string.IsNullOrWhiteSpace(name)) Change(r => r.Group = name.Trim(), "group");
        }));
        sub.Items.Add(group);
        sub.Items.Add(Item("Hide from switcher", () => Change(r => r.Hide = r.Hide == true ? null : true, "hide"), check: rule?.Hide == true));
        sub.Items.Add(new Separator());
        sub.Items.Add(Item(rule is null ? "Make a rule in the editor…" : "Open this rule in the editor…", () =>
        {
            Hide();
            _host.EditRule(w, scope, app);
        }));
        return sub;
    }

    internal static readonly (string Label, double Scale)[] GroupSizes =
    [
        ("Larger (125%)", 1.25), ("Normal (100%)", 1), ("Smaller (75%)", 0.75), ("Small (60%)", 0.6), ("Smallest (45%)", 0.45),
    ];

    internal static readonly int[] GroupLimits = [3, 5, 8, 10];

    MenuItem GroupLookMenu(Entry e)
    {
        string group = e.Group;
        var look = _host.Config.Switcher.LookFor(group);
        var sub = Sub($"Show the “{Shorten(group, 30)}” group");
        sub.ToolTip = "How every window in this group looks in the switcher. Also in Settings, on the Switcher page.";
        foreach (var (label, scale) in GroupSizes)
            sub.Items.Add(Item(label, () => SetGroupLook(e, l => l.Scale = scale), check: Math.Abs(look.SafeScale - scale) < 0.01));
        if (!GroupSizes.Any(g => Math.Abs(look.SafeScale - g.Scale) < 0.01))
            sub.Items.Add(Item($"{look.SafeScale:0.##}× (set in the config file)", () => { }, check: true));
        sub.Items.Add(new Separator());
        sub.Items.Add(Item("With live previews", () => SetGroupLook(e, l => l.Style = "previews"), check: !look.TextOnly));
        sub.Items.Add(Item("As text: icon and title only", () => SetGroupLook(e, l => l.Style = "text"), check: look.TextOnly));
        sub.Items.Add(new Separator());
        sub.Items.Add(Item("All its windows", () => SetGroupLook(e, l => l.Show = 0), check: look.Limit == 0));
        foreach (int n in GroupLimits.Append(look.Limit).Where(n => n > 0).Distinct().Order())
            sub.Items.Add(Item($"Only the {n} most recent, with a button for the rest", () => SetGroupLook(e, l => l.Show = n), check: look.Limit == n));
        return sub;
    }

    internal void SetGroupLook(Entry e, Action<GroupLook> change)
    {
        string group = e.Group;
        var saved = _host.ChangeRules(config =>
        {
            var groups = config.Switcher.Groups ?? new Dictionary<string, GroupLook>();
            string key = groups.Keys.FirstOrDefault(k => string.Equals(k, group, StringComparison.OrdinalIgnoreCase)) ?? group;
            bool had = groups.TryGetValue(key, out var look);
            look ??= new GroupLook();
            double scale = look.Scale;
            string style = look.Style;
            int show = look.Show;
            change(look);
            if (look.IsDefault)
            {
                if (!had) return false; // nothing to save
                groups.Remove(key);
            }
            else
            {
                if (had && look.Scale == scale && look.Style == style && look.Show == show) return false;
                groups[key] = look;
            }
            config.Switcher.Groups = groups.Count > 0 ? groups : null;
            return true;
        });
        if (saved is not null) RefreshSoon(e.Window.Handle, 50);
    }

    static string MonitorText(MonitorInfo m) => $"{m.Title}  ·  {m.Bounds.Width}×{m.Bounds.Height}{(m.IsPrimary ? ", primary" : "")}";

    // ---------- What the items do ----------

    void ChangeRule(Entry e, RuleScope scope, string app, Action<Rule> change, string setting)
    {
        var w = e.Window;
        string? note = null;
        var saved = _host.ChangeRules(config =>
        {
            var before = System.Text.Json.JsonSerializer.Serialize(config, ConfigStore.Options);
            var rule = QuickRules.FindOrCreate(config, w, scope, app);
            change(rule);
            if (rule.Desktop is null && rule.Monitor is null) { rule.Enforce = false; rule.Follow = false; }
            if (!QuickRules.RemoveIfEmpty(config, rule)) note = QuickRules.Overridden(config, w, rule, setting);
            return System.Text.Json.JsonSerializer.Serialize(config, ConfigStore.Options) != before; // nothing to save otherwise
        });
        if (saved is null) return;
        if (note is not null) _host.Notify(note, warning: true);
        RefreshSoon(w.Handle);
    }

    void MoveToDesktop(Entry e, Guid desktop)
    {
        var hwnd = e.Window.Handle;
        if (e.Pinned) _vd.SetWindowPinned(hwnd, false);
        if (!_vd.MoveWindowToDesktop(hwnd, desktop))
            _host.Notify($"Windows didn't let Deskwise move “{e.Window.Title}”. Windows of programs running as administrator can't be moved unless Deskwise runs as administrator too.", warning: true);
        Refresh(hwnd);
    }

    void SetPinned(Entry e, bool pinned)
    {
        if (!_vd.SetWindowPinned(e.Window.Handle, pinned))
            _host.Notify($"Windows didn't let Deskwise change “{e.Window.Title}”.", warning: true);
        Refresh(e.Window.Handle);
    }

    void MoveToMonitor(Entry e, MonitorInfo target)
    {
        Monitors.MoveWindowTo(e.Window.Handle, target, evenIfMinimized: true);
        RefreshSoon(e.Window.Handle, 150);
    }

    // ---------- Sound and media ----------

    void MediaAction(Windows.Foundation.IAsyncOperation<bool> op)
    {
        // The player answers in its own time; the badges pick the change up on their next read.
        op.Completed = (_, _) => _panels[0].Dispatcher.BeginInvoke(() => { if (IsOpen) UpdateMedia(); });
    }

    void SetMuted(WindowMedia m, bool mute)
    {
        CoreAudio.SetMute(m.AudioProcesses, mute);
        UpdateMedia();
    }

    static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";

    // ---------- Building blocks ----------

    /// <summary>A submenu; its header leaves room for the arrow, which the theme draws over long headers.</summary>
    static MenuItem Sub(string header) => new() { Header = new TextBlock { Text = header, Margin = new Thickness(0, 0, 24, 0) } };

    /// <summary>The text of a menu item's header.</summary>
    internal static string HeaderText(MenuItem m) => m.Header switch { TextBlock t => t.Text, var h => h?.ToString() ?? "" };

    static MenuItem Item(string header, Action click, bool? check = null)
    {
        var item = new MenuItem { Header = header };
        // The Windows 11 theme only draws the check mark on checkable items. Clicking toggles it, but the menu closes anyway.
        if (check is { } c) { item.IsCheckable = true; item.IsChecked = c; }
        item.Click += (_, _) => click();
        return item;
    }

    /// <summary>Windows 11 styling for the menu, in dark to match the switcher. Null if the theme isn't available.</summary>
    static ResourceDictionary? Theme()
    {
        if (_menuTheme is not null) return _menuTheme;
        try
        {
            _menuTheme = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.Dark.xaml"),
            };
        }
        catch (Exception ex) { Debug.WriteLine($"Fluent menu theme unavailable: {ex.Message}"); }
        return _menuTheme;
    }
}
