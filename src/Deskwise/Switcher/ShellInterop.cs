using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Deskwise.Core.Interop;

namespace Deskwise.Switcher;

/// <summary>Live window previews drawn by DWM into one of our windows.</summary>
public sealed class Thumbnail : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct DWM_THUMBNAIL_PROPERTIES
    {
        public uint dwFlags;
        public RECT rcDestination, rcSource;
        public byte opacity;
        [MarshalAs(UnmanagedType.Bool)] public bool fVisible;
        [MarshalAs(UnmanagedType.Bool)] public bool fSourceClientAreaOnly;
    }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }

    [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);
    [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(IntPtr thumb);
    [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref DWM_THUMBNAIL_PROPERTIES p);
    [DllImport("dwmapi.dll")] static extern int DwmQueryThumbnailSourceSize(IntPtr thumb, out SIZE size);

    IntPtr _handle;

    Thumbnail(IntPtr handle) => _handle = handle;

    public static Thumbnail? Create(IntPtr destination, IntPtr source) =>
        DwmRegisterThumbnail(destination, source, out var h) == 0 ? new Thumbnail(h) : null;

    /// <summary>
    /// Fits the preview inside <paramref name="box"/> (physical pixels, relative to the destination window).
    /// Returns where it went, or null if it isn't showing.
    /// </summary>
    public Rect? Place(Rect box, bool visible)
    {
        if (_handle == IntPtr.Zero) return null;
        Rect? placed = null;
        var props = new DWM_THUMBNAIL_PROPERTIES { dwFlags = 0x1 | 0x8 | 0x10, fVisible = visible, fSourceClientAreaOnly = false };
        if (visible && DwmQueryThumbnailSourceSize(_handle, out var src) == 0 && src.cx > 0 && src.cy > 0)
        {
            double scale = Math.Min(box.Width / src.cx, box.Height / src.cy);
            double w = src.cx * scale, h = src.cy * scale;
            double x = box.X + (box.Width - w) / 2, y = box.Y + (box.Height - h) / 2;
            props.rcDestination = new RECT((int)x, (int)y, (int)(x + w), (int)(y + h));
            placed = new Rect((int)x, (int)y, (int)(x + w) - (int)x, (int)(y + h) - (int)y);
        }
        else props.fVisible = false;
        DwmUpdateThumbnailProperties(_handle, ref props);
        return placed;
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero) DwmUnregisterThumbnail(_handle);
        _handle = IntPtr.Zero;
    }
}

public static class ShellInterop
{
    const uint WM_GETICON = 0x7F, WM_CLOSE = 0x10, SMTO_ABORTIFHUNG = 2;
    const int GCLP_HICON = -14, GCLP_HICONSM = -34;

    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, IntPtr pid);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    static readonly Dictionary<string, ImageSource?> ExeIcons = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? GetIcon(IntPtr hwnd, string? exePath)
    {
        IntPtr h = IntPtr.Zero;
        foreach (var which in new[] { 1 /* ICON_BIG */, 2 /* ICON_SMALL2 */, 0 /* ICON_SMALL */ })
        {
            Native.SendMessageTimeout(hwnd, WM_GETICON, new IntPtr(which), IntPtr.Zero, SMTO_ABORTIFHUNG, 50, out h);
            if (h != IntPtr.Zero) break;
        }
        if (h == IntPtr.Zero) h = Native.GetClassLongPtr(hwnd, GCLP_HICON);
        if (h == IntPtr.Zero) h = Native.GetClassLongPtr(hwnd, GCLP_HICONSM);
        if (h != IntPtr.Zero)
        {
            try { return Freeze(Imaging.CreateBitmapSourceFromHIcon(h, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions())); }
            catch { /* fall through to the exe icon */ }
        }
        if (exePath is null) return null;
        if (ExeIcons.TryGetValue(exePath, out var cached)) return cached;
        ImageSource? img = null;
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
            if (icon is not null)
                img = Freeze(Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()));
        }
        catch { /* no icon */ }
        return ExeIcons[exePath] = img;
    }

    static ImageSource Freeze(BitmapSource b) { b.Freeze(); return b; }

    // ---------- Big icons ----------

    static readonly Dictionary<string, ImageSource?> BigIcons = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A sharp, large icon for a window's app (<paramref name="px"/> pixels or bigger): the shell's icon for its app ID
    /// (so a web app or Store app gets its own, not its host's), else its program's, else the window's own icon.
    /// </summary>
    public static ImageSource? GetBigIcon(IntPtr hwnd, string? exePath, IEnumerable<string?> appIds, int px)
    {
        foreach (var id in appIds)
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            // An app ID is either a Start menu app ("Chrome", "Microsoft.Photos_…!App") or, for some apps, an exe path.
            var path = id.Contains('\\') ? id : @"shell:AppsFolder\" + id;
            if (ShellImage(path, px) is { } img) return img;
        }
        if (exePath is not null && ShellImage(exePath, px) is { } exe) return exe;
        return GetIcon(hwnd, exePath);
    }

    static ImageSource? ShellImage(string parsingName, int px)
    {
        string key = parsingName + "|" + px;
        if (BigIcons.TryGetValue(key, out var cached)) return cached;
        ImageSource? img = null;
        try
        {
            SHCreateItemFromParsingName(parsingName, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out var factory);
            try
            {
                if (factory.GetImage(new SIZE { cx = px, cy = px }, SIIGBF_ICONONLY | SIIGBF_BIGGERSIZEOK, out var hbm) == 0 && hbm != IntPtr.Zero)
                {
                    try { img = FromHBitmap(hbm); }
                    finally { DeleteObject(hbm); }
                }
            }
            finally { Marshal.ReleaseComObject(factory); }
        }
        catch (Exception) { /* not a shell item: try the next source */ }
        return BigIcons[key] = img;
    }

    /// <summary>A 32-bit shell bitmap, keeping its (premultiplied) transparency, which WPF's own conversion drops.</summary>
    static BitmapSource? FromHBitmap(IntPtr hbm)
    {
        if (GetObject(hbm, Marshal.SizeOf<BITMAP>(), out var bm) == 0 || bm.bmWidth <= 0) return null;
        int w = bm.bmWidth, h = Math.Abs(bm.bmHeight);
        var bmi = new BITMAPINFOHEADER { biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        var pixels = new byte[w * h * 4];
        var dc = GetDC(IntPtr.Zero);
        try { if (GetDIBits(dc, hbm, 0, (uint)h, pixels, ref bmi, 0) == 0) return null; }
        finally { ReleaseDC(IntPtr.Zero, dc); }
        bool anyAlpha = false;
        for (int i = 3; i < pixels.Length && !anyAlpha; i += 4) anyAlpha = pixels[i] != 0;
        if (!anyAlpha) for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255; // an icon without transparency
        var b = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, w * 4);
        b.Freeze();
        return b;
    }

    const int SIIGBF_BIGGERSIZEOK = 0x1, SIIGBF_ICONONLY = 0x4;
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public ushort bmPlanes, bmBitsPixel; public IntPtr bmBits; }
    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory { [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr hbitmap); }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, IntPtr bindCtx, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IShellItemImageFactory item);
    [DllImport("gdi32.dll")] static extern int GetObject(IntPtr h, int size, out BITMAP bm);
    [DllImport("gdi32.dll")] static extern int GetDIBits(IntPtr dc, IntPtr hbm, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER bmi, uint usage);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

    public static void CloseWindow(IntPtr hwnd) => PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);

    /// <summary>Brings a window to the front even when Windows' foreground lock would refuse.</summary>
    public static void ForceForeground(IntPtr hwnd)
    {
        if (Native.IsIconic(hwnd)) Native.ShowWindow(hwnd, Native.SW_RESTORE);
        if (Native.SetForegroundWindow(hwnd) && Native.GetForegroundWindow() == hwnd) return;
        uint fg = GetWindowThreadProcessId(Native.GetForegroundWindow(), IntPtr.Zero);
        uint me = GetCurrentThreadId();
        if (fg != 0 && fg != me) AttachThreadInput(me, fg, true);
        Native.BringWindowToTop(hwnd);
        Native.SetForegroundWindow(hwnd);
        if (fg != 0 && fg != me) AttachThreadInput(me, fg, false);
    }

    /// <summary>Dark title-less chrome with Windows 11 rounded corners.</summary>
    /// <summary>Hides a window from the screen while it stays shown, laid out and drawn (or shows it again).</summary>
    public static void Cloak(IntPtr hwnd, bool on)
    {
        int value = on ? 1 : 0;
        DwmSetWindowAttribute(hwnd, 13 /* DWMWA_CLOAK */, ref value, sizeof(int));
    }

    public static void StyleWindow(IntPtr hwnd)
    {
        int dark = 1, round = 2;
        DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));
        DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, sizeof(int));
    }
}
