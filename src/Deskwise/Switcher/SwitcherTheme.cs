using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using Deskwise.Core.Rules;
using Microsoft.Win32;

namespace Deskwise.Switcher;

/// <summary>Every colour the switcher uses, worked out from a few chosen ones.</summary>
public sealed record SwitcherPalette(
    Color Background, Color Card, Color CardHover, Color Preview, Color Accent, Color Dim, Color Text,
    Color ChipCurrent, Color Rule, Color KeyTarget, bool Light, double SeeThrough, bool Blur, double Corners);

/// <summary>Turns the config's "appearance" into the switcher's colours, corners and see-through window.</summary>
public static class SwitcherTheme
{
    public static readonly (string Value, string Label)[] Themes =
        [("dark", "Dark"), ("light", "Light"), ("black", "Black"), ("auto", "Follow Windows (light or dark)")];
    public static readonly (string Label, double Radius)[] CornerChoices =
        [("Square", 0), ("Slightly rounded", 4), ("Rounded", 8), ("Very rounded", 14)];

    static (string Bg, string Card, string Text, string Accent) Base(string theme) => theme switch
    {
        "light" => ("#F3F3F5", "#FFFFFF", "#1B1B1F", "#2F6FDF"),
        "black" => ("#000000", "#18181C", "#F2F2F5", "#5B9BFF"),
        _ => ("#202024", "#2C2C32", "#F2F2F5", "#5B9BFF"),
    };

    /// <summary>"dark", "light" or "black"; "auto" becomes Windows' own app mode.</summary>
    public static string ThemeOf(SwitcherAppearance? a)
    {
        string t = (a?.Theme ?? "dark").Trim().ToLowerInvariant();
        if (t == "auto") return WindowsUsesLight() ? "light" : "dark";
        return t is "light" or "black" ? t : "dark";
    }

    static bool WindowsUsesLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v != 0;
        }
        catch (Exception) { return false; }
    }

    /// <summary>The accent colour Windows uses for menus and buttons, if it says.</summary>
    public static Color? WindowsAccent()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
            if (key?.GetValue("AccentColorMenu") is int abgr)
                return Color.FromRgb((byte)(abgr & 0xFF), (byte)((abgr >> 8) & 0xFF), (byte)((abgr >> 16) & 0xFF));
        }
        catch (Exception) { }
        return null;
    }

    /// <summary>A colour from "#RRGGBB", "#RGB" or a name such as "teal"; null if it isn't one.</summary>
    public static Color? Parse(string? text)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (text[0] != '#' && text.All(Uri.IsHexDigit) && text.Length is 3 or 6) text = "#" + text;
        try { return ColorConverter.ConvertFromString(text) is Color c ? Color.FromRgb(c.R, c.G, c.B) : null; }
        catch (FormatException) { return null; }
    }

    public static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    static double Luminance(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255;

    public static SwitcherPalette Compute(SwitcherAppearance? a)
    {
        var (bg0, card0, text0, accent0) = Base(ThemeOf(a));
        var bg = Parse(a?.Background) ?? Parse(bg0)!.Value;
        var card = Parse(a?.Cards) ?? Parse(card0)!.Value;
        var text = Parse(a?.Text) ?? Parse(text0)!.Value;
        var accent = (a?.Accent?.Trim().Equals("windows", StringComparison.OrdinalIgnoreCase) == true ? WindowsAccent() : Parse(a?.Accent)) ?? Parse(accent0)!.Value;
        bool light = Luminance(bg) > 0.5;
        return new SwitcherPalette(
            Background: bg, Card: card, CardHover: Mix(card, text, light ? 0.05 : 0.07),
            Preview: Mix(bg, Colors.Black, light ? 0.07 : 0.3), Accent: accent, Dim: Mix(text, bg, 0.4), Text: text,
            ChipCurrent: Mix(accent, bg, light ? 0.6 : 0.45), Rule: Mix(card, text, light ? 0.15 : 0.08), KeyTarget: Mix(accent, bg, light ? 0.65 : 0.55),
            Light: light, SeeThrough: a?.SafeOpacity ?? 1, Blur: a?.Blur ?? true, Corners: a?.SafeCorners ?? 8);
    }

    static Brush Solid(Color c, double alpha = 1)
    {
        var b = new SolidColorBrush(Color.FromArgb((byte)Math.Round(255 * alpha), c.R, c.G, c.B));
        b.Freeze();
        return b;
    }

    /// <summary>Sets the switcher's brushes. Windows built afterwards use them; <see cref="Key"/> says when to rebuild.</summary>
    public static SwitcherPalette Apply(SwitcherAppearance? a)
    {
        var p = Compute(a);
        double cards = p.SeeThrough + (1 - p.SeeThrough) * 0.5; // cards stay more solid than the window, to stay readable
        // Blurred, Windows draws the background (tinted acrylic, see StyleWindow), so the window's own stays clear.
        SwitcherPanel.Bg = Frosted(p) ? Solid(p.Background, 0) : Solid(p.Background, p.SeeThrough);
        SwitcherPanel.CardBg = SwitcherPanel.ChipBg = Solid(p.Card, cards);
        SwitcherPanel.CardHover = Solid(p.CardHover, cards);
        SwitcherPanel.PreviewBg = Solid(p.Preview, cards);
        SwitcherPanel.Accent = Solid(p.Accent);
        SwitcherPanel.Dim = Solid(p.Dim);
        SwitcherPanel.Text = Solid(p.Text);
        SwitcherPanel.ChipCurrent = Solid(p.ChipCurrent, Math.Max(cards, 0.85));
        SwitcherPanel.Rule = Solid(p.Rule);
        SwitcherPanel.KeyTargetBg = Solid(p.KeyTarget);
        SwitcherPanel.Corners = p.Corners;
        SwitcherPanel.Palette = p;
        return p;
    }

    /// <summary>Changes when the switcher's windows must be built again for the look to take.</summary>
    public static string Key(SwitcherAppearance? a) => Compute(a) is var p ? $"{p}" : "";

    /// <summary>See-through and blurred: the background is Windows' acrylic, tinted with the background colour.</summary>
    public static bool Frosted(SwitcherPalette p) => p.SeeThrough < 0.999 && p.Blur;

    [StructLayout(LayoutKind.Sequential)] struct AccentPolicy { public int State, Flags; public uint Gradient; public int Animation; }
    [StructLayout(LayoutKind.Sequential)] struct CompositionData { public int Attribute; public IntPtr Data; public int Size; }
    [DllImport("user32.dll")] static extern bool SetWindowCompositionAttribute(IntPtr hwnd, ref CompositionData data);
    const int WCA_ACCENT_POLICY = 19, ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;

    /// <summary>
    /// Acrylic behind the whole window, tinted <paramref name="tint"/> at <paramref name="alpha"/>. Unlike the
    /// system backdrop (DWMWA_SYSTEMBACKDROP_TYPE), which turns flat grey whenever the window hasn't the focus,
    /// this blurs whether or not it has, which the switcher's windows often haven't.
    /// </summary>
    internal static void Acrylic(IntPtr hwnd, Color tint, double alpha)
    {
        uint a = (uint)Math.Round(Math.Clamp(alpha, 0, 1) * 255);
        var policy = new AccentPolicy { State = ACCENT_ENABLE_ACRYLICBLURBEHIND, Flags = 2, Gradient = a << 24 | (uint)tint.B << 16 | (uint)tint.G << 8 | tint.R };
        int size = Marshal.SizeOf<AccentPolicy>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, ptr, false);
            var data = new CompositionData { Attribute = WCA_ACCENT_POLICY, Data = ptr, Size = size };
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    [StructLayout(LayoutKind.Sequential)] struct MARGINS { public int l, r, t, b; }
    [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS m);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20, DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWA_SYSTEMBACKDROP_TYPE = 38;

    /// <summary>
    /// Dark or light frame, square or round corners, and, when see-through, lets what's behind show (DWM's frame
    /// over the whole window), frosted with acrylic when blurred. Live previews keep working either way.
    /// </summary>
    public static void StyleWindow(IntPtr hwnd, SwitcherPalette p)
    {
        int dark = p.Light ? 0 : 1, corner = p.Corners <= 0 ? 1 /* square */ : p.Corners <= 4 ? 3 /* small */ : 2;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        if (p.SeeThrough >= 0.999) return;
        if (HwndSource.FromHwnd(hwnd) is { CompositionTarget: { } target }) target.BackgroundColor = Colors.Transparent;
        var all = new MARGINS { l = -1, r = -1, t = -1, b = -1 };
        DwmExtendFrameIntoClientArea(hwnd, ref all);
        int none = 1; // no system backdrop: it would go flat grey without the focus
        DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref none, sizeof(int));
        if (Frosted(p)) Acrylic(hwnd, p.Background, p.SeeThrough);
    }
}
