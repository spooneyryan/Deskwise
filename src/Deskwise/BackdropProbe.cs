using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Deskwise.Core.Interop;
using Deskwise.Core.Windowing;
using Deskwise.Switcher;

namespace Deskwise;

/// <summary>
/// `Deskwise --probe-backdrop out.txt`: shows a green window with a half see-through red one over it for a moment,
/// in several DWM setups, and reads the screen to see which let the green through and keep live previews.
/// </summary>
static class BackdropProbe
{
    [StructLayout(LayoutKind.Sequential)] struct MARGINS { public int l, r, t, b; }
    [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS m);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    static void Pump(int ms)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) => { t.Stop(); frame.Continue = false; };
        t.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    static string Pixel(int x, int y)
    {
        using var bmp = new System.Drawing.Bitmap(1, 1);
        using (var g = System.Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen(x, y, 0, 0, new System.Drawing.Size(1, 1));
        var c = bmp.GetPixel(0, 0);
        return $"{c.R},{c.G},{c.B}";
    }

    public static void Run(string outPath)
    {
        var lines = new List<string>();
        var work = Monitors.GetAll().First(m => m.IsPrimary).WorkArea;
        int x = work.Left + 300, y = work.Top + 200, w = 360, h = 240;
        Window Make(Color bg, bool top)
        {
            var win = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false, Topmost = top, Background = new SolidColorBrush(bg) };
            var hw = new WindowInteropHelper(win).EnsureHandle();
            Native.SetWindowPos(hw, IntPtr.Zero, x, y, w, h, Native.SWP_NOACTIVATE | Native.SWP_NOZORDER);
            return win;
        }
        var green = Make(Color.FromRgb(0, 200, 0), false);
        var blue = Make(Color.FromRgb(0, 0, 255), false);
        var bhw = new WindowInteropHelper(blue).Handle;
        Native.SetWindowPos(bhw, IntPtr.Zero, x + 1200, y, w, h, Native.SWP_NOACTIVATE | Native.SWP_NOZORDER);
        green.Show();
        blue.Show();
        try
        {
            foreach (var mode in new[] { "extended-none", "extended-none-round", "extended-none-after-solid", "extended-none" })
            {
                if (mode == "extended-none-after-solid")
                {
                    var solid = Make(Color.FromRgb(255, 0, 0), true);
                    solid.Show(); Pump(400); solid.Close(); Pump(150);
                }
                var test = Make(Color.FromArgb(128, 255, 0, 0), true);
                var hw = new WindowInteropHelper(test).Handle;
                if (mode.StartsWith("extended"))
                {
                    HwndSource.FromHwnd(hw).CompositionTarget.BackgroundColor = Colors.Transparent;
                    var m = new MARGINS { l = -1, r = -1, t = -1, b = -1 };
                    DwmExtendFrameIntoClientArea(hw, ref m);
                    int dark = 1;
                    DwmSetWindowAttribute(hw, 20, ref dark, 4);
                    if (mode == "extended-none-round") { int r = 2; DwmSetWindowAttribute(hw, 33, ref r, 4); }
                    int type = mode.StartsWith("extended-none") ? 1 : mode switch { "extended-acrylic" => 3, "extended-mica" => 2, _ => 0 };
                    if (type > 0) DwmSetWindowAttribute(hw, 38, ref type, 4);
                }
                test.Show();
                Pump(500);
                // A live preview of the blue window in the test window's left half.
                Thumbnail? thumb = Thumbnail.Create(hw, bhw);
                thumb?.Place(new Rect(10, 10, 100, 100), true);
                Pump(300);
                lines.Add($"{mode,-18} centre {Pixel(x + w * 3 / 4, y + h / 2)}   preview {Pixel(x + 60, y + 60)}");
                thumb?.Dispose();
                test.Close();
                Pump(150);
            }
            lines.Add($"behind (green)     {Pixel(x + w * 3 / 4, y + h / 2)}");
        }
        finally { green.Close(); blue.Close(); }
        File.WriteAllLines(outPath, lines);
    }
}
