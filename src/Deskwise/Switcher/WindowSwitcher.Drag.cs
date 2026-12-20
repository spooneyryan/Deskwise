using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Deskwise.Core.Interop;

namespace Deskwise.Switcher;

/// <summary>
/// Dragging a card onto a desktop button in the header moves that window to that desktop (or to a new desktop, or to
/// all of them). The card follows the mouse as a small label; Esc or dropping anywhere else cancels.
/// </summary>
public sealed partial class WindowSwitcher
{
    Entry? _pressed;
    PT _pressAt;
    Entry? _dragging;
    DropTarget? _dropTarget;
    DragLabel? _label;

    /// <summary>How far (in pixels) the mouse must move with the button down before a click becomes a drag.</summary>
    const int DragThreshold = 8;

    internal bool IsDragging => _dragging is not null;

    internal void DragPress(Entry e)
    {
        _pressed = e;
        GetCursorPos(out _pressAt);
    }

    internal void DragMove(Entry e, bool buttonDown)
    {
        if (_dragging == e) { GetCursorPos(out var p); DragTo(p.X, p.Y); return; }
        if (_pressed != e || !buttonDown || _dragging is not null) return;
        GetCursorPos(out var pt);
        if (Math.Abs(pt.X - _pressAt.X) < DragThreshold && Math.Abs(pt.Y - _pressAt.Y) < DragThreshold) return;
        if (BeginDrag(e)) DragTo(pt.X, pt.Y);
    }

    /// <summary>The button came up on a card. True if that ended a drag (so it isn't a click).</summary>
    internal bool DragRelease(Entry e)
    {
        _pressed = null;
        if (_dragging != e) return false;
        var target = _dropTarget;
        EndDrag();
        if (target is not null) Drop(e, target);
        return true;
    }

    internal void DragCancel(Entry e)
    {
        if (_dragging == e) EndDrag();
    }

    /// <summary>Starts dragging this card. False when there are no desktop buttons to drop it on.</summary>
    internal bool BeginDrag(Entry e)
    {
        if (!_vd.IsAvailable || _desktops.Count == 0) return false;
        _dragging = e;
        _dropTarget = null;
        Select(e);
        e.Card.Opacity = 0.45;
        _main.ShowDropTargets(true);
        if (!_offScreen)
        {
            // Keep getting the mouse while it is over the header, or another monitor's switcher.
            e.Card.CaptureMouse();
            _label ??= new DragLabel();
            _label.Show(e.Window.Title, ShellInterop.GetIcon(e.Window.Handle, e.Window.ProcessPath));
        }
        return true;
    }

    /// <summary>The mouse moved to this screen point (in physical pixels) during a drag.</summary>
    internal DropTarget? DragTo(int x, int y)
    {
        if (_dragging is null) return null;
        _dropTarget = _main.DropTargetAt(x, y);
        _main.HighlightDropTarget(_dropTarget);
        _label?.MoveTo(x, y, _dropTarget is null ? "Drop on a desktop above to move it" : $"Move to {_dropTarget.Text}");
        return _dropTarget;
    }

    internal void EndDrag()
    {
        var e = _dragging;
        if (e is null) return;
        _dragging = null; // first: releasing the capture below calls DragCancel
        _dropTarget = null;
        _label?.Hide();
        e.Card.Opacity = e.Window.Minimized ? 0.75 : 1;
        if (e.Card.IsMouseCaptured) e.Card.ReleaseMouseCapture();
        _main.ShowDropTargets(false);
        foreach (var p in _panels) p.RunLater(p.PlaceThumbnails); // the header may have changed height
    }

    /// <summary>Does what dropping the window on that button means. Leaves the switcher open on the moved window.</summary>
    internal void Drop(Entry e, DropTarget target)
    {
        if (target.AllDesktops)
        {
            if (!e.Pinned) SetPinned(e, true);
            return;
        }
        if (target.NewDesktop) { MoveToDesktop(e, _vd.CreateDesktop()); return; }
        if (!e.Pinned && e.Desktop?.Id == target.Desktop) return; // already there
        MoveToDesktop(e, target.Desktop!.Value);
    }

    /// <summary>The label that follows the mouse during a drag: the window's icon and title, and what dropping does.</summary>
    sealed class DragLabel : Window
    {
        readonly Image _icon = new() { Width = 20, Height = 20, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Top };
        readonly TextBlock _title = new() { FontSize = 13, MaxWidth = 320, TextTrimming = TextTrimming.CharacterEllipsis };
        readonly TextBlock _action = new() { FontSize = 12, Foreground = SwitcherPanel.Dim, Margin = new Thickness(0, 2, 0, 0) };
        IntPtr _hwnd;

        public DragLabel()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            IsHitTestVisible = false;
            SizeToContent = SizeToContent.WidthAndHeight;
            Left = Top = -20000;
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
            Foreground = SwitcherPanel.Text;
            var text = new StackPanel();
            text.Children.Add(_title);
            text.Children.Add(_action);
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(_icon);
            row.Children.Add(text);
            Content = new Border
            {
                Background = SwitcherPanel.CardHover, BorderBrush = SwitcherPanel.Accent, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 7, 12, 7), Opacity = 0.95, Child = row,
            };
            SourceInitialized += (_, _) =>
            {
                _hwnd = new WindowInteropHelper(this).Handle;
                // Never takes focus (that would close the switcher) and lets the mouse through.
                long ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
                SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT));
            };
        }

        public void Show(string title, ImageSource? icon)
        {
            _title.Text = title;
            _icon.Source = icon;
            _action.Text = "";
            Show();
        }

        public void MoveTo(int x, int y, string action)
        {
            if (_action.Text != action) _action.Text = action;
            if (_hwnd == IntPtr.Zero) return;
            Native.SetWindowPos(_hwnd, HWND_TOPMOST, x + 16, y + 20, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        const long WS_EX_TRANSPARENT = 0x20;
        static readonly IntPtr HWND_TOPMOST = new(-1);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    }
}
