using System.Windows;
using System.Windows.Controls;

namespace Deskwise.Switcher;

/// <summary>A small "type a name" dialog.</summary>
sealed class InputDialog : Window
{
    readonly TextBox _box = new() { MinWidth = 320, Margin = new Thickness(0, 8, 0, 16) };

    InputDialog(string title, string prompt, string initial)
    {
        Title = title;
        ThemeMode = ThemeMode.System;
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;

        _box.Text = initial;
        var ok = new Button { Content = "OK", IsDefault = true, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
        ok.SetResourceReference(StyleProperty, "AccentButtonStyle");
        ok.Click += (_, _) => DialogResult = true;
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock { Text = prompt });
        root.Children.Add(_box);
        root.Children.Add(buttons);
        Content = root;
        Loaded += (_, _) => { Activate(); _box.Focus(); _box.SelectAll(); };
    }

    /// <summary>Returns what was typed, or null if cancelled.</summary>
    public static string? Ask(string title, string prompt, string initial)
    {
        var d = new InputDialog(title, prompt, initial);
        return d.ShowDialog() == true ? d._box.Text : null;
    }
}
