using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using Deskwise.Core.Engine;
using Deskwise.Core.Interop;
using Deskwise.Core.Rules;
using Deskwise.Core.Windowing;
using Deskwise.Links;

namespace Deskwise;

/// <summary>
/// `Deskwise --test-extras out.txt`: checks desktop shortcuts (keys only, no desktop is switched), sizing and placing
/// a window, putting windows back, and link rules. It shows one small window of its own for a second or two.
/// </summary>
static class ExtraTests
{
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    static void Pump(int ms)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) => { t.Stop(); frame.Continue = false; };
        t.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    /// <summary>`Deskwise --open-test-window title`: a window from another process, for a few seconds.</summary>
    public static void OpenOne(string title)
    {
        var w = new Window { Title = title, Width = 420, Height = 300, ShowActivated = false };
        w.Show();
        Pump(20000); // the test closes it when it has finished
    }

    public static void Run(string outPath)
    {
        var lines = new List<string>();
        bool ok = true;
        void Check(bool pass, string what) { ok &= pass; lines.Add((pass ? "ok   " : "FAIL ") + what); }
        static bool Near(RECT a, RECT b, int by = 2) =>
            Math.Abs(a.Left - b.Left) <= by && Math.Abs(a.Top - b.Top) <= by && Math.Abs(a.Right - b.Right) <= by && Math.Abs(a.Bottom - b.Bottom) <= by;

        // Changed rules apply by themselves to an open window that the config's one rule matches; unchanged ones leave it be.
        void CheckRuleChanges(RuleEngine engine, IntPtr window)
        {
            var monitor = Monitors.GetAll().First(m => m.IsPrimary);
            RECT At(string place) => Placement.Resolve(place, monitor.WorkArea)!.Value;
            bool Is(string place) => Placement.FrameOf(window) is { } f && Near(f, At(place));
            void ByHand(string place) { Placement.Apply(window, place, monitor); Pump(200); }
            RuleConfig Change(Action<RuleConfig> change) { var c = ConfigStore.Clone(engine.Config); change(c); return c; }

            ByHand("center");
            engine.UpdateConfig(Change(c => { c.Rules[0].Group = "Test"; c.Rules[0].Name = "renamed"; c.Switcher.Thumbnails = false; }));
            Pump(300);
            Check(Is("center"), "a window moved by hand stays there when a rule's group or name, or another setting, changes");
            engine.UpdateConfig(Change(c => c.Rules[0].Position = "left-third"));
            Pump(300);
            Check(Is("left-third"), "changing where a rule puts windows moves the open one right away, with applyOnStartup off too");
            engine.Paused = true;
            engine.UpdateConfig(Change(c => c.Rules[0].Position = "bottom-right"));
            Pump(300);
            Check(Is("left-third"), "nothing moves while rules are paused");
            engine.Paused = false;
            Pump(300);
            Check(Is("bottom-right"), "the change is applied when they're resumed");
            engine.UpdateConfig(Change(c => c.Rules[0].Disabled = true));
            ByHand("center");
            engine.UpdateConfig(Change(c => c.Rules[0].Disabled = false));
            Pump(300);
            Check(Is("bottom-right"), "turning a rule back on applies it");

            ByHand("center");
            using var vd = new VirtualDesktopService();
            using var late = new RuleEngine(vd, Change(c => c.ApplyOnStartup = false));
            late.Start();
            var unrelated = ConfigStore.Clone(late.Config);
            unrelated.Switcher.LargeIcons = !unrelated.Switcher.LargeIcons;
            late.UpdateConfig(unrelated);
            Pump(300);
            Check(Is("center"), "with applyOnStartup off, a window already open at the start isn't moved by an unrelated change");
        }
        try
        {
            // ---- Size and place: the arithmetic ----
            var work = new RECT(0, 0, 5120, 1400);
            Check(Placement.Resolve("left", work) is { Left: 0, Top: 0, Right: 2560, Bottom: 1400 }, "left is the left half");
            Check(Placement.Resolve("Right Third", work) is { Left: 3413, Right: 5120, Bottom: 1400 }, "right third reaches the right edge");
            Check(Placement.Resolve("middle-third", work) is { Left: 1707, Right: 3413 }, "the thirds meet");
            Check(Placement.Resolve("25,0,50,100", work) is { Left: 1280, Right: 3840 }, "percent: 25,0,50,100 is the middle half");
            Check(Placement.Resolve("bottom-right", new RECT(1836, 1440, 2860, 2000)) is { Left: 2348, Top: 1720, Right: 2860, Bottom: 2000 }, "a quarter on a monitor that doesn't start at 0,0");
            Check(Placement.IsValid("maximised") && Placement.IsValid("centre") && !Placement.IsValid("sideways") && !Placement.IsValid("60,0,50,100") && !Placement.IsValid("0,0,2,2"),
                "maximised/centre are understood; nonsense, off-screen and tiny boxes are refused");

            // ---- Size and place, and putting windows back: a real window ----
            var primary = Monitors.GetAll().First(m => m.IsPrimary);
            var win = new Window { Title = "DW-TEST-PLACE", Width = 420, Height = 300, ShowActivated = false, ShowInTaskbar = true };
            var h = new System.Windows.Interop.WindowInteropHelper(win).EnsureHandle();
            Native.SetWindowPos(h, IntPtr.Zero, primary.WorkArea.Left + 200, primary.WorkArea.Top + 150, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            win.Show();
            Pump(300);
            try
            {
                var want = Placement.Resolve("left-third", primary.WorkArea)!.Value;
                bool changed = Placement.Apply(h, "left-third", primary);
                Pump(150);
                var frame = Placement.FrameOf(h);
                Check(changed && frame is { } f && Near(f, want), $"left-third: the visible frame is {frame} (want {want})");
                Check(!Placement.Apply(h, "left-third", primary), "a window already in place is left alone");

                // The rule engine places a window another program opens (it passes over Deskwise's own).
                using var vd = new VirtualDesktopService();
                var config = new RuleConfig { ApplyOnStartup = false };
                config.Rules.Add(new Rule { Name = "test place", Match = new WindowMatch { Title = "^DW-TEST-PLACED$" }, Position = "top-right" });
                var log = new List<string>();
                using (var engine = new RuleEngine(vd, config))
                {
                    engine.Log += log.Add;
                    engine.Start();
                    using var helper = System.Diagnostics.Process.Start(Environment.ProcessPath!, "--open-test-window DW-TEST-PLACED");
                    try
                    {
                        WindowInfo? other = null;
                        for (int i = 0; i < 60 && other is null; i++) { Pump(100); other = WindowEnumerator.GetAppWindows().FirstOrDefault(x => x.Title == "DW-TEST-PLACED"); }
                        Pump(700);
                        var topRight = Placement.Resolve("top-right", primary.WorkArea)!.Value;
                        var got = other is null ? null : Placement.FrameOf(other.Handle);
                        Check(got is { } f2 && Near(f2, topRight) && log.Any(l => l.StartsWith("Placed")), $"a rule with \"position\": \"top-right\" placed a new window at {got} (want {topRight})");
                        Check(other is not null && config.Resolve(other).PositionRule is not null, "the rule resolves as the window's position rule");
                        if (other is not null) CheckRuleChanges(engine, other.Handle);
                    }
                    finally { try { helper.Kill(); } catch (Exception) { } }
                }

                // Putting windows back.
                LayoutKeeper.Settle = TimeSpan.FromMilliseconds(250);
                var keeper = new LayoutKeeper { Enabled = true, IncludeOwn = true };
                var restored = new List<string>();
                keeper.Log += restored.Add;
                Placement.Apply(h, "center", primary);
                Pump(150);
                Native.GetWindowRect(h, out var home);
                keeper.Tick(); // remembers
                Native.SetWindowPos(h, IntPtr.Zero, home.Left + 300, home.Top + 120, 500, 333, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                keeper.DisplayChanged();
                keeper.Tick();
                Native.GetWindowRect(h, out var moved);
                Check(!Near(moved, home), "right after a display change nothing is put back yet (displays return one at a time)");
                Pump(400);
                keeper.Tick();
                Native.GetWindowRect(h, out var back);
                Check(Near(back, home, 0) && restored.Count == 1, $"once things settle the window is put back: {back} (was {home}); log: {string.Join(" | ", restored)}");

                Native.ShowWindow(h, Native.SW_SHOWMAXIMIZED);
                Pump(200);
                keeper.Tick();
                Native.ShowWindow(h, Native.SW_RESTORE);
                Native.SetWindowPos(h, IntPtr.Zero, home.Left + 50, home.Top + 50, 400, 300, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                Pump(150);
                keeper.DisplayChanged();
                Pump(400);
                keeper.Tick();
                Pump(150);
                Check(Native.IsZoomed(h), "a window that was maximized is maximized again");
                keeper.Tick();
                Native.ShowWindow(h, 6 /* SW_MINIMIZE */);
                Pump(200);
                keeper.DisplayChanged();
                Pump(400);
                keeper.Tick();
                Check(Native.IsIconic(h), "a window minimized since then stays minimized");
                keeper.Enabled = false;
                keeper.Tick();
                Check(keeper.Restore(LayoutKeeper.KeyFor(Monitors.GetAll())) == 0, "switched off, it forgets what it remembered");
                var mons = Monitors.GetAll();
                Check(LayoutKeeper.KeyFor(mons) == LayoutKeeper.KeyFor(mons.AsEnumerable().Reverse()) && LayoutKeeper.KeyFor(mons) != LayoutKeeper.KeyFor(mons.Take(1)) || mons.Count == 1,
                    "an arrangement is named by its monitors, in any order");
            }
            finally { win.Close(); }

            // ---- Desktop shortcuts: the keys only ----
            Check(Hotkey.ParseModifiers("Ctrl+Win") is { Ctrl: true, Win: true, Alt: false, Shift: false }, "Ctrl+Win is read as modifiers");
            bool refused = false;
            try { Hotkey.ParseModifiers("Shift"); } catch (FormatException) { refused = true; }
            Check(refused, "Shift alone is refused (the number keys must keep typing)");
            var keys = new List<string>();
            using (var hook = new KeyboardHook(System.Windows.Threading.Dispatcher.CurrentDispatcher))
            {
                hook.DesktopSwitchKeys = Hotkey.ParseModifiers("Ctrl+Alt");
                hook.DesktopMoveKeys = Hotkey.ParseModifiers("Ctrl+Alt+Shift");
                hook.DesktopNumber += (n, move) => keys.Add($"{(move ? "send" : "go")}{n}");
                hook.Start();
                const byte CTRL = 0xA2, ALT = 0xA4, SHIFT = 0xA0;
                void Key(byte vk, bool up) => keybd_event(vk, 0, up ? 2u : 0u, UIntPtr.Zero);
                Key(CTRL, false); Key(ALT, false);
                Key(0x32, false); Key(0x32, true);
                Key(SHIFT, false); Key(0x34, false); Key(0x34, true); Key(SHIFT, true);
                Key(ALT, true); Key(CTRL, true);
                Pump(250);
            }
            Check(string.Join(" ", keys) == "go2 send4", $"Ctrl+Alt+2 then Ctrl+Alt+Shift+4: {string.Join(" ", keys)}");

            // ---- Link rules ----
            static Uri U(string s) => new(s);
            Check(new LinkRule { Match = "github.com" }.IsMatch(U("https://gist.github.com/x")) && new LinkRule { Match = "github.com" }.IsMatch(U("https://www.github.com/"))
                  && !new LinkRule { Match = "github.com" }.IsMatch(U("https://notgithub.com/")) && !new LinkRule { Match = "github.com" }.IsMatch(U("https://example.com/github.com")),
                "github.com fits the site and its subdomains, nothing else");
            Check(new LinkRule { Match = "google.com/maps" }.IsMatch(U("https://www.google.com/maps/place/x")) && !new LinkRule { Match = "google.com/maps" }.IsMatch(U("https://google.com/search?q=maps")),
                "google.com/maps fits by the start of the address");
            Check(new LinkRule { Match = "https://*.atlassian.net" }.IsMatch(U("https://team.atlassian.net/browse/A-1")) && !new LinkRule { Match = "" }.IsMatch(U("https://a.b/")),
                "* stands for anything; an empty rule fits nothing");
            var cfg = new RuleConfig { LinkRules = [new LinkRule { Match = "github.com", Profile = "Profile 1", Monitor = "2" }, new LinkRule { Match = "*", Browser = "msedge" }] };
            Check(LinkOpener.RuleFor(cfg, U("https://github.com/a"))?.Profile == "Profile 1" && LinkOpener.RuleFor(cfg, U("https://example.com/"))?.Browser == "msedge", "the first rule that fits wins");
            IntPtr m1 = 1;
            var windows = new[] { new BrowserWindow(7, "x - Google Chrome", "chrome", m1, false, false) };
            var plan = LinkOpener.Plan("https://github.com/a", "chrome", m1, windows, "Profile 1");
            Check(plan.Activate == 0 && string.Join(" ", plan.Arguments) == "--profile-directory=Profile 1 https://github.com/a" && plan.PlaceNewWindow,
                $"with a profile: no window brought forward, args [{string.Join(" ", plan.Arguments)}]");
            Check(LinkOpener.Plan("https://a.b/", "chrome", m1, windows).Activate == 7, "without a profile: the window on that monitor, as before");
            Check(LinkOpener.Plan("https://a.b/", "firefox", m1, windows, "Work").Arguments.Count == 2, "a profile is ignored for a browser that has none of that kind");
            var browsers = LinkOpener.InstalledBrowsers();
            lines.Add($"     browsers found: {browsers.Count} ({string.Join(", ", browsers.Select(b => Path.GetFileName(b.Path)))}); chrome resolves: {LinkOpener.ResolveBrowser("chrome") is not null}; profiles found for it: {LinkOpener.Profiles(LinkOpener.ResolveBrowser("chrome")).Count}");

            // ---- Monitor names ----
            {
                var all = Monitors.GetAll();
                var main = all.First(m => m.IsPrimary);
                Monitors.SetNames(new Dictionary<string, string> { [main.DeviceName] = "  Main  ", ["DISPLAY99"] = "Gone" });
                try
                {
                    all = Monitors.GetAll();
                    main = all.First(m => m.IsPrimary);
                    Check(main.Name == "Main" && main.Title == "Main" && main.Describe().StartsWith("Main (monitor 1): "), $"a named monitor shows its name: {main.Describe()}");
                    Check(Monitors.Resolve("main", all)?.Handle == main.Handle && Monitors.Resolve("Main", all)?.Handle == main.Handle, "a rule can name it, in any case");
                    Check(Monitors.Resolve("1", all)?.Handle == main.Handle && Monitors.Resolve(main.DeviceName, all)?.Handle == main.Handle, "its number and device name still work");
                    Check(Monitors.Resolve("Gone", all) is null, "the name of a monitor that isn't connected finds nothing");
                    Check(main.LogName == "monitor 1 (Main)", $"the activity log says {main.LogName}");
                    if (all.FirstOrDefault(m => !m.IsPrimary) is { } other)
                        Check(other.Name is null && other.Title == $"Monitor {other.Number}", "an unnamed monitor keeps its number");
                }
                finally { Monitors.SetNames(null); }
                Check(Monitors.GetAll().All(m => m.Name is null), "names cleared");
                var named = System.Text.Json.JsonSerializer.Deserialize<RuleConfig>("""{ "monitorNames": { "DISPLAY2": "Touch" } }""", ConfigStore.Options);
                Check(named?.MonitorNames?["DISPLAY2"] == "Touch", "monitorNames read from the config file");
            }

            // ---- Appearance ----
            {
                var T = typeof(Switcher.SwitcherTheme);
                var dark = Switcher.SwitcherTheme.Compute(null);
                Check(Switcher.SwitcherTheme.Hex(dark.Background) == "#202024" && Switcher.SwitcherTheme.Hex(dark.Accent) == "#5B9BFF" && !dark.Light && dark.SeeThrough == 1,
                    "no appearance set: the dark look, solid");
                var light = Switcher.SwitcherTheme.Compute(new SwitcherAppearance { Theme = "light" });
                Check(light.Light && light.Text.R < 80 && light.Background.R > 200, "light theme: light background, dark text");
                var custom = Switcher.SwitcherTheme.Compute(new SwitcherAppearance { Theme = "black", Accent = "teal", Cards = "3A7BD5", Opacity = 0.1, Corners = 40 });
                Check(Switcher.SwitcherTheme.Hex(custom.Accent) == "#008080" && Switcher.SwitcherTheme.Hex(custom.Card) == "#3A7BD5" && Switcher.SwitcherTheme.Hex(custom.Background) == "#000000"
                      && custom.SeeThrough == 0.3 && custom.Corners == 16, "names, bare hex, theme colours underneath; see-through and corners kept in range");
                Check(Switcher.SwitcherTheme.Parse("#abc") is not null && Switcher.SwitcherTheme.Parse("nope") is null && Switcher.SwitcherTheme.Parse("") is null, "colours that aren't are refused");
                var winAccent = Switcher.SwitcherTheme.WindowsAccent();
                Check(Switcher.SwitcherTheme.Compute(new SwitcherAppearance { Accent = "windows" }).Accent == (winAccent ?? dark.Accent),
                    $"\"windows\" accent is Windows' own ({(winAccent is { } wa ? Switcher.SwitcherTheme.Hex(wa) : "none set")})");
                var applied = Switcher.SwitcherTheme.Apply(new SwitcherAppearance { Opacity = 0.6, Blur = false });
                Check(((System.Windows.Media.SolidColorBrush)Switcher.SwitcherPanel.Bg).Color.A == 153 && ((System.Windows.Media.SolidColorBrush)Switcher.SwitcherPanel.CardBg).Color.A == 204,
                    "60% solid, clear: the background at 60%, cards at 80%");
                Switcher.SwitcherTheme.Apply(new SwitcherAppearance { Opacity = 0.6 });
                Check(((System.Windows.Media.SolidColorBrush)Switcher.SwitcherPanel.Bg).Color.A == 153 && ((System.Windows.Media.SolidColorBrush)Switcher.SwitcherPanel.CardBg).Color.A == 204,
                    "60% solid, blurred: the tint at 60% (over the blurred picture), cards at 80%");
                Check(Switcher.SwitcherTheme.Compute(null).BlurAmount == 30 && new SwitcherAppearance { BlurAmount = 500 }.SafeBlurAmount == 60
                      && new SwitcherAppearance { BlurAmount = 0 }.SafeBlurAmount == 2 && !new SwitcherAppearance { BlurAmount = 12 }.IsDefault
                      && Switcher.SwitcherTheme.Key(new SwitcherAppearance { Opacity = 0.5, BlurAmount = 12 }) != Switcher.SwitcherTheme.Key(new SwitcherAppearance { Opacity = 0.5 }),
                    "blur amount: 30 unless set, kept between 2 and 60, and a change rebuilds the switcher");
                {
                    // A sharp edge, white to black, blurred lightly and strongly: the strong blur spreads it further, and both keep the ends.
                    int Spread(double sigma)
                    {
                        int w = 200, h = 3;
                        var px = new byte[w * h * 4];
                        for (int y = 0; y < h; y++) for (int i = 0; i < w / 2; i++) { int o = (y * w + i) * 4; px[o] = px[o + 1] = px[o + 2] = 255; }
                        Switcher.Backdrop.Blur(px, w, h, sigma);
                        int grey = 0;
                        for (int i = 0; i < w; i++) { int v = px[(w + i) * 4 + 1]; if (v is > 12 and < 243) grey++; }
                        return px[(w + 0) * 4 + 1] == 255 && px[(w + w - 1) * 4 + 1] == 0 ? grey : -1;
                    }
                    int soft = Spread(2), strong = Spread(10);
                    Check(soft > 2 && strong > soft * 3, $"the blur spreads a sharp edge over {soft} pixels at 2, {strong} at 10");
                }
                Switcher.SwitcherTheme.Apply(null);
                Check(Switcher.SwitcherTheme.Key(null) == Switcher.SwitcherTheme.Key(new SwitcherAppearance()) && Switcher.SwitcherTheme.Key(null) != Switcher.SwitcherTheme.Key(new SwitcherAppearance { Opacity = 0.9 }),
                    "the switcher is rebuilt only when the look really changes");
                Check(new SwitcherAppearance().IsDefault && !new SwitcherAppearance { Blur = false }.IsDefault, "an untouched appearance counts as none");

                // On screen: a see-through window styled as the switcher's would be, over a green one.
                var work2 = primary.WorkArea;
                int x = work2.Left + 300, y = work2.Top + 200;
                Window Make(System.Windows.Media.Brush bg, bool top)
                {
                    var w = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false, Topmost = top, Background = bg };
                    var hw = new System.Windows.Interop.WindowInteropHelper(w).EnsureHandle();
                    Native.SetWindowPos(hw, IntPtr.Zero, x, y, 300, 200, Native.SWP_NOACTIVATE | Native.SWP_NOZORDER);
                    return w;
                }
                string Pixel()
                {
                    using var bmp = new System.Drawing.Bitmap(1, 1);
                    using (var g = System.Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen(x + 150, y + 100, 0, 0, new System.Drawing.Size(1, 1));
                    var c = bmp.GetPixel(0, 0);
                    return $"{c.R},{c.G},{c.B}";
                }
                var green = Make(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0, 200, 0)), true);
                green.Show();
                Pump(300);
                Check(Pixel() == "0,200,0", $"the green window shows: {Pixel()}");
                try
                {
                    // Blurred is the panel's own picture, not the window's style: --test-see-through checks it on the real switcher.
                    foreach (var (op, blur) in new[] { (1.0, false), (0.5, false) })
                    {
                        var pal = Switcher.SwitcherTheme.Apply(new SwitcherAppearance { Background = "#FF0000", Opacity = op, Blur = blur });
                        var test = Make(Switcher.SwitcherPanel.Bg, true);
                        Switcher.SwitcherTheme.StyleWindow(new System.Windows.Interop.WindowInteropHelper(test).Handle, pal);
                        test.Show();
                        Pump(500);
                        string px = Pixel();
                        var parts = px.Split(',').Select(int.Parse).ToArray();
                        bool pass = (op, blur) switch
                        {
                            (1.0, _) => parts[0] > 240 && parts[1] < 15,                       // solid red
                            (_, false) => parts[0] is > 110 and < 145 && parts[1] is > 85 and < 115, // red over green, half and half
                            _ => parts[0] > 90 && parts[1] > 40,                                // frosted: red and the green behind, blurred
                        };
                        Check(pass, $"{(op == 1 ? "solid" : $"{op:P0} solid{(blur ? ", blurred" : ", clear")}")}: red over green shows {px}");
                        test.Close();
                        Pump(150);
                    }
                }
                finally { green.Close(); Switcher.SwitcherTheme.Apply(null); }
            }

            // ---- The config file ----
            var full = new RuleConfig
            {
                RestoreLayout = true, LinkRules = cfg.LinkRules,
                DesktopKeys = new DesktopKeys { Switch = "Ctrl+Win", Move = "Ctrl+Win+Shift", MoveFollows = true },
            };
            full.Rules.Add(new Rule { Match = new WindowMatch { Process = "x" }, Position = "left" });
            string json = JsonSerializer.Serialize(full, ConfigStore.Options);
            var again = JsonSerializer.Deserialize<RuleConfig>(json, ConfigStore.Options)!;
            Check(JsonSerializer.Serialize(again, ConfigStore.Options) == json && again.DesktopKeys?.Move == "Ctrl+Win+Shift" && again.Rules[0].Position == "left" && again.LinkRules?.Count == 2 && again.RestoreLayout,
                "the new settings survive a save and load");
            // The quick view's settings, and the one it had before they were together.
            var old = JsonSerializer.Deserialize<SwitcherConfig>("""{ "altTab": "quick", "quickActiveMonitor": true }""", ConfigStore.Options)!;
            old.Normalize();
            string newer = JsonSerializer.Serialize(old, ConfigStore.Options);
            Check(old.QuickView.ActiveMonitor && !newer.Contains("quickActiveMonitor") && newer.Contains("activeMonitor"), "quickActiveMonitor from an older config moves into the quick view's settings");
            var odd = JsonSerializer.Deserialize<SwitcherConfig>("""{ "quick": { "width": 500, "size": 0, "show": -2, "style": "Text", "exclude": [ { "process": "Discord.exe" } ] } }""", ConfigStore.Options)!.QuickView;
            Check(odd is { SafeWidth: 100, SafeSize: 0.4, Limit: 0, SafeStyle: "text" }, "its numbers are kept in range");
            var untouched = new SwitcherConfig { Quick = new() };
            untouched.Normalize();
            Check(untouched.Quick is null, "with everything as usual it is left out of the file");
            string plain = JsonSerializer.Serialize(new RuleConfig(), ConfigStore.Options);
            Check(!plain.Contains("desktopKeys") && !plain.Contains("linkRules") && !plain.Contains("restoreLayout") && !plain.Contains("position"), "and are left out of the file when unused");
        }
        catch (Exception ex) { ok = false; lines.Add("FAIL " + ex); }
        lines.Add(ok ? "EXTRAS OK" : "EXTRAS FAILED");
        File.WriteAllLines(outPath, lines);
    }
}
