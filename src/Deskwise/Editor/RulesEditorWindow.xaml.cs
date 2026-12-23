using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Deskwise.Core.Interop;
using Deskwise.Core.Rules;
using Deskwise.Core.Windowing;

namespace Deskwise.Editor;

/// <summary>Edits config.json visually. Saving writes the file, which the tray app then reloads and applies.</summary>
public partial class RulesEditorWindow : Window
{
    readonly EditorViewModel _vm;
    readonly string _configPath;
    readonly Func<RuleConfig> _liveConfig;
    readonly Action<RuleConfig> _onSaved;

    public RulesEditorWindow(VirtualDesktopService vd, string configPath, Func<RuleConfig> liveConfig, Action<RuleConfig> onSaved)
    {
        InitializeComponent();
        _configPath = configPath;
        _liveConfig = liveConfig;
        _onSaved = onSaved;
        _vm = new EditorViewModel(vd);
        _vm.PropertyChanged += OnViewModelChanged;
        DataContext = _vm;
        ConfigPathText.Text = configPath;
        UpdateLinkStatus();
        Activated += (_, _) => UpdateLinkStatus(); // back from Windows Settings
        _vm.Rules.CollectionChanged += (_, _) => UpdatePanels();
        LoadFromDisk();
        UpdatePanels();
    }

    public EditorViewModel ViewModel => _vm;
    public bool IsDirty => _vm.IsDirty;

    /// <summary>Loads the file as it is on disk; if it has an error, shows the rules currently in use instead.</summary>
    public void LoadFromDisk()
    {
        try
        {
            _vm.Load(ConfigStore.Load(_configPath));
            _vm.Status = $"Editing {_configPath}";
        }
        catch (Exception ex)
        {
            _vm.Load(ConfigStore.Clone(_liveConfig()));
            _vm.Status = $"The config file has an error ({ex.Message}). Showing the rules in use; saving replaces the file.";
        }
    }

    /// <summary>
    /// Selects the rule the switcher's "Always for …" menu uses for this window, or adds it (unsaved) where the
    /// switcher would have put it.
    /// </summary>
    public void ShowRuleFor(WindowInfo window, RuleScope scope, string appName)
    {
        var config = _vm.ToConfig(); // one rule per editor row, in the same order
        int before = config.Rules.Count;
        var rule = QuickRules.FindOrCreate(config, window, scope, appName);
        int index = config.Rules.IndexOf(rule);
        RuleViewModel row;
        if (config.Rules.Count > before)
        {
            row = RuleViewModel.From(rule);
            _vm.Add(row, index);
            _vm.Status = $"Added “{row.DisplayName}”. Choose what it does, then Save.";
        }
        else row = _vm.Rules[index];
        _vm.Selected = row;
        RuleList.ScrollIntoView(row);
    }

    void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(EditorViewModel.HasSelection) or nameof(EditorViewModel.Page) or nameof(EditorViewModel.Selected))
            UpdatePanels();
        if (e.PropertyName == nameof(EditorViewModel.IsDirty))
            Title = _vm.IsDirty ? "Deskwise settings •" : "Deskwise settings";
    }

    void UpdatePanels()
    {
        static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
        ClearRuleNote();
        string page = _vm.Page;
        PageRules.Visibility = Show(page == "rules");
        PageSwitcher.Visibility = Show(page == "switcher");
        PageQuick.Visibility = Show(page == "quick");
        PageDesktops.Visibility = Show(page == "desktops");
        PageMonitors.Visibility = Show(page == "monitors");
        PageAdvanced.Visibility = Show(page == "advanced");
        foreach (ListBoxItem item in Nav.Items)
            if ((string)item.Tag == page && !item.IsSelected) item.IsSelected = true;

        // With no rules at all, the Rules page is one explanation and one button.
        bool none = _vm.Rules.Count == 0;
        FirstRulePanel.Visibility = Show(none);
        RuleListPane.Visibility = Show(!none);
        RulePanel.Visibility = Show(!none && _vm.HasSelection);
        EmptyText.Visibility = Show(!none && !_vm.HasSelection);
        RulePanel.ScrollToTop();
    }

    // ---------- Rule list ----------

    void Add_Click(object sender, RoutedEventArgs e)
    {
        var rule = new RuleViewModel();
        int at = _vm.Selected is { } s ? _vm.Rules.IndexOf(s) + 1 : _vm.Rules.Count;
        _vm.Add(rule, at);
        _vm.Selected = rule;
        _vm.RefreshEnvironment();
        RuleList.ScrollIntoView(rule);
    }

    void Duplicate_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Selected is not { } s) return;
        var copy = s.Copy();
        _vm.Add(copy, _vm.Rules.IndexOf(s) + 1);
        _vm.Selected = copy;
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Selected is { } s) _vm.Remove(s);
    }

    void Up_Click(object sender, RoutedEventArgs e) { if (_vm.Selected is { } s) _vm.Move(s, -1); }
    void Down_Click(object sender, RoutedEventArgs e) { if (_vm.Selected is { } s) _vm.Move(s, 1); }

    void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm is not null && Nav.SelectedItem is ListBoxItem { Tag: string page }) _vm.Page = page;
    }

    // ---------- Rule editor ----------

    void WindowPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WindowPicker.SelectedItem is not WindowChoice choice) return;
        _vm.FillFrom(choice.Window);
        WindowPicker.SelectedItem = null;
    }

    void Refresh_Click(object sender, RoutedEventArgs e) => _vm.RefreshEnvironment();

    // ---------- Quick view ----------

    void QuickExcludePicker_DropDownOpened(object sender, EventArgs e) => _vm.RefreshEnvironment(); // the windows open now

    void QuickExcludePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (QuickExcludePicker.SelectedItem is not WindowChoice choice) return;
        _vm.AddQuickExclude(choice.Window);
        QuickExcludePicker.SelectedItem = null;
    }

    void QuickExcludeAdd_Click(object sender, RoutedEventArgs e) => _vm.AddQuickExclude();

    void QuickExcludeRemove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is QuickExcludeRow row) _vm.RemoveQuickExclude(row);
    }

    void QuickShortcuts_Click(object sender, RoutedEventArgs e) => _vm.Page = "switcher";

    // ---------- Saving ----------

    /// <summary>Validates and writes the file. Returns false (and says why) if it could not.</summary>
    public bool Save()
    {
        if (_vm.Validate() is { } problem)
        {
            if (problem.Rule is { } r) _vm.Selected = r;
            else _vm.Page = problem.Page;
            _vm.Status = "Not saved. " + problem.Message;
            return false;
        }
        var config = _vm.ToConfig();
        try
        {
            ConfigStore.Save(_configPath, config);
        }
        catch (Exception ex)
        {
            _vm.Status = "Not saved: " + ex.Message;
            return false;
        }
        _vm.IsDirty = false;
        _vm.Status = $"Saved at {DateTime.Now:HH:mm}. Your changes are in effect.";
        _onSaved(config);
        return true;
    }

    void Save_Click(object sender, RoutedEventArgs e) => Save();

    // ---------- Touchscreens (a Windows setting, changed straight away) ----------

    async void TouchApply_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TouchScreenRow row) return;
        var monitor = Monitors.GetAll().FirstOrDefault(m => m.DeviceName.Equals(row.Selected, StringComparison.OrdinalIgnoreCase));
        if (monitor is null) { row.Status = "That display isn't connected any more. Press Look again."; return; }
        row.Busy = true;
        row.Status = "Waiting for Windows' administrator prompt…";
        try
        {
            var (ok, message) = await Touch.TouchScreens.MapAsync(row.Screen, monitor);
            row.Status = message;
            if (ok) row.Current = monitor.DeviceName;
        }
        catch (Exception ex) { row.Status = "Not changed: " + ex.Message; }
        finally { row.Busy = false; }
    }

    void TouchRefresh_Click(object sender, RoutedEventArgs e) => _vm.RefreshTouchScreens();

    // ---------- Links ----------

    /// <summary>Says whether Windows gives links to Deskwise, and what is left to do.</summary>
    void UpdateLinkStatus()
    {
        var registered = Links.LinkOpener.RegisteredExe();
        bool here = Links.LinkOpener.IsRegisteredHere, isDefault = Links.LinkOpener.IsDefault;
        var browser = Links.LinkOpener.FindBrowser(_vm.ToConfig().LinkBrowser);
        string to = browser is null ? "No browser found to pass them to." : $"They are passed on to {System.IO.Path.GetFileName(browser)}.";
        LinkStatusText.Text =
            registered is null ? "Not set up: Windows gives links straight to your browser."
            : !here ? $"Set up for a different copy of Deskwise ({registered}). Set it up again to use this one."
            : isDefault ? $"On: Windows gives links to Deskwise. {to}"
            : "Set up, but not chosen yet. In Windows' default apps, pick Deskwise and set it for HTTP and HTTPS.";
        LinkSetupButton.Content = registered is not null && !here ? "Set up again for this copy" : "Set up Deskwise for links";
        LinkSetupButton.IsEnabled = !here;
        LinkRemoveButton.IsEnabled = registered is not null;
    }

    // ---------- Monitor names ----------

    /// <summary>A big label on each monitor for a few seconds: the name being given to it, its number and device.</summary>
    void IdentifyMonitors_Click(object sender, RoutedEventArgs e)
    {
        var shown = new List<Window>();
        foreach (var row in _vm.MonitorNames)
        {
            var m = row.Monitor;
            var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            panel.Children.Add(new TextBlock { Text = row.Name.Length > 0 ? row.Name : $"Monitor {m.Number}", FontSize = 64, FontWeight = FontWeights.SemiBold, Foreground = System.Windows.Media.Brushes.White, HorizontalAlignment = HorizontalAlignment.Center });
            panel.Children.Add(new TextBlock { Text = $"monitor {m.Number} · {m.ShortName} · {m.Bounds.Width}×{m.Bounds.Height}{(m.IsPrimary ? " · primary" : "")}", FontSize = 20, Foreground = System.Windows.Media.Brushes.Gainsboro, HorizontalAlignment = HorizontalAlignment.Center });
            var w = new Window
            {
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false, Topmost = true,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(235, 30, 30, 36)),
                Content = new Border { Padding = new Thickness(40, 24, 40, 24), Child = panel }, SizeToContent = SizeToContent.WidthAndHeight,
            };
            var hwnd = new System.Windows.Interop.WindowInteropHelper(w).EnsureHandle();
            Native.SetWindowPos(hwnd, IntPtr.Zero, m.WorkArea.Left + 40, m.WorkArea.Top + 40, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            w.Show();
            w.MouseLeftButtonUp += (_, _) => w.Close();
            shown.Add(w);
        }
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        timer.Tick += (_, _) => { timer.Stop(); foreach (var w in shown) w.Close(); };
        timer.Start();
    }

    // ---------- Appearance ----------

    void PickColour_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string property || _vm.GetType().GetProperty(property) is not { } prop) return;
        var swatch = (System.Windows.Media.SolidColorBrush)_vm.GetType().GetProperty(property.Replace("Look", "") + "Swatch")!.GetValue(_vm)!;
        using var dialog = new System.Windows.Forms.ColorDialog
        {
            FullOpen = true, AnyColor = true,
            Color = System.Drawing.Color.FromArgb(swatch.Color.R, swatch.Color.G, swatch.Color.B),
        };
        var owner = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (dialog.ShowDialog(new Win32Owner(owner)) != System.Windows.Forms.DialogResult.OK) return;
        var c = dialog.Color;
        prop.SetValue(_vm, $"#{c.R:X2}{c.G:X2}{c.B:X2}");
    }

    void ThemeColour_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string property) _vm.GetType().GetProperty(property)?.SetValue(_vm, "");
    }

    void WindowsAccent_Click(object sender, RoutedEventArgs e) => _vm.LookAccent = "windows";

    void ResetLook_Click(object sender, RoutedEventArgs e) => _vm.ResetAppearance();

    sealed class Win32Owner(IntPtr handle) : System.Windows.Forms.IWin32Window { public IntPtr Handle => handle; }

    void LinkRuleAdd_Click(object sender, RoutedEventArgs e) => _vm.AddLinkRule();

    void LinkRuleRemove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LinkRuleRow row) _vm.RemoveLinkRule(row);
    }

    void LinkSetup_Click(object sender, RoutedEventArgs e)
    {
        try { Links.LinkOpener.Register(); }
        catch (Exception ex) { MessageBox.Show(this, $"Could not set Deskwise up for links:\n\n{ex.Message}", "Deskwise"); }
        UpdateLinkStatus();
    }

    void LinkDefaults_Click(object sender, RoutedEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, $"Could not open Windows Settings:\n\n{ex.Message}", "Deskwise"); }
    }

    void LinkRemove_Click(object sender, RoutedEventArgs e)
    {
        string warn = Links.LinkOpener.IsDefault
            ? "Windows gives links to Deskwise now. After removing it, choose your browser again in Windows' default apps, or links won't open.\n\nRemove Deskwise as a link opener?"
            : "Remove Deskwise as a link opener?";
        if (MessageBox.Show(this, warn, "Deskwise", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        try { Links.LinkOpener.Unregister(); }
        catch (Exception ex) { MessageBox.Show(this, $"Could not remove it:\n\n{ex.Message}", "Deskwise"); }
        UpdateLinkStatus();
    }

    void TouchSetup_Click(object sender, RoutedEventArgs e)
    {
        try { Touch.TouchScreens.OpenWindowsSetup(); }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { /* the person said no */ }
        catch (Exception ex) { _vm.Status = "Couldn't open Windows' touch setup: " + ex.Message; }
    }

    void Revert_Click(object sender, RoutedEventArgs e)
    {
        var selected = _vm.Selected is { } s ? _vm.Rules.IndexOf(s) : -1;
        LoadFromDisk();
        if (selected >= 0 && selected < _vm.Rules.Count) _vm.Selected = _vm.Rules[selected];
        _vm.Status = "Reverted to the saved settings.";
    }

    void OpenJson_Click(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(_configPath)) return;
        Process.Start(new ProcessStartInfo(_configPath) { UseShellExecute = true });
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!_vm.IsDirty) return;
        var answer = MessageBox.Show(this, "Save your changes?", "Deskwise",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel || (answer == MessageBoxResult.Yes && !Save()))
            e.Cancel = true;
    }
}
