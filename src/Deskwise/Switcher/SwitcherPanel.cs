using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Deskwise.Core.Interop;
using Deskwise.Core.Rules;
using Deskwise.Core.Windowing;
using Deskwise.Media;

namespace Deskwise.Switcher;

/// <summary>A desktop button a window can be dropped on: a desktop, a new desktop, or all desktops.</summary>
sealed record DropTarget(Guid? Desktop, string Text, bool NewDesktop = false, bool AllDesktops = false);

/// <summary>
/// One switcher window. With "monitors": "one" there is a single panel; with "each", one per monitor, each showing
/// that monitor's windows. The <see cref="WindowSwitcher"/> owns the data, the selection and the keyboard.
/// </summary>
sealed class SwitcherPanel : Window
{
    // Set by SwitcherTheme.Apply from the config's "appearance"; these are the dark look's.
    internal static Brush Bg = Frozen("#202024"), CardBg = Frozen("#2C2C32"), CardHover = Frozen("#36363E"),
        PreviewBg = Frozen("#17171A"), Accent = Frozen("#5B9BFF"), Dim = Frozen("#9A9AA8"), Text = Frozen("#F2F2F5"),
        ChipBg = Frozen("#2C2C32"), ChipCurrent = Frozen("#3A5A9A"), Rule = Frozen("#3A3A44"), KeyTargetBg = Frozen("#2F4F86");
    /// <summary>How round the cards are (the dark look's 8 is normal).</summary>
    internal static double Corners = 8;
    internal static SwitcherPalette Palette = SwitcherTheme.Compute(null);

    static Brush Frozen(string hex) { var b = (Brush)new BrushConverter().ConvertFromString(hex)!; b.Freeze(); return b; }

    readonly WindowSwitcher _owner;
    readonly TextBox _search = new();
    readonly TextBlock _hint = new();
    readonly TextBlock _label = new();
    readonly WrapPanel _desktopStrip = new();
    readonly Border _gear;
    readonly StackPanel _groups = new();
    readonly ScrollViewer _scroller = new();
    List<WindowSwitcher.Entry> _entries = new();
    IntPtr _hwnd;
    bool _settingText;
    readonly DockPanel _header = new() { Margin = new Thickness(0, 0, 0, 8) };
    /// <summary>Holds everything; when blurred, it carries the background colour over the blurred picture.</summary>
    readonly Border _tint = new();
    Backdrop.Shot? _shot;
    ImageBrush? _backdrop;
    /// <summary>The quick view: no search or desktops, one size of card, as wide as its cards.</summary>
    bool _quick;
    QuickViewSettings _quickSettings = QuickViewSettings.Default;
    int _quickCount;

    public MonitorInfo Monitor { get; set; } = null!;
    public bool IsMain { get; set; }
    /// <summary>For the developer render: lay out off-screen and never take focus.</summary>
    public bool OffScreen { get; set; }
    public IntPtr Handle => _hwnd;
    public ScrollViewer Scroller => _scroller;

    public SwitcherPanel(WindowSwitcher owner)
    {
        _owner = owner;
        Title = "Deskwise switcher";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.Height;
        Background = Bg;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        Foreground = Text;
        WindowStartupLocation = WindowStartupLocation.Manual;

        _search.Background = Brushes.Transparent;
        _search.Foreground = Text;
        _search.CaretBrush = Text;
        _search.BorderThickness = new Thickness(0);
        _search.FontSize = 18;
        _search.VerticalContentAlignment = VerticalAlignment.Center;
        _search.TextChanged += (_, _) =>
        {
            _hint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!_settingText) _owner.SetFilter(_search.Text, this);
        };
        _hint.Text = "Type to filter windows…";
        _hint.Foreground = Dim;
        _hint.FontSize = 18;
        _hint.IsHitTestVisible = false;
        _hint.VerticalAlignment = VerticalAlignment.Center;
        _hint.Margin = new Thickness(3, 0, 0, 0);

        _label.Foreground = Dim;
        _label.FontSize = 13;
        _label.FontWeight = FontWeights.SemiBold;
        _label.VerticalAlignment = VerticalAlignment.Center;
        _label.Margin = new Thickness(6, 0, 12, 0);
        DockPanel.SetDock(_label, Dock.Left);

        var searchBox = new Grid { Height = 40, Margin = new Thickness(6, 0, 6, 0) };
        searchBox.Children.Add(_search);
        searchBox.Children.Add(_hint);
        _desktopStrip.HorizontalAlignment = HorizontalAlignment.Right;
        _desktopStrip.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(_desktopStrip, Dock.Right);
        _gear = Gear();
        DockPanel.SetDock(_gear, Dock.Right);
        var header = _header;
        FocusVisualStyle = null;
        header.Children.Add(_gear);
        header.Children.Add(_desktopStrip);
        header.Children.Add(_label);
        header.Children.Add(searchBox);

        _scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _scroller.Content = _groups;
        _scroller.ScrollChanged += (_, _) => PlaceThumbnails();

        var root = new DockPanel { Margin = new Thickness(18) };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(_scroller);
        _tint.Child = root;
        Content = _tint;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            SwitcherTheme.StyleWindow(_hwnd, Palette);
        };
        Activated += (_, _) => FocusSearch();
        Deactivated += (_, _) => _owner.OnPanelDeactivated();
        PreviewKeyDown += (_, e) => _owner.OnKey(e, this);
        SizeChanged += (_, _) => { PlaceThumbnails(); FitBackdrop(); };
        LocationChanged += (_, _) => FitBackdrop();
    }

    // ---------- Frosted glass ----------

    Task<Backdrop.Shot?>? _pending;

    /// <summary>
    /// Blurred see-through: starts taking the blurred picture of what's behind, as the switcher opens and while it
    /// builds its cards, so reading the screen (some tens of milliseconds) doesn't hold it up. The panel isn't on
    /// the screen yet. Only the band it can be in: as wide as it can be, centered, with room round it for the blur.
    /// </summary>
    public void StartBackdrop()
    {
        _pending = null;
        if (OffScreen || !SwitcherTheme.Frosted(Palette)) return;
        double scale = GetDpiForMonitor(Monitor.Handle, 0, out uint dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 1;
        double radius = Palette.BlurAmount * scale;
        var m = Monitor.Bounds;
        var work = Monitor.WorkArea;
        int half = (int)Math.Ceiling(Math.Min(1560 * scale, work.Width * 0.85) / 2 + radius * 2) + 4;
        int mid = work.Left + work.Width / 2;
        var band = new RECT(Math.Max(m.Left, mid - half), m.Top, Math.Min(m.Right, mid + half), m.Bottom);
        _pending = Task.Run(() => { try { return Backdrop.Take(band, radius); } catch (Exception) { return null; } });
    }

    /// <summary>Lays the blurred picture under the panel, the tint over it; without one the panel stays clear see-through.</summary>
    void UseBackdrop()
    {
        _shot = null;
        if (_pending is { } pending)
        {
            try { _shot = pending.Wait(1000) ? pending.Result : null; } catch (Exception) { }
            _pending = null;
        }
        if (_shot is null) { _backdrop = null; Background = Bg; _tint.Background = null; return; }
        _backdrop = new ImageBrush(_shot.Image) { ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(_backdrop, BitmapScalingMode.Linear);
        Background = _backdrop;
        _tint.Background = Bg;
        FitBackdrop();
    }

    /// <summary>Shows the part of the picture that lies under the panel, wherever it has moved to.</summary>
    void FitBackdrop()
    {
        if (_backdrop is null || _shot is null || _hwnd == IntPtr.Zero) return;
        Native.GetWindowRect(_hwnd, out var r);
        var area = _shot.Area;
        double sx = _shot.Image.PixelWidth / (double)area.Width, sy = _shot.Image.PixelHeight / (double)area.Height;
        _backdrop.Viewbox = new Rect((r.Left - area.Left) * sx, (r.Top - area.Top) * sy, Math.Max(1, r.Width * sx), Math.Max(1, r.Height * sy));
    }

    /// <summary>For the self-checks: the blurred picture under the panel, if it has one.</summary>
    internal Backdrop.Shot? BackdropShot => _shot;

    public void FocusSearch()
    {
        if (OffScreen) return;
        if (_quick) { Focus(); return; } // nothing to type into: the window itself takes the keys
        _search.Focus();
        _search.CaretIndex = _search.Text.Length;
    }

    public void SetQuick(bool quick)
    {
        _quick = quick;
        Focusable = quick;
        _header.Visibility = quick ? Visibility.Collapsed : Visibility.Visible;
    }

    public void SetFilterText(string text)
    {
        if (_search.Text == text) return;
        _settingText = true;
        _search.Text = text;
        _search.CaretIndex = text.Length;
        _settingText = false;
    }

    /// <param name="label">Shown left of the search box; empty for none.</param>
    public void SetHeader(string label, IReadOnlyList<DesktopInfo>? desktops)
    {
        _label.Text = label;
        _label.Visibility = label.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _desktopStrip.Children.Clear();
        _chips.Clear();
        _gear.Visibility = desktops is not null ? Visibility.Visible : Visibility.Collapsed; // once, on the main panel
        _desktopStrip.Visibility = desktops is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        if (desktops is not { Count: > 0 }) return;
        foreach (var d in desktops)
        {
            var chip = Chip($"{d.Number}  {d.Name}", d.IsCurrent ? ChipCurrent : ChipBg,
                $"Switch to {d.Name} (Ctrl+{d.Number})\nDrag a window here to move it to this desktop",
                new DropTarget(d.Id, $"{d.Number}  {d.Name}"));
            var id = d.Id;
            chip.MouseLeftButtonUp += (_, _) => _owner.SwitchDesktop(id);
        }
        // Only shown while a window is being dragged.
        Chip("+  New desktop", ChipBg, "Drop a window here to move it to a new desktop", new DropTarget(null, "a new desktop", NewDesktop: true), dragOnly: true);
        Chip("All desktops", ChipBg, "Drop a window here to show it on every desktop", new DropTarget(null, "all desktops", AllDesktops: true), dragOnly: true);
    }

    /// <summary>Opens the settings window. Faint until the mouse is over it, so it doesn't compete with the windows.</summary>
    Border Gear()
    {
        var icon = new TextBlock
        {
            Text = "\uE713", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 15, Foreground = Dim,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        var gear = new Border
        {
            Width = 30, Height = 30, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent, CornerRadius = new CornerRadius(Corners * 0.75), Opacity = 0.7,
            Cursor = Cursors.Hand, ToolTip = "Settings", Child = icon,
        };
        System.Windows.Automation.AutomationProperties.SetName(gear, "Settings");
        gear.MouseEnter += (_, _) => { gear.Background = ChipBg; gear.Opacity = 1; icon.Foreground = Text; };
        gear.MouseLeave += (_, _) => { gear.Background = Brushes.Transparent; gear.Opacity = 0.7; icon.Foreground = Dim; };
        gear.MouseLeftButtonUp += (_, _) => _owner.OpenSettings();
        return gear;
    }

    /// <summary>For the self-check.</summary>
    internal Border SettingsButton => _gear;

    Border Chip(string text, Brush background, string tip, DropTarget target, bool dragOnly = false)
    {
        var chip = new Border
        {
            Background = background,
            CornerRadius = new CornerRadius(Corners * 0.75),
            BorderThickness = new Thickness(2),
            BorderBrush = Brushes.Transparent,
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(4, 0, 0, 0),
            Cursor = Cursors.Hand,
            ToolTip = tip,
            Child = new TextBlock { Text = text, FontSize = 13 },
            Visibility = dragOnly ? Visibility.Collapsed : Visibility.Visible,
        };
        _desktopStrip.Children.Add(chip);
        _chips.Add((chip, target, dragOnly));
        return chip;
    }

    // ---------- Dragging a window onto a desktop ----------

    readonly List<(Border Chip, DropTarget Target, bool DragOnly)> _chips = new();

    /// <summary>Shows the extra drop targets ("New desktop", "All desktops") while a window is dragged.</summary>
    public void ShowDropTargets(bool dragging)
    {
        foreach (var (chip, _, dragOnly) in _chips)
        {
            if (dragOnly) chip.Visibility = dragging ? Visibility.Visible : Visibility.Collapsed;
            chip.BorderBrush = Brushes.Transparent;
        }
        UpdateLayout();
    }

    /// <summary>The desktop button under this screen point (in physical pixels), if any.</summary>
    public DropTarget? DropTargetAt(int x, int y)
    {
        foreach (var (chip, target, _) in _chips)
        {
            if (!chip.IsVisible) continue;
            var r = ScreenRect(chip);
            r.Inflate(3, 3); // the gaps between buttons count as the nearer button's
            if (r.Contains(x, y)) return target;
        }
        return null;
    }

    /// <summary>The centre of a desktop button in screen pixels, for the developer test.</summary>
    internal IEnumerable<(DropTarget Target, Point Center)> DropTargetCenters() =>
        _chips.Where(c => c.Chip.IsVisible).Select(c => { var r = ScreenRect(c.Chip); return (c.Target, new Point(r.X + r.Width / 2, r.Y + r.Height / 2)); });

    public void HighlightDropTarget(DropTarget? target)
    {
        foreach (var (chip, t, _) in _chips) chip.BorderBrush = t == target ? Accent : Brushes.Transparent;
    }

    static Rect ScreenRect(FrameworkElement el)
    {
        var a = el.PointToScreen(new Point(0, 0));
        var b = el.PointToScreen(new Point(el.ActualWidth, el.ActualHeight));
        return new Rect(a, b);
    }

    // ---------- Content ----------

    /// <summary>Shows these windows, in this order. With <paramref name="sections"/>, a divider starts each monitor's windows.</summary>
    public void Render(List<WindowSwitcher.Entry> entries, bool sections, SwitcherConfig settings, string emptyText)
    {
        foreach (var e in _entries) { e.Thumb?.Dispose(); e.Thumb = null; }
        _entries = entries;
        _groups.Children.Clear();
        if (_quick)
        {
            _quickSettings = settings.QuickView;
            _quickCount = entries.Count;
        }

        bool previews = WindowSwitcher.ShowsPreviews(settings, _quick);
        var quickLook = new GroupLook { Scale = _quickSettings.SafeSize, Style = _quickSettings.SafeStyle == "text" ? "text" : "previews" };
        IntPtr? monitor = null;
        string? group = null;
        WrapPanel? wrap = null;
        GroupLook look = GroupLook.Default;
        foreach (var e in entries)
        {
            var mon = e.Monitor?.Handle ?? IntPtr.Zero;
            if (sections && mon != monitor)
            {
                _groups.Children.Add(MonitorHeader(e.Monitor, entries.Count(x => (x.Monitor?.Handle ?? IntPtr.Zero) == mon), first: monitor is null));
                monitor = mon;
                group = null;
                wrap = null;
            }
            if (wrap is null || e.Group != group)
            {
                look = _quick ? quickLook : settings.LookFor(e.Group);
                if (e.Group.Length > 0)
                {
                    int shown = entries.Count(x => x.Group == e.Group && (!sections || (x.Monitor?.Handle ?? IntPtr.Zero) == mon));
                    int total = Math.Max(shown, e.GroupTotal);
                    var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 10, 0, 4) };
                    head.Children.Add(new TextBlock
                    {
                        Text = shown < total ? $"{e.Group}   {shown} of {total}" : $"{e.Group}   {total}",
                        Foreground = Dim, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
                    });
                    if (e.GroupLimit > 0) head.Children.Add(MoreButton(e, shown < total, total));
                    _groups.Children.Add(head);
                }
                wrap = new WrapPanel { HorizontalAlignment = _quick ? HorizontalAlignment.Center : HorizontalAlignment.Stretch };
                _groups.Children.Add(wrap);
                group = e.Group;
            }
            wrap.Children.Add(BuildCard(e, previews, look, settings.LargeIcons));
        }
        if (entries.Count == 0)
            _groups.Children.Add(new TextBlock { Text = emptyText, Foreground = Dim, FontSize = 15, Margin = new Thickness(6, 20, 0, 20) });
    }

    /// <summary>
    /// How wide the panel is on a monitor this wide (in its own units). The quick view is as wide as its cards, in as
    /// many whole columns as its width setting has room for.
    /// </summary>
    double WidthOn(double monitor)
    {
        if (!_quick) return Math.Min(1560, monitor * 0.85);
        if (_quickCount == 0) return Math.Min(420, monitor);
        const double around = 36 + 2; // the window's own margins, and rounding
        double s = _quickSettings.SafeSize, card = 280 * s + 2 * Math.Max(3, 6 * s);
        double room = monitor * _quickSettings.SafeWidth / 100 - around;
        if (_quickCount * card <= room) return _quickCount * card + around;
        // More than one row may need the scroll bar.
        double bar = SystemParameters.VerticalScrollBarWidth;
        return Math.Min(Math.Max(1, (int)((room - bar) / card)) * card + around + bar, monitor);
    }

    /// <summary>Beside a limited group's name: shows all its windows, or only the most recent again.</summary>
    Border MoreButton(WindowSwitcher.Entry e, bool collapsed, int total)
    {
        var button = new Border
        {
            Background = ChipBg, CornerRadius = new CornerRadius(Corners * 0.75), Padding = new Thickness(9, 2, 9, 3), Margin = new Thickness(12, 0, 0, 0),
            Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center,
            ToolTip = (collapsed ? "Show every window in this group" : $"Show only the {e.GroupLimit} most recent again")
                      + "\nCtrl+E does this for the highlighted window's group",
            Child = new TextBlock { Text = collapsed ? $"Show all {total}  ▾" : $"Show {e.GroupLimit}  ▴", FontSize = 12, Foreground = Text },
        };
        button.MouseEnter += (_, _) => button.Background = CardHover;
        button.MouseLeave += (_, _) => button.Background = ChipBg;
        button.MouseLeftButtonUp += (_, a) => { a.Handled = true; _owner.ToggleGroup(e); };
        return button;
    }

    static FrameworkElement MonitorHeader(MonitorInfo? m, int count, bool first)
    {
        var name = new TextBlock
        {
            Text = m is null ? "Unknown monitor" : m.Title,
            FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Text, VerticalAlignment = VerticalAlignment.Center,
        };
        var detail = new TextBlock
        {
            Text = (m is null ? "" : $"{(m.Name is null ? "" : $"monitor {m.Number} · ")}{m.Bounds.Width}×{m.Bounds.Height}{(m.IsPrimary ? " · primary" : "")} · ")
                   + (count == 1 ? "1 window" : $"{count} windows"),
            FontSize = 13, Foreground = Dim, Margin = new Thickness(10, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center,
        };
        var line = new Rectangle { Height = 1, Fill = Rule, VerticalAlignment = VerticalAlignment.Center };
        var row = new DockPanel { Margin = new Thickness(6, first ? 2 : 22, 6, 2) };
        DockPanel.SetDock(name, Dock.Left);
        DockPanel.SetDock(detail, Dock.Left);
        row.Children.Add(name);
        row.Children.Add(detail);
        row.Children.Add(line);
        return row;
    }

    /// <param name="look">The group's size, and whether it shows previews or just each window's icon and title.</param>
    /// <param name="largeIcons">Leave the caption's icon out: a big one goes in the corner of the live preview.</param>
    Border BuildCard(WindowSwitcher.Entry e, bool thumbs, GroupLook look, bool largeIcons)
    {
        double s = look.SafeScale;
        bool text = look.TextOnly;
        double fontScale = Math.Clamp(s, 0.85, 1.2);
        e.Scale = s;
        var icon = ShellInterop.GetIcon(e.Window.Handle, e.Window.ProcessPath);
        e.Preview = text ? null : new Border
        {
            Height = (thumbs ? 150 : 64) * s,
            Background = PreviewBg,
            CornerRadius = new CornerRadius(Corners / 2),
            Child = new Image { Source = icon, Width = (thumbs ? 48 : 32) * s, Height = (thumbs ? 48 : 32) * s, Opacity = 0.7 },
        };
        // Its live preview will carry the big icon (minimized windows have none, so they keep the small one).
        bool bigIconInPreview = largeIcons && thumbs && !text && !e.Window.Minimized;

        string where = e.Pinned ? "All" : e.Desktop is null ? "" : e.Desktop.IsCurrent ? "" : $"{e.Desktop.Number} {e.Desktop.Name}";
        var badge = new TextBlock { Text = where, Foreground = Dim, FontSize = 11, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(badge, Dock.Right);
        double iconSize = text ? Math.Max(16, Math.Round(20 * s)) : 16;
        var smallIcon = new Image
        {
            Source = icon, Width = iconSize, Height = iconSize, Margin = new Thickness(0, 0, text ? 8 : 6, 0),
            Visibility = bigIconInPreview ? Visibility.Collapsed : Visibility.Visible,
        };
        RenderOptions.SetBitmapScalingMode(smallIcon, BitmapScalingMode.HighQuality);
        DockPanel.SetDock(smallIcon, Dock.Left);
        var title = new TextBlock
        {
            Text = e.Window.Title, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13 * fontScale,
            VerticalAlignment = VerticalAlignment.Center, ToolTip = $"{e.Window.Title}\n{e.Window.ProcessName}\nRight-click for options",
        };
        e.MediaBadge = Glyph();
        e.SoundBadge = Glyph();
        var media = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        media.Children.Add(e.MediaBadge);
        media.Children.Add(e.SoundBadge);
        DockPanel.SetDock(media, Dock.Right);
        ShowMedia(e, WindowSwitcher.AppName(e.Window));

        var caption = new DockPanel { Margin = new Thickness(0, text ? 0 : 8 * Math.Min(1, s), 0, 0), LastChildFill = true };
        caption.Children.Add(smallIcon);
        if (!_quick) caption.Children.Add(CloseButton(e));
        caption.Children.Add(badge);
        caption.Children.Add(media);
        caption.Children.Add(title);

        var stack = new StackPanel();
        if (e.Preview is not null) stack.Children.Add(e.Preview);
        stack.Children.Add(caption);
        var card = new Border
        {
            Width = 280 * s, Margin = new Thickness(Math.Max(3, 6 * s)), Padding = text ? new Thickness(10 * fontScale, 6 * fontScale, 10 * fontScale, 6 * fontScale) : new Thickness(Math.Max(4, 8 * s)),
            CornerRadius = new CornerRadius(text ? Corners * 0.75 : Corners), Background = CardBg, BorderThickness = new Thickness(2),
            BorderBrush = Brushes.Transparent, Cursor = Cursors.Hand, Child = stack,
            Opacity = e.Window.Minimized ? 0.75 : 1,
        };
        card.MouseEnter += (_, _) => { if (card.BorderBrush != Accent) card.Background = CardHover; };
        card.MouseLeave += (_, _) => card.Background = CardBg;
        // A click switches to the window; a drag onto a desktop button moves it there.
        card.MouseLeftButtonDown += (_, _) => _owner.DragPress(e);
        card.MouseMove += (_, a) => _owner.DragMove(e, a.LeftButton == MouseButtonState.Pressed);
        card.MouseLeftButtonUp += (_, _) => { if (!_owner.DragRelease(e)) _owner.ActivateEntry(e); };
        card.LostMouseCapture += (_, _) => _owner.DragCancel(e);
        card.MouseRightButtonUp += (_, a) => { a.Handled = true; _owner.ShowMenu(e, atMouse: true); };
        card.MouseUp += (_, a) => { if (a.ChangedButton == MouseButton.Middle) _owner.CloseEntry(e); };
        e.Card = card;
        return card;
    }

    static readonly Brush CloseHover = Frozen("#C42B1C");

    /// <summary>The X at the right of a card's caption (the live preview would cover one drawn over it).</summary>
    Border CloseButton(WindowSwitcher.Entry e)
    {
        var glyph = new TextBlock { Text = "\uE8BB", FontFamily = Icons, FontSize = 9, Foreground = Dim, VerticalAlignment = VerticalAlignment.Center };
        var button = new Border
        {
            Background = Brushes.Transparent, CornerRadius = new CornerRadius(Math.Min(4, Corners / 2)), Padding = new Thickness(5, 4, 5, 4), Margin = new Thickness(6, 0, -2, 0),
            VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Arrow, Child = glyph,
            ToolTip = "Close this window (Delete or middle-click also close it)",
        };
        DockPanel.SetDock(button, Dock.Right);
        button.MouseEnter += (_, _) => { button.Background = CloseHover; glyph.Foreground = Text; };
        button.MouseLeave += (_, _) => { button.Background = Brushes.Transparent; glyph.Foreground = Dim; };
        // Handled, so the card neither starts a drag nor switches to the window.
        button.MouseLeftButtonDown += (_, a) => a.Handled = true;
        button.MouseLeftButtonUp += (_, a) => { a.Handled = true; _owner.CloseEntry(e); };
        e.CloseButton = button;
        return button;
    }

    // ---------- Sound and media badges ----------

    static readonly FontFamily Icons = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    const string Speaker = "\uE767", SpeakerMuted = "\uE74F", PlayGlyph = "\uE768", PauseGlyph = "\uE769", StopGlyph = "\uE71A";

    static TextBlock Glyph() => new()
    {
        FontFamily = Icons, FontSize = 12, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(4, 2, 4, 2),
        VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed,
    };

    /// <summary>
    /// The speaker shows a window making sound (crossed out when its app is muted). The play/pause shows a media
    /// player's state, highlighted on the one the keyboard's media keys control.
    /// </summary>
    internal static void ShowMedia(WindowSwitcher.Entry e, string app)
    {
        var m = e.Media;
        if (e.SoundBadge is { } sound)
        {
            bool on = m is { Audible: true } or { MutedPlaying: true };
            sound.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            if (on)
            {
                bool muted = m!.MutedPlaying && !m.Audible;
                sound.Text = muted ? SpeakerMuted : Speaker;
                sound.Foreground = muted ? Dim : Text;
                string tip = muted ? $"{app} is muted" : "Playing sound";
                if (m.AppLevel) tip = muted ? $"{app} is muted (it plays in one of its windows)" : $"{app} is playing sound in one of its windows";
                SetTip(sound, tip);
            }
        }
        if (e.MediaBadge is { } badge)
        {
            var src = m?.Source;
            badge.Visibility = src is null ? Visibility.Collapsed : Visibility.Visible;
            if (src is null) return;
            var status = src.Status;
            badge.Text = status switch { MediaStatus.Playing => PlayGlyph, MediaStatus.Paused => PauseGlyph, _ => StopGlyph };
            badge.Background = src.IsCurrent ? KeyTargetBg : Brushes.Transparent;
            badge.Foreground = src.IsCurrent ? Text : Dim;
            var lines = new List<string>();
            if (src.Title.Length > 0) lines.Add(src.Describe());
            lines.Add(status.ToString());
            if (src.IsCurrent) lines.Add("The media keys control this player");
            if (m!.AppLevel) lines.Add($"In one of {app}'s windows (Windows doesn't say which)");
            SetTip(badge, string.Join("\n", lines));
        }
    }

    static void SetTip(FrameworkElement el, string tip)
    {
        if (el.ToolTip as string != tip) el.ToolTip = tip;
    }

    public void PlaceThumbnails()
    {
        if (!IsVisible || _hwnd == IntPtr.Zero || !_owner.Thumbnails) return;
        double scale = GetDpiForWindow(_hwnd) / 96.0;
        Rect viewport;
        try { viewport = _scroller.TransformToAncestor(this).TransformBounds(new Rect(0, 0, _scroller.ViewportWidth, _scroller.ViewportHeight)); }
        catch (InvalidOperationException) { return; }

        bool largeIcons = _owner.LargeIcons;
        var icons = new List<(ImageSource, Rect)>();
        foreach (var e in _entries)
        {
            if (e.Window.Minimized || e.Preview is null || !e.Preview.IsVisible) continue;
            Rect box;
            try { box = e.Preview.TransformToAncestor(this).TransformBounds(new Rect(0, 0, e.Preview.ActualWidth, e.Preview.ActualHeight)); }
            catch (InvalidOperationException) { continue; }
            bool visible = viewport.Contains(box);
            e.Thumb ??= visible ? Thumbnail.Create(_hwnd, e.Window.Handle) : null;
            box.Inflate(-3, -3);
            var placed = e.ThumbRect = e.Thumb?.Place(new Rect(box.X * scale, box.Y * scale, box.Width * scale, box.Height * scale), visible);
            // The big icon sits in the preview's bottom-left corner: 48 (three times the caption's 16) at normal size.
            if (largeIcons && placed is { } p && _owner.BigIcon(e) is { } big)
            {
                double size = Math.Min(48 * e.Scale * scale, p.Height * 0.5);
                double inset = Math.Max(3, 6 * e.Scale) * scale;
                icons.Add((big, new Rect(Math.Round(p.Left + inset), Math.Round(p.Bottom - size - inset), Math.Round(size), Math.Round(size))));
            }
        }
        if (icons.Count == 0) { _overlay?.HideIcons(); return; }
        _overlay ??= new IconOverlay(this);
        Native.GetWindowRect(_hwnd, out var rect);
        _overlay.SetCloak(_cloaked);
        _overlay.ShowIcons(rect, icons);
    }

    IconOverlay? _overlay;

    /// <summary>For the developer render: the big icons drawn over the previews.</summary>
    internal Canvas? IconLayer => _overlay?.Layer;

    public void DisposeThumbnails()
    {
        foreach (var e in _entries) { e.Thumb?.Dispose(); e.Thumb = null; }
        _overlay?.HideIcons();
    }

    // ---------- Placement ----------

    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

    /// <summary>Shows the panel on its monitor: centered, a third of the way down, sized to the monitor.</summary>
    /// <param name="reveal">False to build and draw it without showing it or taking focus (the start-up warm-up).</param>
    public void ShowOnMonitor(bool reveal = true)
    {
        if (OffScreen)
        {
            ShowActivated = false;
            Left = Top = -20000;
            Width = WidthOn(Monitor.WorkArea.Width / VisualTreeHelper.GetDpi(this).DpiScaleX);
            _scroller.MaxHeight = Monitor.WorkArea.Height * 0.85 - 100;
            Show();
            return;
        }
        // Hidden from the screen (but laid out and drawn) until it is in place, so it never flashes where it first lands.
        if (_hwnd == IntPtr.Zero) new WindowInteropHelper(this).EnsureHandle();
        SetCloak(true);
        ShowActivated = IsMain && reveal; // the others appear without taking focus
        Show();
        var work = Monitor.WorkArea;
        // Move onto the monitor first so WPF switches to that monitor's DPI, then size and center.
        Native.SetWindowPos(_hwnd, IntPtr.Zero, work.Left + 10, work.Top + 10, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        double scale = GetDpiForWindow(_hwnd) / 96.0;
        Width = WidthOn(work.Width / scale);
        _scroller.MaxHeight = work.Height / scale * 0.85 - 100;
        UpdateLayout();
        Recenter();
        if (reveal) UseBackdrop();
        if (reveal) RunLater(() => { if (!_owner.Warming) SetCloak(false); }); // once it has drawn
    }

    bool _cloaked;

    /// <summary>Hides the panel and its icon layer from the screen while they stay shown and drawn, or reveals them.</summary>
    void SetCloak(bool on)
    {
        _cloaked = on;
        ShellInterop.Cloak(_hwnd, on);
        _overlay?.SetCloak(on);
    }

    /// <summary>Keeps the panel centered after its content (and so its height) changes.</summary>
    public void Recenter()
    {
        if (OffScreen || _hwnd == IntPtr.Zero) return;
        var work = Monitor.WorkArea;
        Native.GetWindowRect(_hwnd, out var r);
        Native.SetWindowPos(_hwnd, IntPtr.Zero, work.Left + (work.Width - r.Width) / 2,
            work.Top + Math.Max(0, (work.Height - r.Height) / 3), 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    public void Activate(bool force)
    {
        if (OffScreen) return;
        Activate();
        if (force) ShellInterop.ForceForeground(_hwnd);
        FocusSearch();
    }

    internal void RunLater(Action a) => Dispatcher.BeginInvoke(a, DispatcherPriority.Loaded);
}
