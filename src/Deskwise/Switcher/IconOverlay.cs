using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Deskwise.Core.Interop;

namespace Deskwise.Switcher;

/// <summary>
/// A see-through, click-through layer over a switcher window that draws the big app icons on top of the live
/// previews. Windows draws previews over the switcher's own content, so an icon drawn in the switcher would be hidden.
/// </summary>
sealed class IconOverlay : Window
{
    readonly Canvas _canvas = new();
    IntPtr _hwnd;

    public IconOverlay(Window owner)
    {
        Owner = owner; // always just above the switcher window
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        IsHitTestVisible = false;
        Left = Top = -20000;
        Width = Height = 1;
        Content = _canvas;
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            long ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
            SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT));
        };
    }

    /// <summary>Hidden from the screen along with the switcher window it covers, or revealed with it.</summary>
    public void SetCloak(bool on)
    {
        if (_hwnd == IntPtr.Zero) new WindowInteropHelper(this).EnsureHandle();
        ShellInterop.Cloak(_hwnd, on);
    }

    /// <summary>For the developer render.</summary>
    internal Canvas Layer => _canvas;

    /// <summary>
    /// Covers <paramref name="over"/> (a window rectangle in screen pixels) and draws each icon at its box (pixels,
    /// relative to that window). With no icons it hides.
    /// </summary>
    public void ShowIcons(RECT over,IReadOnlyList<(ImageSource Icon, Rect Box)> icons)
    {
        if (icons.Count == 0) { if (IsVisible) Hide(); _canvas.Children.Clear(); return; }
        if (!IsVisible) Show();
        // Twice: moving onto a monitor with another scale makes WPF resize the window for it.
        for (int i = 0; i < 2; i++)
            Native.SetWindowPos(_hwnd, IntPtr.Zero, over.Left, over.Top, over.Width, over.Height,
                Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        _canvas.Children.Clear();
        foreach (var (icon, box) in icons)
        {
            var img = new Image { Source = icon, Width = box.Width / dpi, Height = box.Height / dpi, Effect = Shadow };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            Canvas.SetLeft(img, box.X / dpi);
            Canvas.SetTop(img, box.Y / dpi);
            _canvas.Children.Add(img);
        }
    }

    public void HideIcons()
    {
        _canvas.Children.Clear();
        if (IsVisible) Hide();
    }

    static readonly DropShadowEffect Shadow = MakeShadow();
    static DropShadowEffect MakeShadow()
    {
        var s = new DropShadowEffect { BlurRadius = 10, ShadowDepth = 1, Opacity = 0.7, Color = Colors.Black };
        s.Freeze();
        return s;
    }

    const long WS_EX_TRANSPARENT = 0x20;
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
}
