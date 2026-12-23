using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Deskwise.Core.Interop;
using Deskwise.Core.Rules;
using System.Text;
using System.Windows.Controls;
using Deskwise.Core.Windowing;
using Deskwise.Editor;
using Deskwise.Switcher;

namespace Deskwise;

/// <summary>Developer aids, reachable only through command-line flags.</summary>
static class DevTools
{
    /// <summary>`Deskwise --media-probe out.txt`: lists audio sessions, media sessions and window app IDs. Changes nothing.</summary>
    public static void MediaProbe(string outPath)
    {
        var o = new List<string>();
        var windows = WindowEnumerator.GetAppWindows();
        var vd = new VirtualDesktopService();
        var tree = Deskwise.Media.ProcessTree.Snapshot();
        var owners = windows.Select(w => w.ProcessId).ToHashSet();
        o.Add("== Audio sessions");
        foreach (var s in Deskwise.Media.CoreAudio.GetSessions())
        {
            string name; try { name = System.Diagnostics.Process.GetProcessById((int)s.ProcessId).ProcessName; } catch { name = "?"; }
            var owner = tree.FindOwner(s.ProcessId, owners);
            o.Add($"pid {s.ProcessId} {name} active={s.Active} peak={s.Peak:0.000} muted={s.Muted} -> owner {owner?.ToString() ?? "none"} "
                  + string.Join(", ", windows.Where(w => w.ProcessId == owner).Select(w => w.ProcessName + " \"" + Trim(w.Title) + "\"")));
        }
        o.Add("== Media sessions");
        Task.Run(async () =>
        {
            var mgr = await Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            var cur = mgr.GetCurrentSession();
            o.Add($"current: {cur?.SourceAppUserModelId ?? "none"}");
            foreach (var s in mgr.GetSessions())
            {
                var p = await s.TryGetMediaPropertiesAsync();
                var info = s.GetPlaybackInfo();
                o.Add($"{s.SourceAppUserModelId}: {info.PlaybackStatus} next={info.Controls.IsNextEnabled} \"{Trim(p.Title)}\" by \"{Trim(p.Artist)}\"");
            }
        }).GetAwaiter().GetResult();
        o.Add("== Windows");
        foreach (var w in windows)
            o.Add($"{w.ProcessName} pid {w.ProcessId} appId={w.AppId ?? "-"} view={vd.GetWindowAppId(w.Handle) ?? "-"} \"{Trim(w.Title)}\"");
        o.Add("== Browser tabs (UI Automation)");
        Task.Run(() =>
        {
            foreach (var w in windows.Where(w => Deskwise.Core.Rules.QuickRules.IsBrowser(w)))
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var root = System.Windows.Automation.AutomationElement.FromHandle(w.Handle);
                    var tabs = root.FindAll(System.Windows.Automation.TreeScope.Descendants,
                        new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ControlTypeProperty,
                            System.Windows.Automation.ControlType.TabItem));
                    o.Add($"{w.ProcessName} \"{Trim(w.Title)}\": {tabs.Count} tabs in {sw.ElapsedMilliseconds} ms");
                    foreach (System.Windows.Automation.AutomationElement t in tabs)
                    {
                        var n = t.Current.Name;
                        // Only the end of the name: that's where browsers put "Audio playing" and the like.
                        o.Add("   …" + (n.Length > 40 ? n[^40..] : n));
                    }
                }
                catch (Exception ex) { o.Add($"{w.ProcessName}: {ex.GetType().Name} {ex.Message}"); }
            }
        }).GetAwaiter().GetResult();
        File.WriteAllLines(outPath, o);
        static string Trim(string? s) => s is null ? "" : s.Length > 50 ? s[..50] + "…" : s;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    /// <summary>
    /// `Deskwise --test-links out.txt`: checks which window a link would go to, with made-up windows. Opens nothing
    /// and changes nothing in Windows.
    /// </summary>
    public static void TestLinks(string outPath)
    {
        IntPtr m1 = 1, m2 = 2;
        Links.BrowserWindow W(int h, string title, IntPtr mon, string proc = "chrome", bool min = false, bool other = false) =>
            new(h, title, proc, mon, min, other);
        const string url = "https://example.com/a?b=c";
        var lines = new List<string>();
        bool ok = true;
        void Check(string name, Links.LinkPlan plan, int activate, string args, bool place)
        {
            bool pass = plan.Activate == activate && string.Join(" ", plan.Arguments) == args && plan.PlaceNewWindow == place;
            ok &= pass;
            lines.Add($"{(pass ? "ok  " : "FAIL")} {name}: window {plan.Activate}, args [{string.Join(" ", plan.Arguments)}], place {plan.PlaceNewWindow}");
        }
        var mixed = new[]
        {
            W(10, "Video - YouTube - Google Chrome", m2), W(11, "YouTube", m1), W(12, "Docs - Google Chrome", m1, min: true),
            W(13, "Mail - Google Chrome", m1, other: true), W(14, "Notes - Mozilla Firefox", m1, "firefox"), W(15, "News - Google Chrome", m1),
        };
        Check("most recent tabbed window on the monitor, not the last-used one elsewhere", Links.LinkOpener.Plan(url, "chrome", m1, mixed), 15, url, false);
        Check("a minimized one if that's all there is", Links.LinkOpener.Plan(url, "chrome", m1, mixed.Where(w => w.Handle != 15)), 12, url, false);
        Check("none on the monitor: a new window, then moved", Links.LinkOpener.Plan(url, "Chrome", m1, mixed.Where(w => w.Monitor == m2)), 0, "--new-window " + url, true);
        Check("an app window alone doesn't count", Links.LinkOpener.Plan(url, "chrome", m1, [W(11, "YouTube", m1)]), 0, "--new-window " + url, true);
        Check("another desktop's window doesn't count", Links.LinkOpener.Plan(url, "chrome", m1, [W(13, "Mail - Google Chrome", m1, other: true)]), 0, "--new-window " + url, true);
        Check("Firefox's own switch", Links.LinkOpener.Plan(url, "firefox", m2, mixed), 0, "-new-window " + url, true);
        Check("an unknown browser just gets the link", Links.LinkOpener.Plan(url, "otherbrowser", m1, mixed), 0, url, false);
        Check("no monitor chosen: left to the browser", Links.LinkOpener.Plan(url, "chrome", null, mixed), 0, url, false);
        void Is(string name, object? got, object? want) { bool pass = Equals(got, want); ok &= pass; lines.Add($"{(pass ? "ok  " : "FAIL")} {name}: {got}"); }
        Is("https is a web link", Links.LinkOpener.IsWebLink(url), true);
        Is("a file path is not", Links.LinkOpener.IsWebLink(@"C:\Windows\notepad.exe"), false);
        Is("a switch is not", Links.LinkOpener.IsWebLink("--new-window"), false);
        Is("another scheme is not", Links.LinkOpener.IsWebLink("file:///C:/x.html"), false);
        Is("quoted command", Links.LinkOpener.ExeOf("\"C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe\" --single-argument %1"), @"C:\Program Files\Google\Chrome\Application\chrome.exe");
        Is("unquoted command", Links.LinkOpener.ExeOf(@"C:\b\browser.exe -url %1"), @"C:\b\browser.exe");
        lines.Add($"registered: {Links.LinkOpener.RegisteredExe() ?? "no"}; default now: {Links.LinkOpener.DefaultProgId() ?? "?"}; browser: {Links.LinkOpener.FindBrowser(null) ?? "none"}");
        lines.Add(ok ? "LINKS OK" : "LINKS FAILED");
        File.WriteAllLines(outPath, lines);
    }

    /// <summary>
    /// `Deskwise --test-alt-tab out.txt`: sends Alt+Tab key presses through a second keyboard hook that always claims
    /// them (so Windows' own Alt+Tab never opens) and writes which switcher events came out. The focused window
    /// only sees Alt go down and up with a masking key between, which does nothing.
    /// </summary>
    public static void TestAltTab(string outPath)
    {
        var log = new List<string>();
        var hook = new KeyboardHook(System.Windows.Threading.Dispatcher.CurrentDispatcher) { Hotkey = Hotkey.Parse("Win+Tab") };
        bool claim = true;
        hook.ClaimAltTab = () => claim;
        hook.Pressed += (v, r) => log.Add((v == SwitcherView.Quick ? "quick-" : "") + (r ? "back" : "next"));
        hook.Released += () => log.Add("release");
        hook.DesktopArrow += d => log.Add(d < 0 ? "desktop-left" : "desktop-right");
        hook.Start();
        const byte ALT = 0xA4, TAB = 0x09, SHIFT = 0xA0;
        void Key(byte vk, bool up) => keybd_event(vk, 0, up ? 2u : 0u, UIntPtr.Zero);
        void Pump(int ms)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
            t.Tick += (_, _) => { t.Stop(); frame.Continue = false; };
            t.Start();
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }
        string Run(string name, Action keys)
        {
            log.Clear();
            keys();
            Pump(250);
            return $"{name}: {string.Join(" ", log)}";
        }
        var lines = new List<string>();
        try
        {
            lines.Add(Run("Alt, Tab, Tab, Shift+Tab, let go", () =>
            {
                Key(ALT, false);
                Key(TAB, false); Key(TAB, true);
                Key(TAB, false); Key(TAB, true);
                Key(SHIFT, false); Key(TAB, false); Key(TAB, true); Key(SHIFT, true);
                Key(ALT, true);
            }));
            // A masking key between, so the focused window doesn't open its menu bar.
            lines.Add(Run("Alt alone", () => { Key(ALT, false); Key(0xE8, false); Key(0xE8, true); Key(ALT, true); }));
            // Ctrl+Win+arrows: only logged here, no desktop changes. Off first (Windows would switch), so only "on" is sent.
            hook.TakeDesktopArrows = true;
            const byte CTRL = 0xA2, WIN = 0x5B, LEFT = 0x25, RIGHT = 0x27;
            lines.Add(Run("Ctrl+Win+Right, Ctrl+Win+Left", () =>
            {
                Key(CTRL, false); Key(WIN, false);
                Key(RIGHT, false); Key(RIGHT, true);
                Key(LEFT, false); Key(LEFT, true);
                Key(WIN, true); Key(CTRL, true);
            }));
            hook.TakeDesktopArrows = false;
            hook.Hotkey = Hotkey.Parse("Alt+Tab");
            claim = false;
            lines.Add(Run("Hotkey Alt+Tab, switcher closed", () =>
            {
                Key(ALT, false); Key(TAB, false); Key(TAB, true); Key(ALT, true);
            }));
            // Alt+Tab and Win+Tab assigned to Deskwise's views. Releasing Win only switches from the quick view.
            hook.Hotkey = null;
            hook.AltTab = KeyAction.Quick;
            lines.Add(Run("Alt+Tab opens quick", () =>
            {
                Key(ALT, false); Key(TAB, false); Key(TAB, true); Key(TAB, false); Key(TAB, true); Key(ALT, true);
            }));
            hook.AltTab = KeyAction.Windows;
            hook.WinTab = KeyAction.Quick;
            lines.Add(Run("Win+Tab opens quick", () =>
            {
                Key(WIN, false); Key(TAB, false); Key(TAB, true); Key(SHIFT, false); Key(TAB, false); Key(TAB, true); Key(SHIFT, true); Key(WIN, true);
            }));
            hook.WinTab = KeyAction.Full;
            lines.Add(Run("Win+Tab opens full", () => { Key(WIN, false); Key(TAB, false); Key(TAB, true); Key(WIN, true); }));
        }
        finally { hook.Dispose(); }
        bool ok = lines[0].EndsWith(": next next back release") && lines[1].EndsWith(": ") && lines[2].EndsWith(": desktop-right desktop-left")
            && lines[3].EndsWith(": next release") && lines[4].EndsWith(": quick-next quick-next release")
            && lines[5].EndsWith(": quick-next quick-back release") && lines[6].EndsWith(": next");
        lines.Add(ok ? "ALT-TAB OK" : "ALT-TAB FAILED");
        File.WriteAllLines(outPath, lines);
    }

    /// <summary>
    /// `Deskwise --config c.json --render-editor out.png`: opens the rules editor off-screen without taking focus,
    /// saves a picture of it, and checks that loading and saving the config through the editor changes nothing
    /// (result in out.png.txt). The config file itself is not modified.
    /// </summary>
    public static void RenderEditor(string configPath, string pngPath)
    {
        using var vd = new VirtualDesktopService();
        var original = ConfigStore.Load(configPath);
        Monitors.SetNames(original.MonitorNames);
        var editor = new RulesEditorWindow(vd, configPath, () => original, _ => { })
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000, Top = -20000,
        };
        editor.Show();
        // Pick the richest rule to show: the one with the most settings filled in.
        editor.ViewModel.Selected = editor.ViewModel.Rules
            .OrderByDescending(r => (r.Desktop.Length > 0 ? 1 : 0) + (r.Monitor.Length > 0 ? 1 : 0) + (r.Group.Length > 0 ? 1 : 0) + (r.Title.Length > 0 ? 1 : 0))
            .FirstOrDefault();
        // Prefer a rule that matches an open window, so the picture shows the live preview working.
        if (editor.ViewModel.MatchPreview.Count == 0)
            foreach (var r in editor.ViewModel.Rules)
            {
                editor.ViewModel.Selected = r;
                if (editor.ViewModel.MatchPreview.Count > 0) break;
            }
        Render(editor, pngPath);
        // The bottom of the rule, with its switcher group.
        if (editor.FindName("RulePanel") is System.Windows.Controls.ScrollViewer rule && rule.ScrollableHeight > 0)
        {
            rule.ScrollToEnd();
            PumpFor(150);
            Render(editor, Path.ChangeExtension(pngPath, ".rules-end.png"));
            rule.ScrollToTop();
        }
        foreach (var page in new[] { "switcher", "quick", "desktops", "monitors", "advanced" })
        {
            editor.ViewModel.Page = page;
            PumpFor(150);
            Render(editor, Path.ChangeExtension(pngPath, $".{page}.png"));
            // The bottom of a page taller than the window.
            if (editor.FindName("Page" + char.ToUpperInvariant(page[0]) + page[1..]) is System.Windows.Controls.ScrollViewer sv && sv.ScrollableHeight > 0)
            {
                sv.ScrollToEnd();
                PumpFor(150);
                Render(editor, Path.ChangeExtension(pngPath, $".{page}-end.png"));
                sv.ScrollToTop();
            }
        }
        var search = CheckSettingsSearch(editor, pngPath) + CheckQuickExcludes(editor);
        // The first-run Rules page: a copy of the window with no rules.
        var saved = editor.ViewModel.Rules.ToList();
        var selected = editor.ViewModel.Selected;
        editor.ViewModel.Page = "rules";
        bool wasDirty = editor.ViewModel.IsDirty;
        foreach (var r in saved) editor.ViewModel.Remove(r);
        PumpFor(150);
        Render(editor, Path.ChangeExtension(pngPath, ".first-run.png"));
        for (int i = 0; i < saved.Count; i++) editor.ViewModel.Add(saved[i], i);
        editor.ViewModel.Selected = selected;
        editor.ViewModel.IsDirty = wasDirty;

        var before = JsonSerializer.Serialize(original, ConfigStore.Options);
        var after = JsonSerializer.Serialize(editor.ViewModel.ToConfig(), ConfigStore.Options);
        // Also through the file: save a copy (twice, so the backup path runs) and read it back.
        var copyPath = pngPath + ".saved.json";
        ConfigStore.Save(copyPath, editor.ViewModel.ToConfig());
        ConfigStore.Save(copyPath, editor.ViewModel.ToConfig());
        var reread = JsonSerializer.Serialize(ConfigStore.Load(copyPath), ConfigStore.Options);
        File.WriteAllText(pngPath + ".txt",
            (before == after ? "ROUND-TRIP OK" : "ROUND-TRIP CHANGED") + $"\nfile save+load: {(reread == before ? "OK" : "CHANGED")}, backup kept: {File.Exists(copyPath + ".bak")}"
            + $"\ndirty after load: {editor.IsDirty}\n--- before\n{before}\n--- after\n{after}\n");
        File.AppendAllText(pngPath + ".txt", search);
        // The switcher's "Open this rule in the editor…": selects the app's rule, or adds one where the switcher would.
        var sb = new StringBuilder();
        foreach (var w in WindowEnumerator.GetAppWindows().Where(w => w.ProcessName.Length > 0)
                     .GroupBy(w => w.ProcessName).Select(g => g.First()).Take(4))
        {
            int count = editor.ViewModel.Rules.Count;
            editor.ShowRuleFor(w, RuleScope.App, WindowSwitcher.AppName(w));
            var sel = editor.ViewModel.Selected!;
            sb.AppendLine($"show rule for {w.ProcessName}: selected #{editor.ViewModel.Rules.IndexOf(sel) + 1} “{sel.DisplayName}” ({sel.MatchSummary})"
                + (editor.ViewModel.Rules.Count > count ? ", added" : ", existing"));
        }
        File.AppendAllText(pngPath + ".txt", sb.ToString());
        editor.ViewModel.IsDirty = false;
        editor.Close();
    }

    /// <summary>The Quick view page's "Always leave out" list: adding from a window, by name, a bad title, and taking off.</summary>
    static string CheckQuickExcludes(RulesEditorWindow editor)
    {
        var report = new StringBuilder("--- quick view: always leave out\n");
        void Expect(string what, bool ok) => report.AppendLine($"{(ok ? "OK" : "FAILED")}  {what}");
        var vm = editor.ViewModel;
        bool wasDirty = vm.IsDirty;
        int before = vm.QuickExcludes.Count;
        var app = new WindowInfo { Handle = 1, Title = "x", ClassName = "X", ProcessId = 1, ProcessName = "deskwise-test-app" };
        vm.IsDirty = false;
        var picker = (System.Windows.Controls.ComboBox)editor.FindName("QuickExcludePicker");
        vm.OpenWindows.Add(new WindowChoice("test", app));
        picker.SelectedIndex = vm.OpenWindows.Count - 1;
        Expect("picking an open window adds its app and empties the picker", vm.QuickExcludes.Count == before + 1 && vm.IsDirty && picker.SelectedItem is null
            && vm.ToConfig().Switcher.QuickView.Excludes(app));
        vm.AddQuickExclude(app);
        Expect("the same app isn't added twice", vm.QuickExcludes.Count == before + 1);
        var added = vm.QuickExcludes[^1];
        vm.Page = "advanced";
        added.Title = "(";
        Expect("a title that isn't a valid pattern isn't saved, and its page is shown", added.Error is not null && !editor.Save() && vm.Page == "quick" && vm.Status.StartsWith("Not saved. Quick view"));
        vm.RemoveQuickExclude(added);
        vm.AddQuickExclude();
        Expect("an empty line isn't saved", vm.QuickExcludes.Count == before + 1 && (vm.ToConfig().Switcher.QuickView.Exclude?.Count ?? 0) == before);
        vm.RemoveQuickExclude(vm.QuickExcludes[^1]);
        vm.OpenWindows.RemoveAt(vm.OpenWindows.Count - 1);
        vm.IsDirty = wasDirty;
        return report.ToString();
    }

    /// <summary>`Deskwise --render-tray out.png`: draws the tray menu, and its Utilities submenu (.utilities.png), without opening them.</summary>
    public static void RenderTrayMenu(System.Windows.Forms.ContextMenuStrip menu, string pngPath)
    {
        static void Draw(System.Windows.Forms.ToolStripDropDown strip, string path)
        {
            strip.CreateControl();
            strip.PerformLayout();
            strip.Size = strip.GetPreferredSize(System.Drawing.Size.Empty);
            using var picture = new System.Drawing.Bitmap(strip.Width, strip.Height);
            strip.DrawToBitmap(picture, new System.Drawing.Rectangle(0, 0, strip.Width, strip.Height));
            picture.Save(path);
        }
        Draw(menu, pngPath);
        Draw(menu.Items.OfType<System.Windows.Forms.ToolStripMenuItem>().First(i => i.Text == "Utilities").DropDown, Path.ChangeExtension(pngPath, ".utilities.png"));
        static string List(System.Windows.Forms.ToolStripItemCollection items, string indent) => string.Concat(items.Cast<System.Windows.Forms.ToolStripItem>()
            .Select(i => $"{indent}{(i is System.Windows.Forms.ToolStripSeparator ? "----" : i.Text)}\n" + (i is System.Windows.Forms.ToolStripMenuItem m ? List(m.DropDownItems, indent + "    ") : "")));
        File.WriteAllText(pngPath + ".txt", List(menu.Items, ""));
    }

    /// <summary>
    /// Lists every setting the settings search knows, goes to each one from another page and checks it ends up in
    /// view, then tries some searches. Also pictures the results (.search.png) and a found setting (.found.png).
    /// </summary>
    static string CheckSettingsSearch(RulesEditorWindow editor, string pngPath)
    {
        var report = new StringBuilder("--- settings search\n");
        var vm = editor.ViewModel;
        int hidden = 0;
        foreach (var s in editor.Settings)
        {
            if (s.Page == "rules" && vm.Rules.Count == 0) continue; // nothing to show until there's a rule
            vm.Page = s.Page == "advanced" ? "desktops" : "advanced";
            editor.ShowSetting(s);
            PumpFor(20);
            DependencyObject? at = s.Target;
            while (at is not null and not System.Windows.Controls.ScrollViewer) at = VisualTreeHelper.GetParent(at);
            bool inView = vm.Page == s.Page && s.Target.IsVisible && at is System.Windows.Controls.ScrollViewer sv
                && s.Target.TransformToAncestor(sv).TransformBounds(new Rect(s.Target.RenderSize)) is var r && r.Top >= 0 && r.Bottom <= sv.ViewportHeight + 1;
            if (!inView) hidden++;
            report.AppendLine($"{(inView ? "in view" : "NOT IN VIEW")}  {s.Name}  [{s.Where}]");
        }
        report.AppendLine($"search: {(hidden == 0 ? "OK" : "FAILED")}, {editor.Settings.Count} settings, {hidden} not in view after going to them");
        foreach (var query in new[] { "group", "alt tab", "blur", "open on", "links", "monitors links", "switcher", "zzz" })
            report.AppendLine($"“{query}”: {string.Join(" / ", editor.FindSettings(query).Select(s => $"{s.Name} [{s.Where}]"))}");

        var box = (System.Windows.Controls.TextBox)editor.FindName("SearchBox");
        box.Text = "monitor";
        PumpFor(200);
        Render(editor, Path.ChangeExtension(pngPath, ".search.png"));
        box.Text = "zzz";
        PumpFor(100);
        Render(editor, Path.ChangeExtension(pngPath, ".search-none.png"));
        box.Clear();

        // The keys and the mouse, as the box and the list get them.
        var list = (System.Windows.Controls.ListBox)editor.FindName("SearchResults");
        var nav = (System.Windows.Controls.ListBox)editor.FindName("Nav");
        void Press(System.Windows.Input.Key key) => box.RaiseEvent(new System.Windows.Input.KeyEventArgs(
            System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(box)!, 0, key) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
        void Expect(string what, bool ok) => report.AppendLine($"{(ok ? "OK" : "FAILED")}  {what}");
        vm.Page = "advanced";
        box.Text = "links";
        Expect("typing shows results in place of the pages", list.IsVisible && !nav.IsVisible && list.SelectedIndex == 0);
        Press(System.Windows.Input.Key.Down);
        Expect("Down moves to the second result", list.SelectedIndex == 1);
        Press(System.Windows.Input.Key.Enter);
        Expect("Enter goes to it and brings the pages back", vm.Page == "monitors" && box.Text == "" && nav.Visibility == Visibility.Visible
            && (nav.SelectedItem as System.Windows.Controls.ListBoxItem)?.Tag as string == "monitors");
        box.Text = "links";
        Press(System.Windows.Input.Key.Escape);
        Expect("Esc clears the search", box.Text == "" && vm.Page == "monitors");
        box.Text = "config file";
        PumpFor(100);
        if (list.ItemContainerGenerator.ContainerFromIndex(0) is System.Windows.Controls.ListBoxItem row)
            row.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                { RoutedEvent = System.Windows.Input.Mouse.PreviewMouseUpEvent });
        Expect("a click goes to the result", vm.Page == "advanced" && box.Text == "");
        if (vm.Rules.Count > 0)
        {
            string before = vm.Status;
            box.Text = "group";
            Press(System.Windows.Input.Key.Enter);
            Expect("a rule's setting says which rule it's shown for", vm.Page == "rules" && vm.Status != before);
            PumpFor(200);
            Render(editor, Path.ChangeExtension(pngPath, ".found-rule.png"));
            vm.Page = "switcher";
            Expect("and that goes away with the page", vm.Status == before);
        }
        if (editor.FindSettings("blur amount").FirstOrDefault() is { } found) editor.ShowSetting(found);
        PumpFor(200);
        Render(editor, Path.ChangeExtension(pngPath, ".found.png"));
        return report.ToString();
    }

    /// <summary>The window's real background is the Windows backdrop, which a bitmap render can't capture; approximate it.</summary>
    static Brush SystemBackdrop()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        bool light = key?.GetValue("AppsUseLightTheme") is int v && v != 0;
        return new SolidColorBrush(light ? Color.FromRgb(0xF3, 0xF3, 0xF3) : Color.FromRgb(0x20, 0x20, 0x20));
    }

    /// <summary>
    /// `Deskwise --config c.json --render-switcher out.png`: opens the switcher off-screen in both monitor layouts and
    /// saves a picture of every panel; then builds the right-click menu for a window, writes it out as text, and uses
    /// its "Always for …" items on a copy of the config (out.png.rules.json), checking that undoing them restores it.
    /// Nothing is done to real windows, and the config file itself is not modified.
    /// </summary>
    /// <summary>
    /// `Deskwise --render-media out.png`: opens the switcher off-screen, waits for the sound and media badges, and
    /// writes what each window got, a picture, and the menu of the window with a media player. Changes nothing.
    /// </summary>
    public static void RenderMedia(string configPath, string pngPath)
    {
        using var vd = new VirtualDesktopService();
        var config = ConfigStore.Load(configPath);
        Monitors.SetNames(config.MonitorNames);
        config.Switcher.Monitors = "one";
        var sw = new WindowSwitcher(vd, new TestHost(config, pngPath + ".rules.json"));
        var panels = sw.OpenOffScreen();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        PumpFor(2500);
        var report = new StringBuilder();
        foreach (var e in sw.VisibleEntries)
        {
            var m = e.Media;
            string Vis(TextBlock? t) => t is { Visibility: Visibility.Visible } ? $"[{(int)t.Text[0]:X}{(t.Background is SolidColorBrush { Color.A: > 0 } ? " key" : "")}]" : "";
            report.AppendLine($"{e.Window.ProcessName,-12} {Short(e.Window.Title),-45} sound={m?.Audible} mutedPlaying={m?.MutedPlaying} "
                + $"hasAudio={m?.HasAudio} appLevel={m?.AppLevel} source={(m?.Source is { } s ? $"{s.AppId}:{s.Status}{(s.IsCurrent ? ":current" : "")} \"{Short(s.Title)}\"" : "-")} "
                + $"badges {Vis(e.MediaBadge)}{Vis(e.SoundBadge)} tip: {(e.MediaBadge?.ToolTip as string)?.Replace("\n", " | ")}");
        }
        panels[0].Scroller.MaxHeight = double.PositiveInfinity;
        Render(panels[0], Path.ChangeExtension(pngPath, ".switcher.png"), SwitcherPanel.Bg);
        var withMedia = sw.VisibleEntries.FirstOrDefault(e => e.Media?.Source is { IsCurrent: true })
                        ?? sw.VisibleEntries.FirstOrDefault(e => e.Media?.Source is not null);
        if (withMedia is not null)
        {
            var menu = sw.BuildMenu(withMedia);
            report.AppendLine("Menu for " + Short(withMedia.Window.Title) + ": "
                + string.Join(" / ", menu.Items.OfType<MenuItem>().Select(WindowSwitcher.HeaderText)));
            RenderElement(menu, Path.ChangeExtension(pngPath, ".menu.png"), SwitcherPanel.Bg);
        }
        sw.Hide();
        // How long one badge update's read takes (it runs on the switcher's thread every 300 ms).
        var monitor = new Deskwise.Media.MediaMonitor(System.Windows.Threading.Dispatcher.CurrentDispatcher, vd);
        var windows = sw.VisibleEntries.Select(e => e.Window).ToList();
        monitor.Map(windows);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 10; i++) monitor.Map(windows);
        report.AppendLine($"Map: {clock.Elapsed.TotalMilliseconds / 10:0.0} ms per update for {windows.Count} windows");
        File.WriteAllText(pngPath + ".txt", report.ToString());
        static string Short(string s) => s.Length > 42 ? s[..42] + "…" : s;
    }

    /// <summary>
    /// `Deskwise --test-mute Spotify`: mutes that app's audio sessions, reads them back, and puts them back as they
    /// were. Use it on a silent app. Writes the result to deskwise-mute-test.txt beside the exe.
    /// </summary>
    public static void TestMute(string processName)
    {
        var pids = System.Diagnostics.Process.GetProcessesByName(processName).Select(p => (uint)p.Id).ToHashSet();
        var before = Deskwise.Media.CoreAudio.GetSessions().Where(s => pids.Contains(s.ProcessId)).ToList();
        var lines = new List<string> { $"{processName}: {before.Count} sessions, active={before.Count(s => s.Active)}, muted={before.Count(s => s.Muted)}" };
        if (before.Count > 0 && !before.Any(s => s.Active && s.Peak > 0))
        {
            bool wasMuted = before.All(s => s.Muted);
            int n = Deskwise.Media.CoreAudio.SetMute(pids, !wasMuted);
            var flipped = Deskwise.Media.CoreAudio.GetSessions().Where(s => pids.Contains(s.ProcessId)).ToList();
            Deskwise.Media.CoreAudio.SetMute(pids, wasMuted);
            var after = Deskwise.Media.CoreAudio.GetSessions().Where(s => pids.Contains(s.ProcessId)).ToList();
            bool ok = flipped.All(s => s.Muted == !wasMuted) && after.All(s => s.Muted == wasMuted);
            lines.Add($"set {n} sessions to muted={!wasMuted}: read back {flipped.Count(s => s.Muted == !wasMuted)}/{flipped.Count}; restored: {after.Count(s => s.Muted == wasMuted)}/{after.Count}");
            lines.Add(ok ? "MUTE OK" : "MUTE FAILED");
        }
        else lines.Add("Skipped: it is making sound (or has no audio sessions).");
        File.WriteAllLines(Path.Combine(AppContext.BaseDirectory, "deskwise-mute-test.txt"), lines);
    }

    /// <summary>
    /// `Deskwise --test-drag out.txt`: opens the switcher off-screen with a test window of its own, drags that window's
    /// card over every desktop button, then really drops it on another desktop, on "All desktops", and back on this
    /// desktop, checking where Windows says it is after each. Touches no other window. Also writes out.png mid-drag.
    /// </summary>
    /// <summary>
    /// Runs the rule engine with "newWindowsOn": "primary" while a second Deskwise process (<see cref="OpenTestWindows"/>)
    /// opens windows on another monitor: one as it starts, then, once it has been running a while, a plain one, one a
    /// rule sends to that monitor, and a dialog. Checks where each ends up.
    /// </summary>
    public static void TestNewWindows(string configPath, string outPath)
    {
        var report = new StringBuilder();
        bool ok = true;
        void Check(bool pass, string what) { ok &= pass; report.AppendLine((pass ? "ok   " : "FAIL ") + what); }
        var all = Monitors.GetAll();
        var primary = all.First(m => m.IsPrimary);
        var other = all.FirstOrDefault(m => !m.IsPrimary);
        if (other is null) { File.WriteAllText(outPath, "SKIPPED: needs two monitors\n"); return; }

        // The helper opens one window before the engine starts (it hides and re-shows it later), so that window is not new.
        var helper = System.Diagnostics.Process.Start(Environment.ProcessPath!, $"--open-test-windows {other.Number}");
        PumpFor(1500);
        using var vd = new VirtualDesktopService();
        var config = ConfigStore.Load(configPath);
        Monitors.SetNames(config.MonitorNames);
        config.NewWindowsOn = "primary";
        config.NewWindowsIncludeStartup = false;
        config.ApplyOnStartup = false;
        config.Rules.Insert(0, new Rule { Name = "test: stays on the other monitor", Match = new WindowMatch { Title = "DW-TEST-RULE*" }, Monitor = other.Number.ToString() });
        using var engine = new Deskwise.Core.Engine.RuleEngine(vd, config);
        engine.Log += m => report.AppendLine("     log: " + m);
        engine.Start();
        try
        {
            PumpFor(14000);
            IntPtr Find(string title)
            {
                IntPtr found = IntPtr.Zero;
                Native.EnumWindows((h, _) => { if (Native.GetText(h) == title) { found = h; return false; } return true; }, IntPtr.Zero);
                return found;
            }
            string Where(string title) => Find(title) is var h && h != IntPtr.Zero && Monitors.ForWindow(h, all) is { } m ? m.Number.ToString() : "missing";
            report.AppendLine($"primary = monitor {primary.Number}, other = monitor {other.Number}");
            Check(Where("DW-TEST-START") == other.Number.ToString(), $"a window opened as the app starts stays where it opened (monitor {Where("DW-TEST-START")})");
            Check(Where("DW-TEST-NEW") == primary.Number.ToString(), $"a new window moves to the primary monitor (monitor {Where("DW-TEST-NEW")})");
            Check(Where("DW-TEST-RULE") == other.Number.ToString(), $"a window with a monitor rule goes where the rule says (monitor {Where("DW-TEST-RULE")})");
            Check(Where("DW-TEST-DIALOG") == other.Number.ToString(), $"a dialog stays by its owner's spot (monitor {Where("DW-TEST-DIALOG")})");
            Check(Where("DW-TEST-RESHOWN") == other.Number.ToString(), $"a window hidden and shown again isn't treated as new (monitor {Where("DW-TEST-RESHOWN")})");
        }
        finally
        {
            try { helper.Kill(); helper.WaitForExit(3000); } catch { }
        }
        report.AppendLine(ok ? "NEW WINDOWS OK" : "NEW WINDOWS FAILED");
        File.WriteAllText(outPath, report.ToString());
    }

    /// <summary>The second process for <see cref="TestNewWindows"/>: opens its windows on monitor <paramref name="monitor"/>.</summary>
    public static void OpenTestWindows(int monitor)
    {
        var target = Monitors.GetAll().First(m => m.Number == monitor);
        int slot = 0;
        Window Open(string title, bool show = true, Window? owner = null)
        {
            var w = new Window { Title = title, Width = 300, Height = 160, ShowActivated = false, ShowInTaskbar = owner is null, Owner = owner };
            var h = new System.Windows.Interop.WindowInteropHelper(w).EnsureHandle();
            // Place it before it shows, in physical pixels, the way an app opens a window where it wants it.
            int x = target.WorkArea.Left + 20 + (slot % 3) * 40, y = target.WorkArea.Top + 20 + (slot++ % 3) * 30;
            Native.SetWindowPos(h, IntPtr.Zero, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            if (show) w.Show();
            return w;
        }
        var reshown = Open("DW-TEST-RESHOWN");
        PumpFor(600);
        reshown.Hide();
        PumpFor(1500); // the test starts its rule engine now
        Open("DW-TEST-START");
        PumpFor(9500); // past the engine's 10 s "starting up" window
        var n = Open("DW-TEST-NEW");
        Open("DW-TEST-RULE");
        Open("DW-TEST-DIALOG", owner: n);
        reshown.Show();
        PumpFor(60000);
    }

    public static void TestDrag(string configPath, string outPath)
    {
        using var vd = new VirtualDesktopService();
        var config = ConfigStore.Load(configPath);
        Monitors.SetNames(config.MonitorNames);
        config.Switcher.Monitors = "one";
        config.Switcher.AllDesktops = true; // so the test window stays listed wherever it goes
        var report = new StringBuilder();
        bool ok = true;
        void Check(bool pass, string what) { ok &= pass; report.AppendLine((pass ? "ok   " : "FAIL ") + what); }

        // Windows only moves windows that have a taskbar button; this one sits off-screen.
        var win = new Window { Title = "Deskwise drag test", Width = 320, Height = 200, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = true };
        win.Show();
        var hwnd = new System.Windows.Interop.WindowInteropHelper(win).Handle;
        PumpFor(400);
        var sw = new WindowSwitcher(vd, new TestHost(config, outPath + ".rules.json")) { TestWindow = hwnd };
        try
        {
            var panels = sw.OpenOffScreen();
            WindowSwitcher.Entry? Find() => sw.VisibleEntries.FirstOrDefault(e => e.Window.Handle == hwnd);
            if (Find() is not { } entry) { Check(false, "the test window is listed"); return; }
            var desktops = vd.GetDesktops();
            var current = desktops.First(d => d.IsCurrent);
            report.AppendLine($"{desktops.Count} desktops, current {current.Number} {current.Name}");

            Check(panels[0].DropTargetCenters().Count() == desktops.Count, $"{desktops.Count} buttons before the drag");
            Check(sw.BeginDrag(entry), "drag starts");
            var centers = panels[0].DropTargetCenters().ToList();
            Check(centers.Count == desktops.Count + 2, $"{centers.Count} buttons during the drag (desktops + New + All)");
            foreach (var (target, c) in centers)
                Check(sw.DragTo((int)c.X, (int)c.Y) == target, $"hovering “{target.Text}” at {c.X:0},{c.Y:0} picks it");
            var card = entry.Card.PointToScreen(new Point(20, 20));
            Check(sw.DragTo((int)card.X, (int)card.Y) is null, "hovering the card itself picks nothing");
            var other = desktops.FirstOrDefault(d => !d.IsCurrent);
            var otherCenter = centers.FirstOrDefault(c => c.Target.Desktop == other?.Id).Center;
            if (other is not null) sw.DragTo((int)otherCenter.X, (int)otherCenter.Y);
            panels[0].Scroller.MaxHeight = double.PositiveInfinity;
            Render(panels[0], Path.ChangeExtension(outPath, ".png"), SwitcherPanel.Bg);
            sw.EndDrag();
            Check(panels[0].DropTargetCenters().Count() == desktops.Count && Math.Abs(entry.Card.Opacity - 1) < 0.01, "cancelling hides the extra buttons and restores the card");
            Check(!sw.DragRelease(entry), "a release after a cancelled drag is a click");

            if (other is null) { report.AppendLine("Only one desktop: skipped the real drops."); return; }
            void DropOn(Func<DropTarget, bool> which, string name)
            {
                var e = Find()!;
                sw.DragPress(e);
                sw.BeginDrag(e);
                var t = panels[0].DropTargetCenters().First(c => which(c.Target));
                sw.DragTo((int)t.Center.X, (int)t.Center.Y);
                Check(sw.DragRelease(e), $"dropping on {name} isn't a click");
                PumpFor(300);
            }
            DropOn(t => t.Desktop == other.Id, $"desktop {other.Number}");
            Check(vd.GetWindowDesktopId(hwnd) == other.Id && !vd.IsWindowPinned(hwnd), $"window is on desktop {other.Number}");
            Check(Find()?.Desktop?.Id == other.Id, "switcher shows it there");
            DropOn(t => t.AllDesktops, "All desktops");
            Check(vd.IsWindowPinned(hwnd), "window is on all desktops");
            DropOn(t => t.Desktop == current.Id, $"desktop {current.Number}");
            Check(vd.GetWindowDesktopId(hwnd) == current.Id && !vd.IsWindowPinned(hwnd), $"window is back on desktop {current.Number}, not on all");
        }
        finally
        {
            sw.Hide();
            if (vd.IsWindowPinned(hwnd)) vd.SetWindowPinned(hwnd, false);
            win.Close();
            report.AppendLine(ok ? "DRAG OK" : "DRAG FAILED");
            File.WriteAllText(outPath, report.ToString());
        }
    }

    /// <summary>
    /// `Deskwise --render-looks out.png`: opens the switcher off-screen with big icons on, the biggest group at 60% and
    /// the next as text only, checks the cards and icons, and draws it (grey boxes stand in for the live previews,
    /// which can't be captured). Then sets a group's look through the right-click menu's code, on a copy of the config.
    /// </summary>
    public static void RenderLooks(string configPath, string pngPath)
    {
        using var vd = new VirtualDesktopService();
        var config = ConfigStore.Load(configPath);
        Monitors.SetNames(config.MonitorNames);
        config.Switcher.Monitors = "one";
        config.Switcher.Thumbnails = true;
        config.Switcher.Groups = null;
        var report = new StringBuilder();
        bool ok = true;
        void Check(bool pass, string what) { ok &= pass; report.AppendLine((pass ? "ok   " : "FAIL ") + what); }

        var probe = new WindowSwitcher(vd, new TestHost(ConfigStore.Clone(config), pngPath + ".rules.json"));
        probe.OpenOffScreen();
        var groups = probe.VisibleEntries.Where(e => e.Group.Length > 0).GroupBy(e => e.Group)
            .OrderByDescending(g => g.Count()).Select(g => g.Key).ToList();
        probe.Hide();
        report.AppendLine("groups: " + string.Join(", ", groups));
        if (groups.Count < 2) { report.AppendLine("Needs two groups with windows."); File.WriteAllText(pngPath + ".txt", report.ToString()); return; }
        string small = groups[0], text = groups[1];

        config.Switcher.LargeIcons = true;
        config.Switcher.Groups = new() { [small] = new GroupLook { Scale = 0.6 }, [text.ToUpperInvariant()] = new GroupLook { Style = "text" } };
        var host = new TestHost(config, pngPath + ".rules.json");
        var sw = new WindowSwitcher(vd, host);
        var panel = sw.OpenOffScreen()[0];
        panel.Scroller.MaxHeight = double.PositiveInfinity;
        PumpFor(600);
        panel.PlaceThumbnails();
        double dpi = VisualTreeHelper.GetDpi(panel).DpiScaleX;

        var entries = sw.VisibleEntries.ToList();
        Check(entries.Where(e => e.Group == small).All(e => Math.Abs(e.Card.Width - 280 * 0.6) < 0.01 && e.Preview is not null),
            $"“{small}” cards are 60% wide ({280 * 0.6:0}) with previews");
        Check(entries.Where(e => e.Group == text).All(e => e.Preview is null && e.Card.ActualHeight < 60),
            $"“{text}” is text only (names match ignoring case): rows {entries.Where(e => e.Group == text).Select(e => e.Card.ActualHeight).DefaultIfEmpty().Max():0} high");
        Check(entries.Where(e => e.Group != small && e.Group != text).All(e => Math.Abs(e.Card.Width - 280) < 0.01), "other cards are normal size");
        Check(entries.Count > 0 && entries.All(e => e.CloseButton is { IsVisible: true, ActualWidth: > 10 }), $"all {entries.Count} cards have a close button");
        var withPreview = entries.Where(e => e.ThumbRect is not null).ToList();
        int icons = panel.IconLayer?.Children.Count ?? 0;
        Check(withPreview.Count > 0 && icons == withPreview.Count, $"{icons} big icons for {withPreview.Count} live previews");
        foreach (var e in entries)
        {
            string icon = e.LargeIcon is BitmapSource b ? $"{b.PixelWidth}px" : e.LargeIconLoaded ? "none" : "-";
            report.AppendLine($"  {Short(e.Group),-14} {Short(e.Window.ProcessName),-14} scale {e.Scale:0.##} card {e.Card.ActualWidth:0}×{e.Card.ActualHeight:0} "
                + $"{(e.Preview is null ? "text" : e.ThumbRect is { } r ? $"preview {r.Width:0}×{r.Height:0}px" : "no preview")} big icon {icon}");
        }
        if (panel.IconLayer is { } layer)
            foreach (var (img, e) in layer.Children.OfType<Image>().Zip(withPreview))
            {
                double want = Math.Round(Math.Min(48 * e.Scale * dpi, e.ThumbRect!.Value.Height * 0.5));
                Check(Math.Abs(img.Width * dpi - want) < 1.5 && Canvas.GetLeft(img) * dpi >= e.ThumbRect.Value.Left && (Canvas.GetTop(img) + img.Height) * dpi <= e.ThumbRect.Value.Bottom + 0.5,
                    $"{Short(e.Window.ProcessName)}: icon {img.Width * dpi:0}px (want {want:0}) in its preview's bottom-left corner");
            }
        RenderWithIcons(panel, entries, Path.ChangeExtension(pngPath, ".png"));

        // The right-click menu's group items, on the copy of the config.
        var one = entries.First(e => e.Group == small);
        var menu = sw.BuildMenu(one);
        var item = menu.Items.OfType<MenuItem>().FirstOrDefault(m => WindowSwitcher.HeaderText(m).StartsWith("Show the"));
        Check(item is not null, "the menu has " + (item is null ? "no group item" : $"“{WindowSwitcher.HeaderText(item)}”: "
            + string.Join(" / ", item.Items.OfType<MenuItem>().Select(m => (m.IsChecked ? "✓" : "") + WindowSwitcher.HeaderText(m)))));
        sw.SetGroupLook(one, l => l.Scale = 1);
        Check(host.Config.Switcher.LookFor(small).IsDefault && host.Config.Switcher.Groups?.Count == 1, "Normal size removes the group's entry");
        sw.SetGroupLook(one, l => l.Style = "text");
        Check(host.Config.Switcher.LookFor(small).TextOnly, "As text saves it");
        sw.SetGroupLook(one, l => l.Style = "text");
        Check(host.Log.Last() == "change: nothing to save", "choosing the same again saves nothing");
        sw.Hide();

        // A limit: only the group's most recent window shows until it is opened up.
        var limited = ConfigStore.Clone(config);
        limited.Switcher.MonitorSections = false;
        limited.Switcher.Groups = new() { [small] = new GroupLook { Show = 1 } };
        var sw2 = new WindowSwitcher(vd, new TestHost(limited, pngPath + ".rules.json"));
        var panel2 = sw2.OpenOffScreen()[0];
        panel2.Scroller.MaxHeight = double.PositiveInfinity;
        PumpFor(300);
        var first = sw2.VisibleEntries.Where(e => e.Group == small).ToList();
        int all = first.FirstOrDefault()?.GroupTotal ?? 0;
        Check(all >= 2 && first.Count == 1 && first[0].GroupLimit == 1,
            $"“{small}” limited to 1 shows {first.Count} of {all}");
        Check(sw2.VisibleEntries.Where(e => e.Group != small).All(e => e.GroupLimit == 0), "other groups have no limit");
        RenderWithIcons(panel2, sw2.VisibleEntries.ToList(), Path.ChangeExtension(pngPath, ".limit.png"));
        if (first.Count > 0) sw2.ToggleGroup(first[0]);
        PumpFor(200);
        Check(sw2.VisibleEntries.Count(e => e.Group == small) == all, $"the button shows all {all}");
        Check(first.Count > 0 && first[0].Mru == sw2.VisibleEntries.Where(e => e.Group == small).Min(e => e.Mru), "the one it showed was the most recent");
        RenderWithIcons(panel2, sw2.VisibleEntries.ToList(), Path.ChangeExtension(pngPath, ".limit-open.png"));
        if (first.Count > 0) sw2.ToggleGroup(sw2.VisibleEntries.First(e => e.Group == small));
        Check(sw2.VisibleEntries.Count(e => e.Group == small) == 1, "and again folds it back to 1");
        sw2.SetFilter(" ", panel2); sw2.SetFilter("a", panel2);
        Check(sw2.VisibleEntries.All(e => !e.Collapsed && e.GroupLimit == 0), "typing searches every window, limit or not");
        var json = System.Text.Json.JsonSerializer.Serialize(limited, ConfigStore.Options);
        Check(json.Contains("\"show\": 1") && !System.Text.Json.JsonSerializer.Serialize(config, ConfigStore.Options).Contains("\"show\""), "\"show\" is saved only where it is set");
        sw2.Hide();
        report.AppendLine(ok ? "LOOKS OK" : "LOOKS FAILED");
        File.WriteAllText(pngPath + ".txt", report.ToString());
        static string Short(string s) => s.Length > 14 ? s[..14] : s;
    }

    /// <summary>Draws a switcher window with grey boxes where the live previews go and the big icons over them.</summary>
    static void RenderWithIcons(SwitcherPanel p, List<WindowSwitcher.Entry> entries, string path)
    {
        p.UpdateLayout();
        p.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        var content = (FrameworkElement)p.Content;
        var dpi = VisualTreeHelper.GetDpi(p);
        double width = content.ActualWidth + content.Margin.Left + content.Margin.Right;
        double height = content.ActualHeight + content.Margin.Top + content.Margin.Bottom;
        var bmp = new RenderTargetBitmap((int)(width * dpi.DpiScaleX), (int)(height * dpi.DpiScaleY), 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        var under = new DrawingVisual();
        using (var dc = under.RenderOpen()) dc.DrawRectangle(SwitcherPanel.Bg, null, new Rect(0, 0, width, height));
        bmp.Render(under);
        bmp.Render(content);
        var previews = new DrawingVisual();
        using (var dc = previews.RenderOpen())
            foreach (var e in entries.Where(e => e.ThumbRect is not null))
            {
                var r = e.ThumbRect!.Value;
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x55, 0x58, 0x62)), null,
                    new Rect(r.X / dpi.DpiScaleX, r.Y / dpi.DpiScaleY, r.Width / dpi.DpiScaleX, r.Height / dpi.DpiScaleY));
            }
        bmp.Render(previews);
        if (p.IconLayer is { } layer) bmp.Render(layer);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(path);
        enc.Save(f);
    }

    /// <summary>
    /// `Deskwise --test-touch out.txt`: lists touchscreens and where their touches go, checks Deskwise reads Windows'
    /// stored mapping the way Windows uses it, and that the administrator helper refuses paths that aren't a present
    /// touchscreen and display (before it writes anything). Changes nothing.
    /// </summary>
    public static void TestTouch(string outPath)
    {
        var report = new StringBuilder();
        bool ok = true;
        void Check(bool pass, string what) { ok &= pass; report.AppendLine((pass ? "ok   " : "FAIL ") + what); }
        var monitors = Monitors.GetAll();
        foreach (var m in monitors)
            report.AppendLine($"monitor {m.Number} {m.DeviceName} {m.Bounds.Width}x{m.Bounds.Height} -> {Touch.TouchScreens.MonitorInterfacePath(m.DeviceName)}");
        var screens = Touch.TouchScreens.GetAll();
        report.AppendLine($"{screens.Count} touchscreen(s); touch monitors: {string.Join(", ", Touch.TouchScreens.TouchMonitors())}");
        foreach (var t in screens)
        {
            var stored = Touch.TouchScreens.StoredMapping(t.DevicePath);
            report.AppendLine($"  {t.Name} ({t.Contacts} points) {t.DevicePath}\n    instance {Touch.TouchScreens.InstanceIdFromPath(t.DevicePath)}\n    touches go to {t.Monitor}; stored: {stored ?? "(none)"}");
            var on = monitors.FirstOrDefault(m => m.DeviceName.Equals(t.Monitor, StringComparison.OrdinalIgnoreCase));
            Check(on is not null, $"{t.Name}'s display is a connected monitor ({on?.Number})");
            if (on is not null && stored is not null)
                Check(string.Equals(stored, Touch.TouchScreens.MonitorInterfacePath(on.DeviceName), StringComparison.OrdinalIgnoreCase),
                    "Windows' stored mapping names that same display, in the form Deskwise writes");
        }
        Check(Touch.TouchScreens.ApplyMapping(@"\\?\HID#NOT_A_DEVICE#0&0#{4d1e55b2-f16f-11cf-88cb-001111000030}", @"\\?\DISPLAY#X#0#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}") == 3,
            "the helper refuses a device that isn't a touchscreen here");
        if (screens.Count > 0)
            Check(Touch.TouchScreens.ApplyMapping(screens[0].DevicePath, @"\\?\DISPLAY#NOPE#0#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}") == 3,
                "the helper refuses a display that isn't connected");
        report.AppendLine(ok ? "TOUCH OK" : "TOUCH FAILED");
        File.WriteAllText(outPath, report.ToString());
    }

    /// <summary>The quick view's own settings, against the windows open now. Pictures: .quick-narrow.png and .quick-text.png.</summary>
    static string CheckQuickView(VirtualDesktopService vd, RuleConfig original, string pngPath)
    {
        var report = new StringBuilder();
        void Expect(string what, bool ok) => report.AppendLine($"{(ok ? "OK" : "FAILED")}  quick view: {what}");
        T With<T>(QuickViewSettings quick, Func<WindowSwitcher, T> look)
        {
            var config = ConfigStore.Clone(original);
            config.Switcher.Quick = quick;
            var sw = new WindowSwitcher(vd, new TestHost(config, pngPath + ".rules.json"));
            sw.OpenOffScreen(SwitcherView.Quick);
            PumpFor(100);
            try { return look(sw); }
            finally { sw.Hide(); }
        }
        List<IntPtr> Listed(QuickViewSettings q) => With(q, sw => sw.VisibleEntries.Select(e => e.Window.Handle).ToList());

        var all = With(new(), sw => sw.VisibleEntries.Select(e => e.Window).ToList());
        if (all.Count < 4) return "quick view: too few windows open to check its settings\n";
        var every = all.Select(w => w.Handle).ToList();
        Expect($"of {all.Count} windows, the 3 most recent", Listed(new() { Show = 3 }).SequenceEqual(every.Take(3)));
        var app = all[1].ProcessName;
        Expect($"{app} left out, the rest in the same order", Listed(new() { Exclude = [new() { Process = app }] })
            .SequenceEqual(all.Where(w => !w.ProcessName.Equals(app, StringComparison.OrdinalIgnoreCase)).Select(w => w.Handle)));
        Expect("left-out windows don't count towards the most shown", Listed(new() { Show = 2, Exclude = [new() { Process = app }] }).Count
            == Math.Min(2, all.Count(w => !w.ProcessName.Equals(app, StringComparison.OrdinalIgnoreCase))));
        string title = System.Text.RegularExpressions.Regex.Escape(all[2].Title);
        Expect("one window left out by its title", !Listed(new() { Exclude = [new() { Title = title }] }).Contains(all[2].Handle));
        Expect("a pattern that can't be read leaves nothing out", Listed(new() { Exclude = [new() { Title = "(" }] }).SequenceEqual(every));
        Expect("without minimized windows", Listed(new() { SkipMinimized = true }).SequenceEqual(all.Where(w => !w.Minimized).Select(w => w.Handle)));
        var wide = Listed(new() { AllDesktops = true });
        Expect($"with other desktops' windows too ({wide.Count})", every.All(wide.Contains) && wide.Count >= every.Count);

        // Where Alt+Tab lands with one press: the window before the one you're in, listed or not.
        // The PC may be in use: only a try during which the window in front stayed the same counts.
        bool? starts = null, startsLeftOut = null;
        for (int i = 0; i < 20 && (starts is null || startsLeftOut is null); i++)
        {
            var hwnd = Deskwise.Core.Interop.Native.GetForegroundWindow();
            var front = With(new(), sw => sw.VisibleEntries.FirstOrDefault(e => e.Window.Handle == hwnd)?.Window);
            if (front is null) { PumpFor(300); continue; }
            var quick = new QuickViewSettings { Exclude = [new() { Process = front.ProcessName }] };
            var shown = With(new(), sw => sw.VisibleEntries[0].Window.Handle == hwnd ? sw.SelectedEntry == sw.VisibleEntries[1] : (bool?)null);
            var hidden = With(quick, sw => sw.SelectedEntry == sw.VisibleEntries[0] && sw.VisibleEntries.All(e => e.Window.Handle != hwnd));
            if (Deskwise.Core.Interop.Native.GetForegroundWindow() != hwnd) continue;
            starts ??= shown;
            startsLeftOut ??= hidden;
        }
        void ExpectIfSeen(string what, bool? ok) { if (ok is { } b) Expect(what, b); else report.AppendLine($"NOT CHECKED  quick view: {what} (no listed window stayed in front)"); }
        ExpectIfSeen("starts on the window before the one you're in", starts);
        ExpectIfSeen("and still does when the one you're in is left out", startsLeftOut);

        foreach (double percent in new[] { 20.0, 40, 100 })
            foreach (double size in new[] { 0.4, 0.8, 1.5 })
            {
                var (width, most, cut) = With(new() { Width = percent, Size = size }, sw =>
                {
                    var p = sw.Panels[0];
                    double monitor = p.Monitor.WorkArea.Width / VisualTreeHelper.GetDpi(p).DpiScaleX;
                    bool cutOff = sw.VisibleEntries.Any(e => e.Card.TransformToAncestor(p).TransformBounds(new Rect(e.Card.RenderSize)) is var r && (r.Left < 0 || r.Right > p.ActualWidth));
                    // One card is the least there can be.
                    return (p.ActualWidth, Math.Max(monitor * percent / 100, 280 * size + 80), cutOff);
                });
                Expect($"{percent}% wide, cards {size:0.0#}: {width:0} of at most {most:0}", width <= most + 1 && !cut);
            }
        foreach (var (name, quick) in new (string, QuickViewSettings)[]
                 { ("quick-narrow", new() { Width = 30, Show = 8 }), ("quick-text", new() { Width = 40, Style = "text", Size = 1 }), ("quick-icons", new() { Show = 5, Style = "icons" }) })
            With(quick, sw => { Render(sw.Panels[0], Path.ChangeExtension(pngPath, $".{name}.png"), SwitcherPanel.Bg); return 0; });
        return report.ToString();
    }

    internal static void PumpFor(int ms)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) => { t.Stop(); frame.Continue = false; };
        t.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    public static void RenderSwitcher(string configPath, string pngPath)
    {
        using var vd = new VirtualDesktopService();
        var original = ConfigStore.Load(configPath);
        Monitors.SetNames(original.MonitorNames);
        var report = new StringBuilder();
        foreach (var mode in new[] { "one", "each" })
        {
            var config = ConfigStore.Clone(original);
            config.Switcher.Monitors = mode;
            var gearHost = new TestHost(config, pngPath + ".rules.json");
            var switcher = new WindowSwitcher(vd, gearHost);
            var panels = switcher.OpenOffScreen();
            for (int i = 0; i < panels.Count; i++)
            {
                var file = Path.ChangeExtension(pngPath, $".{mode}-{i + 1}.png");
                panels[i].Scroller.MaxHeight = double.PositiveInfinity; // show everything in the picture
                Render(panels[i], file, SwitcherPanel.Bg);
                report.AppendLine($"{mode}: panel {i + 1} on monitor {panels[i].Monitor.Number}{(panels[i].IsMain ? " (keyboard)" : "")}: "
                    + $"{switcher.VisibleEntries.Count(e => e.Panel == panels[i])} windows -> {Path.GetFileName(file)}");
            }
            report.AppendLine($"{mode}: order " + string.Join(", ", switcher.VisibleEntries.Select(e => $"M{e.Monitor?.Number}:{e.Window.ProcessName}")));
            bool oneGear = panels.All(p => p.SettingsButton.IsVisible == p.IsMain);
            panels.First(p => p.IsMain).SettingsButton.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
                System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            report.AppendLine($"{mode}: settings gear {(oneGear && gearHost.Log.Contains("open settings") && !switcher.IsOpen ? "OK" : "FAILED")} (on the main panel only; closes the switcher and opens settings)");
            switcher.Hide();
        }

        // The quick view: a strip of the current desktop's windows, most recent first; then only the monitor in use.
        foreach (bool activeOnly in new[] { false, true })
        {
            var config = ConfigStore.Clone(original);
            config.Switcher.Quick ??= new();
            config.Switcher.Quick.ActiveMonitor = activeOnly;
            var quick = new WindowSwitcher(vd, new TestHost(config, pngPath + ".rules.json"));
            var panels = quick.OpenOffScreen(SwitcherView.Quick);
            string name = activeOnly ? "quick-monitor" : "quick";
            var file = Path.ChangeExtension(pngPath, $".{name}.png");
            Render(panels[0], file, SwitcherPanel.Bg);
            bool oneMonitor = quick.VisibleEntries.All(e => e.Monitor?.Handle == panels[0].Monitor.Handle);
            report.AppendLine($"{name}: {panels.Count} panel on monitor {panels[0].Monitor.Number}, {quick.VisibleEntries.Count} windows, "
                + $"groups {quick.VisibleEntries.Count(e => e.Group.Length > 0)}, other desktops {quick.VisibleEntries.Count(e => !e.Pinned && e.Desktop is { IsCurrent: false })}"
                + (activeOnly ? $", all on that monitor {oneMonitor}" : "") + $" -> {Path.GetFileName(file)}");
            quick.Hide();
        }

        report.Append(CheckQuickView(vd, original, pngPath));

        // The menu, for a browser window if there is one (it has both "Always for" submenus).
        var host = new TestHost(ConfigStore.Clone(original), pngPath + ".rules.json");
        var sw = new WindowSwitcher(vd, host);
        sw.OpenOffScreen();
        var entry = sw.VisibleEntries.FirstOrDefault(e => QuickRules.SiteName(e.Window) is not null)
                    ?? sw.VisibleEntries.FirstOrDefault(e => e.Window.ProcessName.Length > 0);
        if (entry is null) { report.AppendLine("No windows to build a menu for."); File.WriteAllText(pngPath + ".txt", report.ToString()); return; }
        // A picture of the menu's top level, laid out on its own: a real menu would open on screen.
        RenderElement(sw.BuildMenu(entry), Path.ChangeExtension(pngPath, ".menu.png"), SwitcherPanel.Bg);
        {
            // And one submenu, moved into a menu of its own.
            var full = sw.BuildMenu(entry);
            var always = full.Items.OfType<MenuItem>().First(m => WindowSwitcher.HeaderText(m).StartsWith("Always"));
            var sub = new ContextMenu();
            foreach (var d in full.Resources.MergedDictionaries) sub.Resources.MergedDictionaries.Add(d);
            foreach (var item in always.Items.Cast<object>().ToList()) { always.Items.Remove(item); sub.Items.Add(item); }
            RenderElement(sub, Path.ChangeExtension(pngPath, ".submenu.png"), SwitcherPanel.Bg);
            var desk = sub.Items.OfType<MenuItem>().First();
            var deskMenu = new ContextMenu();
            foreach (var d in full.Resources.MergedDictionaries) deskMenu.Resources.MergedDictionaries.Add(d);
            foreach (var item in desk.Items.Cast<object>().ToList()) { desk.Items.Remove(item); deskMenu.Items.Add(item); }
            RenderElement(deskMenu, Path.ChangeExtension(pngPath, ".desktops.png"), SwitcherPanel.Bg);
        }
        report.AppendLine($"\n--- menu for {entry.Window.ProcessName} “{entry.Window.Title}” (site: {QuickRules.SiteName(entry.Window) ?? "none"})");
        Dump(sw.BuildMenu(entry).Items, report, "");

        var before = JsonSerializer.Serialize(host.Config, ConfigStore.Options);
        string app = WindowSwitcher.AppName(entry.Window);
        void Click(params string[] path)
        {
            ItemsControl node = sw.BuildMenu(entry);
            foreach (var header in path)
                node = node.Items.OfType<MenuItem>().FirstOrDefault(m => WindowSwitcher.HeaderText(m).StartsWith(header))
                       ?? throw new InvalidOperationException($"No menu item “{header}” in {string.Join(" > ", path)}");
            ((MenuItem)node).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            report.AppendLine($"clicked {string.Join(" > ", path)}");
        }
        string Rules() => string.Join("\n", host.Config.Rules.Select(r => "  " + JsonSerializer.Serialize(r, ConfigStore.Options).ReplaceLineEndings(" ")));

        try { UseMenu(); }
        catch (Exception ex) { report.AppendLine("FAILED: " + ex); }
        File.WriteAllText(pngPath + ".txt", report.ToString());
        sw.Hide();

        void UseMenu()
        {
        report.AppendLine("\n--- using the App menu");
        var always = $"Always for {app}";
        // Changing a group that only this rule uses would drop it from the menu, so only try groups on a rule without one.
        var originalGroup = QuickRules.Find(host.Config, QuickRules.MatchFor(entry.Window, RuleScope.App))?.Group;
        var group = originalGroup is null ? host.Config.Rules.FirstOrDefault(r => r.Group is not null && !r.Disabled)?.Group : null;
        Click(always, "Open on desktop", "All desktops");
        Click(always, "Keep it there");
        if (group is not null) Click(always, "Switcher group", group);
        if (Monitors.GetAll().Count > 1) Click(always, "Open on monitor", "Monitor 2");
        report.AppendLine(Rules());
        report.AppendLine("menu now:");
        Dump(sw.BuildMenu(entry).Items.OfType<MenuItem>().Where(m => WindowSwitcher.HeaderText(m).StartsWith("Always")).Cast<object>(), report, "");
        Click(always, "Open on desktop", "Wherever it opens");
        if (group is not null) Click(always, "Switcher group", "No group");
        if (Monitors.GetAll().Count > 1) Click(always, "Open on monitor", "Wherever it opens");
        Click(always, "Hide from switcher");
        Click(always, "Hide from switcher");
        if (QuickRules.SiteName(entry.Window) is { } site)
        {
            var siteGroup = host.Config.Rules.FirstOrDefault(r => r.Group is not null && !r.Disabled)?.Group;
            Click($"Always for “{site}”", "Open on desktop", "All desktops");
            if (siteGroup is not null) Click($"Always for “{site}”", "Switcher group", siteGroup);
            report.AppendLine(Rules());
            Click($"Always for “{site}”", "Open on desktop", "Wherever it opens");
            if (siteGroup is not null) Click($"Always for “{site}”", "Switcher group", "No group");
        }
        var after = JsonSerializer.Serialize(host.Config, ConfigStore.Options);
        report.AppendLine(after == before ? "UNDO OK: config back to how it started" : "UNDO CHANGED:\n" + after);
        report.AppendLine("host log:\n" + string.Join("\n", host.Log.Select(l => "  " + l)));
        }
    }

    static void Dump(System.Collections.IEnumerable items, StringBuilder sb, string indent)
    {
        foreach (var o in items)
        {
            if (o is Separator) { sb.AppendLine(indent + "----"); continue; }
            if (o is not MenuItem m) continue;
            sb.AppendLine($"{indent}{(m.IsChecked ? "[x] " : "")}{WindowSwitcher.HeaderText(m)}{(m.IsEnabled ? "" : "  (disabled)")}{(m.InputGestureText is { Length: > 0 } g ? "   " + g : "")}");
            Dump(m.Items, sb, indent + "    ");
        }
    }

    internal sealed class TestHost(RuleConfig config, string savePath) : ISwitcherHost
    {
        public RuleConfig Config { get; private set; } = config;
        public List<string> Log { get; } = new();

        public RuleConfig? ChangeRules(Func<RuleConfig, bool> change)
        {
            var copy = ConfigStore.Clone(Config);
            if (!change(copy)) { Log.Add("change: nothing to save"); return null; }
            ConfigStore.Save(savePath, copy);
            Config = ConfigStore.Load(savePath);
            Log.Add($"saved: {Config.Rules.Count} rules");
            return Config;
        }

        public void EditRule(WindowInfo window, RuleScope scope, string appName) => Log.Add($"edit rule {scope} {appName}");
        public void OpenSettings() => Log.Add("open settings");
        public void Notify(string message, bool warning) => Log.Add((warning ? "warning: " : "note: ") + message);
    }

    static void RenderElement(FrameworkElement e, string path, Brush background)
    {
        e.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        e.Arrange(new Rect(e.DesiredSize));
        e.UpdateLayout();
        double scale = 1.25;
        var bmp = new RenderTargetBitmap((int)(e.ActualWidth * scale) + 16, (int)(e.ActualHeight * scale) + 16, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var bg = new DrawingVisual();
        using (var dc = bg.RenderOpen()) dc.DrawRectangle(background, null, new Rect(0, 0, e.ActualWidth + 20, e.ActualHeight + 20));
        bmp.Render(bg);
        bmp.Render(e);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(path);
        enc.Save(f);
    }

    static void Render(Window w, string path, Brush? background = null)
    {
        w.UpdateLayout();
        w.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        var content = (FrameworkElement)w.Content;
        var dpi = VisualTreeHelper.GetDpi(w);
        // The content is drawn at its margin offset, so the bitmap must include the margins.
        double width = content.ActualWidth + content.Margin.Left + content.Margin.Right;
        double height = content.ActualHeight + content.Margin.Top + content.Margin.Bottom;
        var bmp = new RenderTargetBitmap((int)(width * dpi.DpiScaleX), (int)(height * dpi.DpiScaleY),
            96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        var bg = new DrawingVisual();
        using (var dc = bg.RenderOpen())
            dc.DrawRectangle(background ?? SystemBackdrop(), null, new Rect(0, 0, width, height));
        bmp.Render(bg);
        bmp.Render(content);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(path);
        enc.Save(f);
    }
}
