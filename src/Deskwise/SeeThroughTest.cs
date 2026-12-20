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
        report.Insert(0, (ok ? "SEE-THROUGH OK" : "SEE-THROUGH FAILED") + Environment.NewLine);
        File.WriteAllText(outPath, report.ToString());
        return ok;
    }
}
