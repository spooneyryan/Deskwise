using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Deskwise.Core.Interop;

namespace Deskwise.Switcher;

/// <summary>
/// The switcher's frosted glass. Windows' own blur (acrylic) has one fixed strength, so the switcher draws its own:
/// a picture of the screen taken just before it appears (while it is still hidden), shrunk and blurred by the chosen
/// amount. The picture is still: what moves behind the switcher stays as it was when it opened.
/// </summary>
static class Backdrop
{
    /// <summary>A blurred picture of <see cref="Area"/> (the screen, in physical pixels), at a smaller size.</summary>
    public sealed record Shot(BitmapSource Image, RECT Area);

    /// <summary>The blur strengths offered: like CSS's blur(), how far the blur reaches, in pixels at 100% scale.</summary>
    public const double Least = 2, Most = 60, Usual = 30;

    /// <summary>Takes and blurs the picture of <paramref name="area"/>; <paramref name="radius"/> is in physical pixels. Null if the screen can't be read.</summary>
    public static Shot? Take(RECT area, double radius)
    {
        int w = area.Width, h = area.Height;
        if (w <= 0 || h <= 0) return null;
        int step = Step(w, h, radius);
        int sw = Math.Max(1, w / step), sh = Math.Max(1, h / step);
        var pixels = Grab(area, sw, sh);
        if (pixels is null) return null;
        Blur(pixels, sw, sh, radius * sw / w);
        var image = BitmapSource.Create(sw, sh, 96, 96, PixelFormats.Bgr32, null, pixels, sw * 4);
        image.Freeze();
        return new Shot(image, area);
    }

    /// <summary>
    /// How many screen pixels go into each of the picture's: more for a stronger blur, which loses nothing that the
    /// blur would have kept, and enough that the picture stays small (about a million pixels) and quick to blur.
    /// </summary>
    static int Step(int w, int h, double radius)
    {
        int step = Math.Clamp((int)(radius / 2.5), 1, 8);
        while ((double)(w / step) * (h / step) > 1_000_000) step++;
        return step;
    }

    /// <summary>The screen's pixels in <paramref name="area"/>, averaged down to <paramref name="sw"/>×<paramref name="sh"/>, as BGRX.</summary>
    static byte[]? Grab(RECT area, int sw, int sh)
    {
        IntPtr screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return null;
        IntPtr mem = CreateCompatibleDC(screen), dib = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            var info = new BITMAPINFOHEADER { biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = sw, biHeight = -sh, biPlanes = 1, biBitCount = 32 };
            dib = CreateDIBSection(mem, ref info, 0, out var bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) return null;
            old = SelectObject(mem, dib);
            SetStretchBltMode(mem, HALFTONE); // averages the pixels it drops, so nothing flickers or aliases
            SetBrushOrgEx(mem, 0, 0, IntPtr.Zero);
            if (!StretchBlt(mem, 0, 0, sw, sh, screen, area.Left, area.Top, area.Width, area.Height, SRCCOPY)) return null;
            var pixels = new byte[sw * sh * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return pixels;
        }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(mem, old);
            if (dib != IntPtr.Zero) DeleteObject(dib);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    /// <summary>
    /// A Gaussian-like blur of BGRX <paramref name="pixels"/> in place: three box blurs each way, sized so together
    /// they spread like a Gaussian whose standard deviation is <paramref name="sigma"/> pixels.
    /// </summary>
    internal static void Blur(byte[] pixels, int w, int h, double sigma)
    {
        int r = (int)Math.Round((Math.Sqrt(4 * sigma * sigma + 1) - 1) / 2);
        if (r < 1) return;
        var temp = new byte[pixels.Length];
        for (int pass = 0; pass < 3; pass++)
        {
            Box(pixels, temp, w, h, r, horizontal: true);
            Box(temp, pixels, w, h, r, horizontal: false);
        }
    }

    /// <summary>One box blur, along rows or columns, of radius <paramref name="r"/>; the edge pixels repeat beyond the edge.</summary>
    static void Box(byte[] src, byte[] dst, int w, int h, int r, bool horizontal)
    {
        int lines = horizontal ? h : w, length = horizontal ? w : h;
        int along = horizontal ? 4 : w * 4, across = horizontal ? w * 4 : 4;
        int size = 2 * r + 1, half = size / 2, last = length - 1;
        Parallel.For(0, lines, line =>
        {
            int start = line * across;
            int b = 0, g = 0, rd = 0;
            for (int i = -r; i <= r; i++)
            {
                int o = start + Math.Clamp(i, 0, last) * along;
                b += src[o]; g += src[o + 1]; rd += src[o + 2];
            }
            for (int i = 0; i < length; i++)
            {
                int o = start + i * along;
                dst[o] = (byte)((b + half) / size); dst[o + 1] = (byte)((g + half) / size); dst[o + 2] = (byte)((rd + half) / size); dst[o + 3] = 255;
                int add = start + Math.Min(i + r + 1, last) * along, drop = start + Math.Max(i - r, 0) * along;
                b += src[add] - src[drop]; g += src[add + 1] - src[drop + 1]; rd += src[add + 2] - src[drop + 2];
            }
        });
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    const int HALFTONE = 4, SRCCOPY = 0x00CC0020;
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr old);
    [DllImport("gdi32.dll")] static extern bool StretchBlt(IntPtr dest, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, int rop);
}
