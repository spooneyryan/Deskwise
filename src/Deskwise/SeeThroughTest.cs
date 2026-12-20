using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Deskwise.Core.Interop;
using Deskwise.Core.Rules;
using Deskwise.Core.Windowing;
using Deskwise.Switcher;

namespace Deskwise;

/// <summary>
/// --test-see-through: opens the real switcher, red and half solid, over a green window, and reads the screen
/// where only the switcher's background is. Green showing through means see-through works.
/// </summary>
static class SeeThroughTest
{
    public static bool Run(string configPath, string outPath)
    {
        var report = new StringBuilder();
        bool ok = true;
        using var vd = new VirtualDesktopService();
        var primary = Monitors.GetAll().First(m => m.IsPrimary);
        var work = primary.WorkArea;

        var green = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false, Topmost = true,
            Background = new SolidColorBrush(Color.FromRgb(0, 200, 0)),
        };
        var gh = new WindowInteropHelper(green).EnsureHandle();
        Native.SetWindowPos(gh, IntPtr.Zero, work.Left, work.Top, work.Width, work.Height, Native.SWP_NOACTIVATE | Native.SWP_NOZORDER);
        green.Show();
        DevTools.PumpFor(400);
        try
        {
            foreach (var (opacity, blur) in new[] { (1.0, false), (0.5, false), (0.5, true) })
            {
                var config = ConfigStore.Clone(ConfigStore.Load(configPath));
                config.Switcher.Monitors = "one";
                config.Switcher.Appearance = new SwitcherAppearance { Background = "#FF0000", Opacity = opacity, Blur = blur };
                var switcher = new WindowSwitcher(vd, new DevTools.TestHost(config, outPath + ".rules.json"));
                for (int round = 1; round <= 2; round++) // the second open reuses the windows
                {
                    switcher.Toggle(SwitcherView.Full, false);
                    DevTools.PumpFor(900);
                    var panel = switcher.Panels.First(p => p.IsVisible);
                    var hwnd = new WindowInteropHelper(panel).Handle;
                    Native.GetWindowRect(hwnd, out var r);
                    // Along the panel's bottom edge, a few pixels in: background only, under the last row of cards.
                    var samples = new List<System.Drawing.Color>();
                    using (var bmp = new System.Drawing.Bitmap(r.Width - 40, 1))
                    {
                        using (var g = System.Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen(r.Left + 20, r.Bottom - 6, 0, 0, bmp.Size);
                        for (int x = 0; x < bmp.Width; x += 25) samples.Add(bmp.GetPixel(x, 0));
                    }
                    var c = samples.GroupBy(s => (s.R / 8, s.G / 8, s.B / 8)).OrderByDescending(gr => gr.Count()).First().First();
                    string label = $"{(opacity >= 1 ? "solid" : $"{opacity:P0} solid")}{(opacity < 1 ? (blur ? ", blurred" : ", clear") : "")}, open {round}";
                    bool pass = opacity >= 1 ? c.R > 230 && c.G < 30
                              : blur ? c.G > 40      // something of the green behind, blurred
                              : c.R is > 105 and < 150 && c.G is > 80 and < 120;
                    ok &= pass;
                    report.AppendLine($"{(pass ? "ok  " : "FAIL")} {label}: background reads {c.R},{c.G},{c.B} (panel {r.Width}×{r.Height} at {r.Left},{r.Top})");
                    switcher.Hide();
                    DevTools.PumpFor(250);
                }
            }
        }
        finally { green.Close(); }

        // Blur amounts, over sharp green and black stripes: the light blur keeps the stripes, the strong one smooths them.
        var stripes = new System.Windows.Media.DrawingBrush(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(0, 200, 0)), null, new RectangleGeometry(new Rect(0, 0, 24, 48))))
        {
            TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 48, 48), ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, 48, 48), ViewboxUnits = BrushMappingMode.Absolute,
        };
        var striped = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false, Topmost = true,
            Background = Brushes.Black,
        };
        striped.Content = new System.Windows.Controls.Border { Background = stripes };
        var sh = new WindowInteropHelper(striped).EnsureHandle();
        Native.SetWindowPos(sh, IntPtr.Zero, work.Left, work.Top, work.Width, work.Height, Native.SWP_NOACTIVATE | Native.SWP_NOZORDER);
        striped.Show();
        DevTools.PumpFor(400);
        try
        {
            var spreads = new Dictionary<double, int>();
            var opens = new List<string>();
            foreach (var (amount, blur) in new[] { (4.0, true), (40.0, true), (30.0, false) })
            {
                var config = ConfigStore.Clone(ConfigStore.Load(configPath));
                config.Switcher.Monitors = "one";
                config.Switcher.Appearance = new SwitcherAppearance { Background = "#FF0000", Opacity = 0.5, Blur = blur, BlurAmount = amount };
                var switcher = new WindowSwitcher(vd, new DevTools.TestHost(config, outPath + ".rules.json"));
                var times = new List<long>();
                for (int round = 1; round <= 3; round++)
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    switcher.Toggle(SwitcherView.Full, false); // returns once the panel is built and placed, about to show
                    times.Add(clock.ElapsedMilliseconds);
                    DevTools.PumpFor(700);
                    if (round < 3) { switcher.Hide(); DevTools.PumpFor(250); }
                }
                opens.Add($"{(blur ? $"blur {amount}" : "clear")}: {string.Join(", ", times)} ms");
                var panel = switcher.Panels.First(p => p.IsVisible);
                Native.GetWindowRect(new WindowInteropHelper(panel).Handle, out var r);
                var greens = new List<int>();
                using (var bmp = new System.Drawing.Bitmap(r.Width - 40, 1))
                {
                    using (var g = System.Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen(r.Left + 20, r.Bottom - 6, 0, 0, bmp.Size);
                    for (int x = 0; x < bmp.Width; x++) greens.Add(bmp.GetPixel(x, 0).G);
                }
                if (blur) spreads[amount] = greens.Max() - greens.Min();
                if (blur && amount < 10)
                {
                    // Lined up: just below the panel the real stripes show; inside, the blurred ones should be green where they are.
                    var below = new List<int>();
                    using (var bmp = new System.Drawing.Bitmap(r.Width - 40, 1))
                    {
                        using (var g = System.Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen(r.Left + 20, r.Bottom + 40, 0, 0, bmp.Size); // clear of its shadow
                        for (int x = 0; x < bmp.Width; x++) below.Add(bmp.GetPixel(x, 0).G);
                    }
                    var onGreen = greens.Where((_, i) => below[i] > 100).DefaultIfEmpty().Average();
                    var onBlack = greens.Where((_, i) => below[i] < 50).DefaultIfEmpty().Average();
                    bool lined = onGreen > onBlack + 40;
                    ok &= lined;
                    report.AppendLine($"{(lined ? "ok  " : "FAIL")} the blurred picture lines up with what's behind: {onGreen:0} green over the green stripes, {onBlack:0} over the black");
                }
                var shot = panel.BackdropShot;
                report.AppendLine($"     {(blur ? $"blur {amount}" : "clear")}: green along the bottom ranges {greens.Min()} to {greens.Max()}; picture {(shot is null ? "none" : $"{shot.Image.PixelWidth}×{shot.Image.PixelHeight}")}");
                switcher.Hide();
                DevTools.PumpFor(250);
            }
            report.AppendLine($"     opening (three times each, the first builds the windows): {string.Join("; ", opens)}");
            foreach (var amount in new[] { 4.0, 30.0, 60.0 })
            {
                var times = new List<long>();
                for (int i = 0; i < 5; i++)
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    var m = primary.Bounds; int mid = (m.Left + m.Right) / 2, margin = (int)(amount * 2);
                    Backdrop.Take(new RECT(mid - 780 - margin, m.Top, mid + 780 + margin, m.Bottom), amount); // the band a full-size panel needs
                    times.Add(clock.ElapsedMilliseconds);
                }
                report.AppendLine($"     taking the blurred picture for a panel on monitor 1 at blur {amount}: {string.Join(", ", times)} ms");
            }
            bool pass = spreads[4] > 40 && spreads[40] < 25 && spreads[40] * 3 < spreads[4];
            ok &= pass;
            report.AppendLine($"{(pass ? "ok  " : "FAIL")} the light blur keeps the stripes (range {spreads[4]}), the strong one smooths them (range {spreads[40]})");
        }
        finally { striped.Close(); }
        report.Insert(0, (ok ? "SEE-THROUGH OK" : "SEE-THROUGH FAILED") + Environment.NewLine);
        File.WriteAllText(outPath, report.ToString());
        return ok;
    }
}
