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

    [StructLayout(LayoutKind.Sequential)] struct AccentPolicy { public int State, Flags; public uint Gradient; public int Animation; }
    [StructLayout(LayoutKind.Sequential)] struct CompositionData { public int Attribute; public IntPtr Data; public int Size; }
    [DllImport("user32.dll")] static extern IntPtr DefWindowProc(IntPtr hwnd, int msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll")] static extern bool SetWindowCompositionAttribute(IntPtr hwnd, ref CompositionData data);

    internal static void Accent(IntPtr hwnd, int state, uint gradient)
    {
        var policy = new AccentPolicy { State = state, Flags = 2, Gradient = gradient };
        var size = Marshal.SizeOf<AccentPolicy>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, ptr, false);
            var data = new CompositionData { Attribute = 19 /* WCA_ACCENT_POLICY */, Data = ptr, Size = size };
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    /// <summary>
    /// Shows a see-through red test window, without focus, over green and black stripes in each way of blurring,
    /// and reads two neighbouring stripes: blurred, they read alike and greenish; a flat fallback reads grey.
    /// </summary>
    public static void Run(string outPath)
    {
        var lines = new List<string>();
        var work = Monitors.GetAll().First(m => m.IsPrimary).WorkArea;
        int x = work.Left + 300, y = work.Top + 200, w = 360, h = 240;
        Window Make(Brush bg, bool top)
        {
            var win = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false, Topmost = top, Background = bg };
            var hw = new WindowInteropHelper(win).EnsureHandle();
            Native.SetWindowPos(hw, IntPtr.Zero, x, y, w, h, Native.SWP_NOACTIVATE | Native.SWP_NOZORDER);
            return win;
        }
        // Stripes 12 device pixels wide (the brush works in DIPs: divide by the scale).
        var stripes = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(24, 0), MappingMode = BrushMappingMode.Absolute, SpreadMethod = GradientSpreadMethod.Repeat };
        stripes.GradientStops.Add(new GradientStop(Color.FromRgb(0, 220, 0), 0)); stripes.GradientStops.Add(new GradientStop(Color.FromRgb(0, 220, 0), 0.5));
        stripes.GradientStops.Add(new GradientStop(Colors.Black, 0.5)); stripes.GradientStops.Add(new GradientStop(Colors.Black, 1));
        var back = Make(stripes, true);
        back.Show();
        Pump(300);
        double scale = VisualTreeHelper.GetDpi(back).DpiScaleX;
        int px = (int)Math.Round(12 * scale); // one stripe, in screen pixels
        int sx = x + w / 2 - (x + w / 2 - x) % (2 * px) + px / 2, sy = y + h / 2;
        lines.Add($"behind, two stripes: {Pixel(sx, sy)} | {Pixel(sx + px, sy)}");
        try
        {
            foreach (var mode in new[] { "backdrop-acrylic", "backdrop-acrylic-ncactive", "accent-acrylic-tint", "accent-acrylic-tint-no-extend", "accent-blur-tint-no-extend", "clear" })
            {
                bool tint = mode.Contains("tint");
                var test = Make(tint ? Brushes.Transparent : new SolidColorBrush(Color.FromArgb(128, 255, 0, 0)), true);
                var hw = new WindowInteropHelper(test).Handle;
                if (mode.EndsWith("ncactive"))
                    HwndSource.FromHwnd(hw).AddHook((IntPtr h2, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
                    {
                        if (msg != 0x0086 /* WM_NCACTIVATE */) return IntPtr.Zero;
                        handled = true;
                        return DefWindowProc(h2, msg, (IntPtr)1, lp); // always draw as the active window
                    });
                HwndSource.FromHwnd(hw).CompositionTarget.BackgroundColor = Colors.Transparent;
                if (!mode.EndsWith("no-extend"))
                {
                    var m = new MARGINS { l = -1, r = -1, t = -1, b = -1 };
                    DwmExtendFrameIntoClientArea(hw, ref m);
                }
                int dark = 1;
                DwmSetWindowAttribute(hw, 20, ref dark, 4);
                int type = mode.StartsWith("backdrop-acrylic") ? 3 : 1;
                DwmSetWindowAttribute(hw, 38, ref type, 4);
                if (mode.StartsWith("accent-blur")) Accent(hw, 3, 0x800000FF);
                if (mode.StartsWith("accent-acrylic")) Accent(hw, 4, 0x800000FF); // ABGR: red at half
                test.Show();
                if (mode.EndsWith("ncactive")) SendMessage(hw, 0x0086, (IntPtr)1, IntPtr.Zero);
                Pump(700);
                lines.Add($"{mode,-28} {Pixel(sx, sy)} | {Pixel(sx + px, sy)}");
                test.Close();
                Pump(200);
            }
        }
        finally { back.Close(); }
        File.WriteAllLines(outPath, lines);
    }
}
