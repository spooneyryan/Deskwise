using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Deskwise.Core.Interop;
using Deskwise.Core.Rules;
using Deskwise.Core.Windowing;

namespace Deskwise.Editor;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        OnChanged(name);
        return true;
    }
    protected virtual void OnChanged(string? property) { }
}

/// <summary>A choice in a drop-down: what the person sees, and what goes in the config.</summary>
public sealed class Option(string label, string value) : INotifyPropertyChanged
{
    string _label = label;
    /// <summary>Changes when a monitor is renamed; the drop-downs showing it follow.</summary>
    public string Label { get => _label; set { if (_label == value) return; _label = value; PropertyChanged?.Invoke(this, new(nameof(Label))); } }
    public string Value { get; } = value;
    public event PropertyChangedEventHandler? PropertyChanged;
    public override string ToString() => Label;
}

/// <summary>A connected monitor and the name you're giving it.</summary>
public sealed class MonitorNameRow : Observable
{
    string _name = "";
    public required MonitorInfo Monitor { get; init; }
    public required string Label { get; init; }
    public string Name { get => _name; set => Set(ref _name, (value ?? "").Trim()); }
    public event Action? Changed;
    protected override void OnChanged(string? p) => Changed?.Invoke();
}

public sealed record WindowChoice(string Label, WindowInfo Window)
{
    public override string ToString() => Label;
}

public sealed class MonitorToggle : Observable
{
    bool _isChecked;
    string _label = "";
    public required string Label { get => _label; set { _label = value; Raise(); } }
    /// <summary>The label without the monitor's name, which is put in front of it.</summary>
    public string Details { get; init; } = "";
    public required string Value { get; init; }
    public bool IsChecked { get => _isChecked; set => Set(ref _isChecked, value); }
    public event Action? Changed;
    protected override void OnChanged(string? p) => Changed?.Invoke();
}

public sealed class NotConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type t, object p, System.Globalization.CultureInfo c) => value is not true;
    public object ConvertBack(object value, Type t, object p, System.Globalization.CultureInfo c) => value is not true;
}

/// <summary>How one switcher group looks: its size and style.</summary>
public sealed class GroupLookRow : Observable
{
    string _scale = "1", _style = "previews", _show = "0";
    public required string Name { get; init; }
    public string Scale { get => _scale; set { if (value is not null) Set(ref _scale, value); } }
    public string Style { get => _style; set { if (value is not null) Set(ref _style, value); } }
    public ObservableCollection<Option> ScaleOptions { get; } = new(
        Deskwise.Switcher.WindowSwitcher.GroupSizes.Select(g => new Option(g.Label, Format(g.Scale))));
    static readonly IReadOnlyList<Option> Styles = [new Option("With live previews", "previews"), new Option("As text: icon and title only", "text")];
    public IReadOnlyList<Option> StyleOptions => Styles;
    /// <summary>How many of the group's most recent windows show before its "Show all" button; "0" for all.</summary>
    public string Show { get => _show; set { if (value is not null) Set(ref _show, value); } }
    public ObservableCollection<Option> ShowOptions { get; } = new(
        new[] { new Option("All its windows", "0") }.Concat(
            Deskwise.Switcher.WindowSwitcher.GroupLimits.Select(n => new Option($"The {n} most recent", n.ToString()))));
    public event Action? Changed;
    protected override void OnChanged(string? p) => Changed?.Invoke();

    public static string Format(double scale) => scale.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    public static GroupLookRow From(string name, GroupLook look)
    {
        var row = new GroupLookRow { Name = name };
        string scale = Format(look.SafeScale);
        if (!row.ScaleOptions.Any(o => o.Value == scale)) row.ScaleOptions.Add(new Option($"{scale}× (from the config file)", scale));
        row.Scale = scale;
        row.Style = look.TextOnly ? "text" : "previews";
        string show = look.Limit.ToString();
        if (!row.ShowOptions.Any(o => o.Value == show)) row.ShowOptions.Add(new Option($"The {show} most recent", show));
        row.Show = show;
        return row;
    }

    public GroupLook ToLook() => new()
    {
        Scale = double.Parse(Scale, System.Globalization.CultureInfo.InvariantCulture),
        Style = Style,
        Show = int.Parse(Show),
    };
}

/// <summary>A touchscreen, the display its touches go to now, and the one picked for them.</summary>
public sealed class TouchScreenRow : Observable
{
    string _selected = "", _current = "", _status = "";
    bool _busy;
    public required Touch.TouchScreen Screen { get; init; }
    public required string Label { get; init; }
    public required IReadOnlyList<Option> MonitorOptions { get; init; }
    /// <summary>The GDI name (\\.\DISPLAY2) of the picked display.</summary>
    public string Selected { get => _selected; set { if (value is not null && Set(ref _selected, value)) Raise(nameof(CanApply)); } }
    public string Current { get => _current; set { if (Set(ref _current, value)) Raise(nameof(CanApply)); } }
    public string Status { get => _status; set => Set(ref _status, value); }
    public bool Busy { get => _busy; set { if (Set(ref _busy, value)) Raise(nameof(CanApply)); } }
    public bool CanApply => !_busy && _selected.Length > 0 && !_selected.Equals(_current, StringComparison.OrdinalIgnoreCase);
}

/// <summary>One link rule as the editor shows it: a site, and the browser, profile and monitor its links go to.</summary>
public sealed class LinkRuleRow : Observable
{
    string _match = "", _browser = "", _profile = "", _monitor = "";
    public required ObservableCollection<Option> BrowserOptions { get; init; }
    public required ObservableCollection<Option> MonitorOptions { get; init; }
    public ObservableCollection<Option> ProfileOptions { get; } = new();
    /// <summary>The browser used when the rule names none, to list its profiles.</summary>
    public string? UsualBrowser { get; init; }
    public event Action? Changed;
    protected override void OnChanged(string? p) => Changed?.Invoke();

    public string Match { get => _match; set => Set(ref _match, (value ?? "").Trim()); }
    public string Browser { get => _browser; set { if (value is not null && Set(ref _browser, value)) FillProfiles(); } }
    public string Profile { get => _profile; set { if (value is not null) Set(ref _profile, value); } }
    public string Monitor { get => _monitor; set { if (value is not null) Set(ref _monitor, value); } }

    public void FillProfiles()
    {
        string keep = _profile;
        ProfileOptions.Clear();
        ProfileOptions.Add(new Option("Any profile", ""));
        var path = _browser.Length > 0 ? Links.LinkOpener.ResolveBrowser(_browser) : UsualBrowser;
        foreach (var (folder, name) in Links.LinkOpener.Profiles(path))
            ProfileOptions.Add(new Option(name.Equals(folder, StringComparison.OrdinalIgnoreCase) ? name : $"{name}  ({folder})", folder));
        if (!ProfileOptions.Any(o => o.Value.Equals(keep, StringComparison.OrdinalIgnoreCase))) ProfileOptions.Add(new Option($"{keep} (not found)", keep));
        _profile = ProfileOptions.First(o => o.Value.Equals(keep, StringComparison.OrdinalIgnoreCase)).Value;
        Raise(nameof(Profile));
    }

    public LinkRule ToRule() => new()
    {
        Match = Match, Browser = Browser.Length > 0 ? Browser : null,
        Profile = Profile.Length > 0 ? Profile : null, Monitor = Monitor.Length > 0 ? Monitor : null,
    };
}

/// <summary>Windows the quick view leaves out: an app, or only its windows with a certain title.</summary>
public sealed class QuickExcludeRow : Observable
{
    string _process = "", _title = "";
    WindowMatch _other = new();
    public string Process { get => _process; set => Set(ref _process, (value ?? "").Trim()); }
    public string Title { get => _title; set { if (Set(ref _title, value ?? "")) Raise(nameof(Error)); } }
    /// <summary>What else a hand-written entry matches on, which the page only shows.</summary>
    public string Other => _other.IsEmpty ? "" : $"Also from the config file: {_other}";
    public string? Error => RuleViewModel.RegexError(Title);
    public bool IsEmpty => Process.Length + Title.Length == 0 && _other.IsEmpty;
    public event Action? Changed;
    protected override void OnChanged(string? p) => Changed?.Invoke();

    public static QuickExcludeRow From(WindowMatch m) => new()
    {
        _process = m.Process ?? "", _title = m.Title ?? "",
        _other = new WindowMatch { Class = m.Class, AppId = m.AppId, Path = m.Path },
    };

    public WindowMatch ToMatch() => new()
    {
        Process = Process.Length > 0 ? Process : null, Title = Title.Length > 0 ? Title : null,
        Class = _other.Class, AppId = _other.AppId, Path = _other.Path,
    };
}

/// <summary>One rule as the editor shows it. Empty strings mean "not set".</summary>
public sealed class RuleViewModel : Observable
{
    string _name = "", _process = "", _title = "", _class = "", _appId = "", _path = "",
           _desktop = "", _monitor = "", _group = "", _position = "";
    bool _enabled = true, _enforce, _follow, _hide;

    public event Action? Changed;

    public string Name { get => _name; set => Set(ref _name, value); }
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public string Process { get => _process; set => Set(ref _process, value.Trim()); }
    public string Title { get => _title; set => Set(ref _title, value); }
    public string Class { get => _class; set => Set(ref _class, value.Trim()); }
    public string AppId { get => _appId; set => Set(ref _appId, value); }
    public string Path { get => _path; set => Set(ref _path, value.Trim()); }
    public string Desktop { get => _desktop; set => Set(ref _desktop, value ?? ""); }
    public string Monitor { get => _monitor; set => Set(ref _monitor, value ?? ""); }
    /// <summary>Its size and place on the monitor: "" (left alone), "maximized", "left"… or "x,y,w,h" in percent.</summary>
    public string Position { get => _position; set => Set(ref _position, value ?? ""); }
    public bool Enforce { get => _enforce; set => Set(ref _enforce, value); }
    public bool Follow { get => _follow; set => Set(ref _follow, value); }
    public string Group { get => _group; set => Set(ref _group, value ?? ""); }
    public bool Hide { get => _hide; set => Set(ref _hide, value); }

    protected override void OnChanged(string? property)
    {
        Raise(nameof(DisplayName));
        Raise(nameof(Summary));
        Raise(nameof(TitleError));
        Raise(nameof(AppIdError));
        Raise(nameof(MatchError));
        Changed?.Invoke();
    }

    public bool HasMatch => Process.Length + Title.Length + Class.Length + AppId.Length + Path.Length > 0;

    public string? TitleError => RegexError(Title);
    public string? AppIdError => RegexError(AppId);
    public string? MatchError => HasMatch ? null : "Fill in at least one field, or the rule matches nothing.";
    public bool IsValid => HasMatch && TitleError is null && AppIdError is null;

    internal static string? RegexError(string pattern)
    {
        if (pattern.Length == 0) return null;
        try { _ = new Regex(pattern); return null; }
        catch (ArgumentException e) { return "Not a valid pattern: " + e.Message.Split('\n')[0]; }
    }

    public string MatchSummary
    {
        get
        {
            var parts = new List<string>();
            if (Process.Length > 0) parts.Add(Process);
            if (Title.Length > 0) parts.Add($"title “{Title}”");
            if (Class.Length > 0) parts.Add($"class {Class}");
            if (AppId.Length > 0) parts.Add($"app id “{AppId}”");
            if (Path.Length > 0) parts.Add(System.IO.Path.GetFileName(Path));
            return string.Join(" · ", parts);
        }
    }

    public string DisplayName => Name.Length > 0 ? Name : MatchSummary.Length > 0 ? MatchSummary : "New rule";

    public string Summary
    {
        get
        {
            var actions = new List<string>();
            if (Desktop.Length > 0) actions.Add(Desktop.Equals("all", StringComparison.OrdinalIgnoreCase) ? "all desktops" : $"desktop {Desktop}");
            if (Monitor.Length > 0) actions.Add($"monitor {Monitor}");
            if (Position.Length > 0) actions.Add(Position);
            if (Enforce) actions.Add("enforced");
            if (Group.Length > 0) actions.Add($"group {Group}");
            if (Hide) actions.Add("hidden in switcher");
            var what = actions.Count > 0 ? string.Join(", ", actions) : "does nothing yet";
            return Name.Length > 0 && MatchSummary.Length > 0 ? $"{MatchSummary} → {what}" : $"→ {what}";
        }
    }

    public WindowMatch ToMatch() => new()
    {
        Process = NullIfEmpty(Process), Title = NullIfEmpty(Title), Class = NullIfEmpty(Class),
        AppId = NullIfEmpty(AppId), Path = NullIfEmpty(Path),
    };

    public Rule ToRule() => new()
    {
        Name = NullIfEmpty(Name.Trim()),
        Disabled = !Enabled,
        Match = ToMatch(),
        Desktop = NullIfEmpty(Desktop),
        Monitor = NullIfEmpty(Monitor),
        Position = NullIfEmpty(Position),
        Enforce = Enforce,
        Follow = Follow,
        Group = NullIfEmpty(Group.Trim()),
        Hide = Hide ? true : null,
    };

    public static RuleViewModel From(Rule r) => new()
    {
        _name = r.Name ?? "", _enabled = !r.Disabled,
        _process = r.Match.Process ?? "", _title = r.Match.Title ?? "", _class = r.Match.Class ?? "",
        _appId = r.Match.AppId ?? "", _path = r.Match.Path ?? "",
        _desktop = r.Desktop ?? "", _monitor = r.Monitor ?? "", _position = r.Position?.Trim() ?? "", _enforce = r.Enforce, _follow = r.Follow,
        _group = r.Group ?? "", _hide = r.Hide ?? false,
    };

    public RuleViewModel Copy()
    {
        var copy = From(ToRule());
        copy._name = Name.Length > 0 ? Name + " (copy)" : "";
        return copy;
    }

    static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;
}

public sealed class EditorViewModel : Observable
{
    readonly VirtualDesktopService _vd;
    RuleViewModel? _selected;
    bool _isDirty, _switcherEnabled, _allDesktops, _thumbnails, _applyOnStartup, _createMissing, _monitorSections;
    string _hotkey = "", _groupBy = "rule", _status = "", _matchCount = "", _switcherMonitors = "one", _showOn = "cursor";
    List<WindowInfo> _openWindows = new();

    public EditorViewModel(VirtualDesktopService vd) => _vd = vd;

    public ObservableCollection<RuleViewModel> Rules { get; } = new();
    public ObservableCollection<Option> DesktopOptions { get; } = new();
    public ObservableCollection<Option> MonitorOptions { get; } = new();
    public ObservableCollection<string> GroupOptions { get; } = new();
    public ObservableCollection<WindowChoice> OpenWindows { get; } = new();
    public ObservableCollection<string> MatchPreview { get; } = new();
    public ObservableCollection<MonitorToggle> StickyMonitors { get; } = new();
    public IReadOnlyList<Option> GroupByOptions { get; } = new[]
    {
        new Option("Rule groups (ungrouped windows together)", "rule"),
        new Option("App", "app"),
        new Option("Desktop", "desktop"),
        new Option("No groups", "none"),
    };

    public RuleViewModel? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            if (value is not null)
            {
                EnsureOption(DesktopOptions, value.Desktop, v => $"{v} (not found)");
                EnsureOption(MonitorOptions, value.Monitor, v => $"{v} (not found)");
                EnsureOption(PositionOptions, value.Position, v => Placement.IsValid(v) ? $"{v} (percent: left, top, width, height)" : $"{v} (not understood)");
                Page = "rules";
            }
            Raise(nameof(HasSelection));
            UpdatePreview();
        }
    }

    public bool HasSelection => _selected is not null;
    string _page = "rules";
    /// <summary>The page showing: "rules", "switcher", "quick", "desktops", "monitors" or "advanced".</summary>
    public string Page { get => _page; set => Set(ref _page, value); }
    public bool IsDirty { get => _isDirty; set => Set(ref _isDirty, value); }
    public string Status { get => _status; set => Set(ref _status, value); }
    public string MatchCount { get => _matchCount; set => Set(ref _matchCount, value); }

    public bool SwitcherEnabled { get => _switcherEnabled; set => Set(ref _switcherEnabled, value); }
    public string Hotkey { get => _hotkey; set { if (Set(ref _hotkey, value)) Raise(nameof(HotkeyError)); } }
    public string GroupBy { get => _groupBy; set => Set(ref _groupBy, value); }
    public bool AllDesktops { get => _allDesktops; set => Set(ref _allDesktops, value); }
    public bool Thumbnails { get => _thumbnails; set => Set(ref _thumbnails, value); }
    public string SwitcherMonitors { get => _switcherMonitors; set { if (Set(ref _switcherMonitors, value)) Raise(nameof(SectionsApply)); } }
    // A null comes from the drop-down while its list is being refilled; ignore it.
    public string ShowOn { get => _showOn; set { if (value is not null) Set(ref _showOn, value); } }
    public bool MonitorSections { get => _monitorSections; set => Set(ref _monitorSections, value); }
    /// <summary>Monitor sections only apply when everything is in one switcher.</summary>
    public bool SectionsApply => _switcherMonitors == "one";
    public ObservableCollection<Option> ShowOnOptions { get; } = new();
    public IReadOnlyList<Option> SwitcherMonitorOptions { get; } = new[]
    {
        new Option("All windows in one switcher", "one"),
        new Option("A switcher on each monitor, with that monitor's windows", "each"),
    };
    public bool ApplyOnStartup { get => _applyOnStartup; set => Set(ref _applyOnStartup, value); }
    public bool CreateMissingDesktops { get => _createMissing; set => Set(ref _createMissing, value); }
    bool _instantSwitch;
    public bool InstantDesktopSwitch { get => _instantSwitch; set => Set(ref _instantSwitch, value); }
    string _newWindowsOn = "";
    /// <summary>Where new windows open: "" (wherever the app puts them), "primary", "mouse" or a monitor number.</summary>
    public string NewWindowsOn
    {
        get => _newWindowsOn;
        set { if (value is not null && Set(ref _newWindowsOn, value)) Raise(nameof(NewWindowsMoved)); }
    }
    public bool NewWindowsMoved => _newWindowsOn.Length > 0;
    string _linksOn = "";
    string? _linkBrowser;
    /// <summary>Where links open: "" (the same as new windows), "off" (the browser decides), "primary", "mouse" or a monitor number.</summary>
    public string LinksOn { get => _linksOn; set { if (value is not null) Set(ref _linksOn, value); } }
    public ObservableCollection<Option> LinksOptions { get; } = new();
    public ObservableCollection<Option> NewWindowsOptions { get; } = new();
    bool _newWindowsStartup;
    public bool NewWindowsIncludeStartup { get => _newWindowsStartup; set => Set(ref _newWindowsStartup, value); }
    string _altTabOpens = "alttab", _winTabOpens = "full";
    /// <summary>What Alt+Tab opens: "alttab" (Windows' own), "taskview", "quick" or "full".</summary>
    public string AltTabOpens { get => _altTabOpens; set { if (value is not null && Set(ref _altTabOpens, value)) Raise(nameof(QuickUnused)); } }
    /// <summary>What Win+Tab opens: "taskview" (Windows' own), "alttab", "quick" or "full".</summary>
    public string WinTabOpens { get => _winTabOpens; set { if (value is not null && Set(ref _winTabOpens, value)) Raise(nameof(QuickUnused)); } }

    // ---------- Quick view ----------

    /// <summary>Neither shortcut opens the quick view, so its page's settings change nothing yet.</summary>
    public bool QuickUnused => AltTabOpens != "quick" && WinTabOpens != "quick";
    bool _quickAllDesktops, _quickActiveMonitor, _quickSkipMinimized;
    double _quickWidth = 85, _quickSize = 80;
    string _quickShow = "0", _quickStyle = "";
    public bool QuickAllDesktops { get => _quickAllDesktops; set => Set(ref _quickAllDesktops, value); }
    public bool QuickActiveMonitor { get => _quickActiveMonitor; set => Set(ref _quickActiveMonitor, value); }
    public bool QuickSkipMinimized { get => _quickSkipMinimized; set => Set(ref _quickSkipMinimized, value); }
    /// <summary>The widest it gets, in percent of the monitor.</summary>
    public double QuickWidth { get => _quickWidth; set { if (Set(ref _quickWidth, value)) Raise(nameof(QuickWidthText)); } }
    public string QuickWidthText => $"{QuickWidth:0.#}% of the monitor";
    /// <summary>Card size, in percent of the full view's normal cards.</summary>
    public double QuickSize { get => _quickSize; set { if (Set(ref _quickSize, value)) Raise(nameof(QuickSizeText)); } }
    public string QuickSizeText => $"{QuickSize:0.#}%";
    /// <summary>How many windows it lists; "0" for all.</summary>
    public string QuickShow { get => _quickShow; set { if (value is not null) Set(ref _quickShow, value); } }
    public ObservableCollection<Option> QuickShowOptions { get; } = new(new[] { new Option("All of them", "0") }.Concat(
        new[] { 3, 4, 5, 6, 7, 8, 9, 10, 12, 15, 20, 30 }.Select(n => new Option($"The {n} most recent", n.ToString()))));
    public string QuickStyle { get => _quickStyle; set { if (value is not null) Set(ref _quickStyle, value); } }
    public IReadOnlyList<Option> QuickStyleOptions { get; } =
    [
        new("The same as the full view", ""), new("Live previews", "previews"),
        new("App icons", "icons"), new("Text: small icon and title only", "text"),
    ];
    public ObservableCollection<QuickExcludeRow> QuickExcludes { get; } = new();

    void AddQuickExclude(QuickExcludeRow row)
    {
        row.Changed += () => IsDirty = true;
        QuickExcludes.Add(row);
        IsDirty = true;
    }
    public void AddQuickExclude() => AddQuickExclude(new QuickExcludeRow());
    /// <summary>Leaves this window's app out, unless it already is.</summary>
    public void AddQuickExclude(WindowInfo w)
    {
        var match = w.ProcessName.Length > 0 ? new WindowMatch { Process = w.ProcessName } : new WindowMatch { Class = w.ClassName };
        var row = QuickExcludeRow.From(match);
        if (!QuickExcludes.Any(r => r.ToMatch().ToString().Equals(match.ToString(), StringComparison.OrdinalIgnoreCase))) AddQuickExclude(row);
    }
    public void RemoveQuickExclude(QuickExcludeRow row) { if (QuickExcludes.Remove(row)) IsDirty = true; }

    void LoadQuickView(QuickViewSettings q)
    {
        QuickWidth = q.SafeWidth;
        QuickSize = Math.Round(q.SafeSize * 100, 1);
        EnsureOption(QuickShowOptions, q.Limit.ToString(), v => $"The {v} most recent");
        QuickShow = q.Limit.ToString();
        QuickStyle = q.SafeStyle ?? "";
        QuickAllDesktops = q.AllDesktops;
        QuickActiveMonitor = q.ActiveMonitor;
        QuickSkipMinimized = q.SkipMinimized;
        QuickExcludes.Clear();
        foreach (var m in q.Exclude ?? []) AddQuickExclude(QuickExcludeRow.From(m));
    }

    QuickViewSettings? ToQuickView()
    {
        var q = new QuickViewSettings
        {
            Width = QuickWidth, Size = Math.Round(QuickSize / 100, 3), Show = int.Parse(QuickShow), Style = QuickStyle.Length > 0 ? QuickStyle : null,
            AllDesktops = QuickAllDesktops, ActiveMonitor = QuickActiveMonitor, SkipMinimized = QuickSkipMinimized,
            Exclude = QuickExcludes.Where(r => !r.IsEmpty).Select(r => r.ToMatch()).ToList() is { Count: > 0 } list ? list : null,
        };
        return q.IsDefault ? null : q;
    }

    public IReadOnlyList<Option> AltTabOptions { get; } =
    [
        new("Windows' Alt+Tab (as usual)", "alttab"), new("Deskwise quick view", "quick"),
        new("Deskwise full view", "full"), new("Windows' Task View", "taskview"),
    ];
    public IReadOnlyList<Option> WinTabOptions { get; } =
    [
        new("Windows' Task View (as usual)", "taskview"), new("Deskwise quick view", "quick"),
        new("Deskwise full view", "full"), new("Windows' Alt+Tab, staying open", "alttab"),
    ];

    public ObservableCollection<Option> PositionOptions { get; } = new(
        new[] { new Option("Leave its size and place", "") }.Concat(Placement.Presets.Select(p => new Option(p.Label, p.Value))));

    string _desktopSwitchKeys = "", _desktopMoveKeys = "";
    bool _desktopMoveFollows, _restoreLayout;
    /// <summary>The modifier keys that, with 1 to 9, switch desktop; "" for off.</summary>
    public string DesktopSwitchKeys { get => _desktopSwitchKeys; set { if (value is not null) Set(ref _desktopSwitchKeys, value); } }
    /// <summary>The modifier keys that, with 1 to 9, send the window in front to that desktop; "" for off.</summary>
    public string DesktopMoveKeys { get => _desktopMoveKeys; set { if (value is not null) Set(ref _desktopMoveKeys, value); } }
    public bool DesktopMoveFollows { get => _desktopMoveFollows; set => Set(ref _desktopMoveFollows, value); }
    public ObservableCollection<Option> DesktopKeyOptions { get; } = new(new[] { new Option("Off", "") }.Concat(
        new[] { "Ctrl+Win", "Alt+Win", "Ctrl+Alt", "Ctrl+Win+Shift", "Alt+Win+Shift", "Ctrl+Alt+Shift", "Alt+Shift" }
            .Select(k => new Option(k.Replace("+", " + ") + " + 1 to 9", k))));
    public bool RestoreLayout { get => _restoreLayout; set => Set(ref _restoreLayout, value); }

    public ObservableCollection<LinkRuleRow> LinkRules { get; } = new();
    public ObservableCollection<Option> LinkBrowserOptions { get; } = new();
    public ObservableCollection<Option> LinkMonitorOptions { get; } = new();

    public LinkRuleRow AddLinkRule(LinkRule? rule = null)
    {
        EnsureOption(LinkBrowserOptions, rule?.Browser ?? "", v => v);
        EnsureOption(LinkMonitorOptions, rule?.Monitor?.Trim() ?? "", v => $"{v} (not found)");
        var row = new LinkRuleRow { BrowserOptions = LinkBrowserOptions, MonitorOptions = LinkMonitorOptions, UsualBrowser = Links.LinkOpener.FindBrowser(_linkBrowser) };
        row.Match = rule?.Match ?? "";
        row.Profile = rule?.Profile?.Trim() ?? "";
        row.Browser = LinkBrowserOptions.First(o => o.Value.Equals(rule?.Browser ?? "", StringComparison.OrdinalIgnoreCase)).Value;
        row.Monitor = LinkMonitorOptions.First(o => o.Value.Equals(rule?.Monitor?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)).Value;
        row.FillProfiles();
        row.Changed += () => IsDirty = true;
        LinkRules.Add(row);
        if (rule is null) IsDirty = true;
        return row;
    }

    public void RemoveLinkRule(LinkRuleRow row) { if (LinkRules.Remove(row)) IsDirty = true; }

    // ---------- Monitor names ----------

    public ObservableCollection<MonitorNameRow> MonitorNames { get; } = new();
    /// <summary>Names of monitors that aren't connected now, kept as they are.</summary>
    Dictionary<string, string> _otherNames = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The devices in the order the config file had them, so saving doesn't reorder it.</summary>
    List<string> _nameOrder = [];

    void LoadMonitorNames(Dictionary<string, string>? names)
    {
        MonitorNames.Clear();
        var given = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (device, name) in names ?? new()) given[device.Trim().TrimStart('\\', '.')] = name;
        _nameOrder = given.Keys.ToList();
        var monitors = Monitors.GetAll();
        foreach (var m in monitors)
        {
            var row = new MonitorNameRow { Monitor = m, Label = $"{m.Describe(null)}  ({m.ShortName})" };
            row.Name = given.GetValueOrDefault(m.ShortName) ?? "";
            row.Changed += () => { IsDirty = true; RelabelMonitors(); Raise(nameof(MonitorNameError)); };
            MonitorNames.Add(row);
        }
        _otherNames = given.Where(g => !monitors.Any(m => m.ShortName.Equals(g.Key, StringComparison.OrdinalIgnoreCase)))
            .ToDictionary(g => g.Key, g => g.Value, StringComparer.OrdinalIgnoreCase);
        RelabelMonitors();
    }

    /// <summary>The name being given to this monitor here (saved or not).</summary>
    string? NameFor(MonitorInfo m) =>
        MonitorNames.FirstOrDefault(r => r.Monitor.ShortName == m.ShortName) is { Name.Length: > 0 } row ? row.Name : MonitorNames.Count == 0 ? m.Name : null;
    string Describe(MonitorInfo m) => m.Describe(NameFor(m));
    string DisplayTitle(MonitorInfo m) => NameFor(m) ?? $"monitor {m.Number}";

    /// <summary>Puts the names in front of every monitor in the page's lists.</summary>
    void RelabelMonitors()
    {
        var monitors = Monitors.GetAll();
        foreach (var list in new[] { MonitorOptions, ShowOnOptions, LinksOptions, NewWindowsOptions, LinkMonitorOptions })
            foreach (var o in list)
                if (int.TryParse(o.Value, out int n) && monitors.FirstOrDefault(m => m.Number == n) is { } m) o.Label = Describe(m);
        foreach (var t in StickyMonitors)
            if (int.TryParse(t.Value, out int n) && monitors.FirstOrDefault(m => m.Number == n) is { } m) t.Label = Describe(m) + t.Details;
        foreach (var row in TouchScreens)
            foreach (var o in row.MonitorOptions)
                if (monitors.FirstOrDefault(m => m.DeviceName.Equals(o.Value, StringComparison.OrdinalIgnoreCase)) is { } m) o.Label = $"{Describe(m)}  ({m.ShortName})";
    }

    Dictionary<string, string>? NamesToSave()
    {
        var now = new Dictionary<string, string>(_otherNames, StringComparer.OrdinalIgnoreCase);
        foreach (var r in MonitorNames) { if (r.Name.Length > 0) now[r.Monitor.ShortName] = r.Name; else now.Remove(r.Monitor.ShortName); }
        var all = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in _nameOrder.Concat(now.Keys))
            if (now.TryGetValue(device, out var name)) all.TryAdd(device, name);
        return all.Count > 0 ? all : null;
    }

    public string? MonitorNameError
    {
        get
        {
            var names = MonitorNames.Where(r => r.Name.Length > 0).Select(r => r.Name).ToList();
            foreach (var n in names)
            {
                if (int.TryParse(n, out _)) return $"“{n}”: a name can't be just a number, which already means a monitor's number.";
                if (Monitors.Reserved.Contains(n, StringComparer.OrdinalIgnoreCase)) return $"“{n}” already means something where a monitor is picked; choose another name.";
                if (n.StartsWith("DISPLAY", StringComparison.OrdinalIgnoreCase)) return $"“{n}” looks like a device name; choose another name.";
            }
            if (names.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } dup) return $"Two monitors are called “{dup.Key}”.";
            return null;
        }
    }

    // ---------- Appearance ----------

    string _lookTheme = "dark", _lookAccent = "", _lookBackground = "", _lookCards = "", _lookText = "", _lookCorners = "8";
    double _lookSeeThrough = 100, _lookBlurAmount = 30;
    bool _lookBlur = true;
    public IReadOnlyList<Option> ThemeOptions { get; } = Deskwise.Switcher.SwitcherTheme.Themes.Select(t => new Option(t.Label, t.Value)).ToList();
    public ObservableCollection<Option> CornerOptions { get; } = new(
        Deskwise.Switcher.SwitcherTheme.CornerChoices.Select(c => new Option(c.Label, GroupLookRow.Format(c.Radius))));
    public string LookTheme { get => _lookTheme; set { if (value is not null && Set(ref _lookTheme, value)) LookChanged(); } }
    /// <summary>"" for the theme's, "windows" for Windows' accent colour, or a colour.</summary>
    public string LookAccent { get => _lookAccent; set { if (Set(ref _lookAccent, (value ?? "").Trim())) LookChanged(); } }
    public string LookBackground { get => _lookBackground; set { if (Set(ref _lookBackground, (value ?? "").Trim())) LookChanged(); } }
    public string LookCards { get => _lookCards; set { if (Set(ref _lookCards, (value ?? "").Trim())) LookChanged(); } }
    public string LookText { get => _lookText; set { if (Set(ref _lookText, (value ?? "").Trim())) LookChanged(); } }
    /// <summary>How solid the background is, in percent (30 to 100).</summary>
    public double LookSeeThrough { get => _lookSeeThrough; set { if (Set(ref _lookSeeThrough, Math.Round(Math.Clamp(value, 30, 100)))) LookChanged(); } }
    public bool LookBlur { get => _lookBlur; set { if (Set(ref _lookBlur, value)) LookChanged(); } }
    /// <summary>How far the blur reaches, in pixels (2 to 60).</summary>
    public double LookBlurAmount { get => _lookBlurAmount; set { if (Set(ref _lookBlurAmount, Math.Round(Math.Clamp(value, 2, 60)))) LookChanged(); } }
    public string LookCorners { get => _lookCorners; set { if (value is not null && Set(ref _lookCorners, value)) LookChanged(); } }

    public SwitcherAppearance? ToAppearance()
    {
        static string? Colour(string s) => s.Length == 0 ? null : s.Equals("windows", StringComparison.OrdinalIgnoreCase) ? "windows"
            : Deskwise.Switcher.SwitcherTheme.Parse(s) is { } c ? Deskwise.Switcher.SwitcherTheme.Hex(c) : s;
        var a = new SwitcherAppearance
        {
            Theme = LookTheme == "dark" ? null : LookTheme,
            Accent = Colour(LookAccent), Background = Colour(LookBackground), Cards = Colour(LookCards), Text = Colour(LookText),
            Opacity = LookSeeThrough / 100, Blur = LookBlur, BlurAmount = LookBlurAmount,
            Corners = double.TryParse(LookCorners, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var r) ? r : 8,
        };
        return a.IsDefault ? null : a;
    }

    void LoadAppearance(SwitcherAppearance? a)
    {
        var theme = (a?.Theme ?? "dark").Trim().ToLowerInvariant();
        _lookTheme = ThemeOptions.Any(o => o.Value == theme) ? theme : "dark";
        _lookAccent = a?.Accent?.Trim() ?? "";
        _lookBackground = a?.Background?.Trim() ?? "";
        _lookCards = a?.Cards?.Trim() ?? "";
        _lookText = a?.Text?.Trim() ?? "";
        _lookSeeThrough = Math.Round((a?.SafeOpacity ?? 1) * 100);
        _lookBlur = a?.Blur ?? true;
        _lookBlurAmount = Math.Round(a?.SafeBlurAmount ?? 30);
        string corners = GroupLookRow.Format(a?.SafeCorners ?? 8);
        if (!CornerOptions.Any(o => o.Value == corners)) CornerOptions.Add(new Option($"{corners} (from the config file)", corners));
        _lookCorners = corners;
        foreach (var p in new[] { nameof(LookTheme), nameof(LookAccent), nameof(LookBackground), nameof(LookCards), nameof(LookText),
                                   nameof(LookSeeThrough), nameof(LookBlur), nameof(LookBlurAmount), nameof(LookCorners) }) Raise(p);
        LookChanged();
    }

    /// <summary>A colour field that isn't a colour, for the message under the fields; null when all are fine.</summary>
    public string? LookError
    {
        get
        {
            foreach (var (name, value) in new[] { ("Accent", LookAccent), ("Background", LookBackground), ("Cards", LookCards), ("Text", LookText) })
                if (value.Length > 0 && !(name == "Accent" && value.Equals("windows", StringComparison.OrdinalIgnoreCase))
                    && Deskwise.Switcher.SwitcherTheme.Parse(value) is null)
                    return $"{name}: “{value}” isn't a colour. Use #RRGGBB, such as #3A7BD5, or a name such as teal.";
            return null;
        }
    }

    Deskwise.Switcher.SwitcherPalette LookPalette => Deskwise.Switcher.SwitcherTheme.Compute(ToAppearance());
    static System.Windows.Media.SolidColorBrush B(System.Windows.Media.Color c, double alpha = 1) =>
        new(System.Windows.Media.Color.FromArgb((byte)Math.Round(255 * alpha), c.R, c.G, c.B));
    public System.Windows.Media.Brush AccentSwatch => B(LookPalette.Accent);
    public System.Windows.Media.Brush BackgroundSwatch => B(LookPalette.Background);
    public System.Windows.Media.Brush CardsSwatch => B(LookPalette.Card);
    public System.Windows.Media.Brush TextSwatch => B(LookPalette.Text);
    public System.Windows.Media.Brush PreviewBackground => B(LookPalette.Background, LookPalette.SeeThrough);
    public System.Windows.Media.Brush PreviewCard => B(LookPalette.Card, LookPalette.SeeThrough + (1 - LookPalette.SeeThrough) * 0.5);
    public System.Windows.Media.Brush PreviewInner => B(LookPalette.Preview);
    public System.Windows.Media.Brush PreviewDim => B(LookPalette.Dim);
    public System.Windows.Media.Brush PreviewChip => B(LookPalette.ChipCurrent);
    public System.Windows.CornerRadius PreviewCorners => new(LookPalette.Corners);
    public System.Windows.CornerRadius PreviewInnerCorners => new(LookPalette.Corners / 2);
    public System.Windows.CornerRadius PreviewChipCorners => new(LookPalette.Corners * 0.75);
    public string SeeThroughText => LookSeeThrough >= 100 ? "Solid" : $"{LookSeeThrough:0}% solid";
    public bool SeeThroughOn => LookSeeThrough < 100;
    public bool BlurAmountOn => SeeThroughOn && LookBlur;
    public string BlurAmountText => LookBlurAmount switch { <= 8 => $"{LookBlurAmount:0} · light", >= 45 => $"{LookBlurAmount:0} · strong", _ => $"{LookBlurAmount:0}" };

    void LookChanged()
    {
        foreach (var p in new[] { nameof(LookError), nameof(AccentSwatch), nameof(BackgroundSwatch), nameof(CardsSwatch), nameof(TextSwatch),
                                   nameof(PreviewBackground), nameof(PreviewCard), nameof(PreviewInner), nameof(PreviewDim), nameof(PreviewChip),
                                   nameof(PreviewCorners), nameof(PreviewInnerCorners), nameof(PreviewChipCorners), nameof(SeeThroughText), nameof(SeeThroughOn), nameof(BlurAmountOn), nameof(BlurAmountText) })
            Raise(p);
    }

    /// <summary>Back to the dark look.</summary>
    public void ResetAppearance()
    {
        LoadAppearance(null);
        IsDirty = true;
    }

    bool _largeIcons;
    public bool LargeIcons { get => _largeIcons; set => Set(ref _largeIcons, value); }
    /// <summary>Every rule group (and any group with a look set), plus "Windows", the ungrouped ones.</summary>
    public ObservableCollection<GroupLookRow> GroupLooks { get; } = new();
    public ObservableCollection<TouchScreenRow> TouchScreens { get; } = new();
    public bool NoTouchScreens => TouchScreens.Count == 0;
    const string Ungrouped = "Windows";

    void AddGroupLook(string name, GroupLook look, int index = -1)
    {
        var row = GroupLookRow.From(name, look);
        row.Changed += () => IsDirty = true;
        if (index < 0) GroupLooks.Add(row); else GroupLooks.Insert(index, row);
    }

    /// <summary>Re-reads the touchscreens and the display each one's touches go to.</summary>
    public void RefreshTouchScreens()
    {
        TouchScreens.Clear();
        var monitors = Monitors.GetAll();
        var options = monitors.Select(m => new Option(
            $"{Describe(m)}  ({m.ShortName})", m.DeviceName)).ToList();
        foreach (var t in Touch.TouchScreens.GetAll())
        {
            var on = monitors.FirstOrDefault(m => m.DeviceName.Equals(t.Monitor, StringComparison.OrdinalIgnoreCase));
            var row = new TouchScreenRow
            {
                Screen = t,
                Label = $"{t.Name}{(t.Contacts > 1 ? $" ({t.Contacts} touch points)" : "")}",
                MonitorOptions = options,
                Current = on?.DeviceName ?? "",
                Selected = on?.DeviceName ?? "",
                Status = on is null ? "Windows isn't sending its touches to any connected display." : $"Its touches go to {DisplayTitle(on)}.",
            };
            TouchScreens.Add(row);
        }
        Raise(nameof(NoTouchScreens));
        RelabelMonitors();
    }

    public string? HotkeyError
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Hotkey)) return null; // no extra shortcut
            try { Deskwise.Hotkey.Parse(Hotkey); return null; }
            catch (FormatException e) { return e.Message; }
        }
    }

    static readonly HashSet<string> NonEditingProperties =
        new() { nameof(Selected), nameof(Page), nameof(IsDirty), nameof(Status), nameof(MatchCount) };

    protected override void OnChanged(string? property)
    {
        if (property is not null && !NonEditingProperties.Contains(property)) IsDirty = true;
    }

    // ---------- Loading and saving ----------

    public void Load(RuleConfig config)
    {
        RefreshEnvironment();
        foreach (var r in Rules) r.Changed -= OnRuleChanged;
        Rules.Clear();
        foreach (var r in config.Rules) Add(RuleViewModel.From(r));

        StickyMonitors.Clear();
        var touch = Touch.TouchScreens.TouchMonitors();
        foreach (var m in Monitors.GetAll())
        {
            var t = new MonitorToggle
            {
                Details = $"{(touch.Contains(m.DeviceName) ? ", touchscreen" : "")}  ({m.ShortName})",
                Label = "",
                Value = m.Number.ToString(),
                IsChecked = config.StickyMonitors.Any(s => Monitors.Resolve(s)?.Handle == m.Handle),
            };
            t.Changed += () => IsDirty = true;
            StickyMonitors.Add(t);
        }
        LoadMonitorNames(config.MonitorNames);

        SwitcherEnabled = config.Switcher.Enabled;
        Hotkey = config.Switcher.ExtraHotkey ?? "";
        AltTabOpens = config.Switcher.AltTabAction;
        WinTabOpens = config.Switcher.WinTabAction;
        LoadQuickView(config.Switcher.QuickView);
        GroupBy = GroupByOptions.FirstOrDefault(o => o.Value.Equals(config.Switcher.GroupBy, StringComparison.OrdinalIgnoreCase))?.Value ?? "rule";
        AllDesktops = config.Switcher.AllDesktops;
        Thumbnails = config.Switcher.Thumbnails;
        SwitcherMonitors = config.Switcher.OnEachMonitor ? "each" : "one";
        var showOn = string.IsNullOrWhiteSpace(config.Switcher.ShowOn) ? "cursor" : config.Switcher.ShowOn.Trim();
        EnsureOption(ShowOnOptions, showOn, v => $"{v} (not found)");
        ShowOn = ShowOnOptions.First(o => o.Value.Equals(showOn, StringComparison.OrdinalIgnoreCase)).Value;
        MonitorSections = config.Switcher.MonitorSections;
        ApplyOnStartup = config.ApplyOnStartup;
        CreateMissingDesktops = config.CreateMissingDesktops;
        InstantDesktopSwitch = config.InstantDesktopSwitch;
        var newOn = config.NewWindowsOn?.Trim() ?? "";
        if (newOn.Equals("cursor", StringComparison.OrdinalIgnoreCase)) newOn = "mouse";
        EnsureOption(NewWindowsOptions, newOn, v => $"{v} (not found)");
        NewWindowsOn = NewWindowsOptions.First(o => o.Value.Equals(newOn, StringComparison.OrdinalIgnoreCase)).Value;
        NewWindowsIncludeStartup = config.NewWindowsIncludeStartup;
        var linksOn = config.LinksOn?.Trim() ?? "";
        if (linksOn.Equals("cursor", StringComparison.OrdinalIgnoreCase)) linksOn = "mouse";
        if (linksOn.Equals("browser", StringComparison.OrdinalIgnoreCase)) linksOn = "off";
        EnsureOption(LinksOptions, linksOn, v => $"{v} (not found)");
        LinksOn = LinksOptions.First(o => o.Value.Equals(linksOn, StringComparison.OrdinalIgnoreCase)).Value;
        _linkBrowser = config.LinkBrowser;
        LinkBrowserOptions.Clear();
        LinkBrowserOptions.Add(new Option("Your usual browser", ""));
        foreach (var (name, path) in Links.LinkOpener.InstalledBrowsers()) LinkBrowserOptions.Add(new Option(name, path));
        LinkMonitorOptions.Clear();
        LinkMonitorOptions.Add(new Option("The same monitor as other links", ""));
        foreach (var o in LinksOptions.Where(o => o.Value.Length > 0)) LinkMonitorOptions.Add(o);
        LinkRules.Clear();
        foreach (var r in config.LinkRules ?? new()) AddLinkRule(r);
        string KeysOption(string? keys)
        {
            string k = string.Join("+", (keys ?? "").Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            EnsureOption(DesktopKeyOptions, k, v => v.Replace("+", " + ") + " + 1 to 9");
            return DesktopKeyOptions.First(o => o.Value.Equals(k, StringComparison.OrdinalIgnoreCase)).Value;
        }
        DesktopSwitchKeys = KeysOption(config.DesktopKeys?.Switch);
        DesktopMoveKeys = KeysOption(config.DesktopKeys?.Move);
        DesktopMoveFollows = config.DesktopKeys?.MoveFollows ?? false;
        RestoreLayout = config.RestoreLayout;
        LargeIcons = config.Switcher.LargeIcons;
        LoadAppearance(config.Switcher.Appearance);
        GroupLooks.Clear();
        var ruleGroups = config.Rules.Select(r => r.Group?.Trim()).OfType<string>().Where(g => g.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(g => g, StringComparer.OrdinalIgnoreCase);
        var configured = config.Switcher.Groups?.Keys ?? Enumerable.Empty<string>();
        foreach (var g in ruleGroups.Concat(configured).Append(Ungrouped).Distinct(StringComparer.OrdinalIgnoreCase))
            AddGroupLook(g, config.Switcher.LookFor(g));
        RefreshTouchScreens();
        // Sticky monitor names that match no connected monitor are kept as they are.
        _unknownSticky = config.StickyMonitors.Where(s => Monitors.Resolve(s) is null).ToList();

        Selected = Rules.FirstOrDefault();
        RefreshGroups();
        IsDirty = false;
    }

    List<string> _unknownSticky = new();

    public RuleConfig ToConfig() => new()
    {
        Rules = Rules.Select(r => r.ToRule()).ToList(),
        StickyMonitors = StickyMonitors.Where(m => m.IsChecked).Select(m => m.Value).Concat(_unknownSticky).ToList(),
        Switcher = new SwitcherConfig
        {
            Enabled = SwitcherEnabled, Hotkey = Hotkey.Trim(), WinTab = WinTabOpens, AltTab = AltTabOpens,
            Quick = ToQuickView(), GroupBy = GroupBy,
            AllDesktops = AllDesktops, Thumbnails = Thumbnails,
            Monitors = SwitcherMonitors, ShowOn = ShowOn, MonitorSections = MonitorSections,
            LargeIcons = LargeIcons,
            Appearance = ToAppearance(),
            Groups = GroupLooks.Where(r => !r.ToLook().IsDefault).ToDictionary(r => r.Name, r => r.ToLook()) is { Count: > 0 } looks ? looks : null,
        },
        ApplyOnStartup = ApplyOnStartup,
        CreateMissingDesktops = CreateMissingDesktops,
        InstantDesktopSwitch = InstantDesktopSwitch,
        NewWindowsOn = NewWindowsOn.Length > 0 ? NewWindowsOn : null,
        NewWindowsIncludeStartup = NewWindowsOn.Length > 0 && NewWindowsIncludeStartup,
        LinksOn = LinksOn.Length > 0 ? LinksOn : null,
        LinkBrowser = _linkBrowser,
        LinkRules = LinkRules.Where(r => r.Match.Length > 0).Select(r => r.ToRule()).ToList() is { Count: > 0 } links ? links : null,
        DesktopKeys = DesktopSwitchKeys.Length + DesktopMoveKeys.Length == 0 ? null : new DesktopKeys
        {
            Switch = DesktopSwitchKeys.Length > 0 ? DesktopSwitchKeys : null,
            Move = DesktopMoveKeys.Length > 0 ? DesktopMoveKeys : null,
            MoveFollows = DesktopMoveKeys.Length > 0 && DesktopMoveFollows,
        },
        RestoreLayout = RestoreLayout,
        MonitorNames = NamesToSave(),
    };

    /// <summary>The first problem that would make the file unusable (its rule, or the page it's on), or null.</summary>
    public (RuleViewModel? Rule, string Message, string Page)? Validate()
    {
        foreach (var r in Rules)
        {
            if (!r.HasMatch) return (r, $"“{r.DisplayName}”: {r.MatchError}", "rules");
            if (r.TitleError is { } t) return (r, $"“{r.DisplayName}” title: {t}", "rules");
            if (r.AppIdError is { } a) return (r, $"“{r.DisplayName}” app id: {a}", "rules");
        }
        if (SwitcherEnabled && HotkeyError is { } h) return (null, "Extra shortcut: " + h, "switcher");
        if (LookError is { } look) return (null, "Appearance: " + look, "switcher");
        foreach (var r in QuickExcludes)
            if (r.Error is { } bad) return (null, $"Quick view, “{(r.Process.Length > 0 ? r.Process : r.Title)}” title: {bad}", "quick");
        if (MonitorNameError is { } names) return (null, "Monitor names: " + names, "monitors");
        foreach (var r in Rules)
            if (r.Position.Length > 0 && !Placement.IsValid(r.Position)) return (r, $"“{r.DisplayName}”: the size and place “{r.Position}” isn't one Deskwise knows.", "rules");
        foreach (var keys in new[] { DesktopSwitchKeys, DesktopMoveKeys })
        {
            if (keys.Length == 0) continue;
            try { Deskwise.Hotkey.ParseModifiers(keys); }
            catch (FormatException e) { return (null, "Desktop shortcuts: " + e.Message, "desktops"); }
        }
        if (DesktopSwitchKeys.Length > 0 && DesktopSwitchKeys.Equals(DesktopMoveKeys, StringComparison.OrdinalIgnoreCase))
            return (null, "Desktop shortcuts: switching and sending a window need different keys.", "desktops");
        return null;
    }

    // ---------- Editing ----------

    public void Add(RuleViewModel rule, int index = -1)
    {
        rule.Changed += OnRuleChanged;
        if (index < 0 || index > Rules.Count) Rules.Add(rule); else Rules.Insert(index, rule);
        IsDirty = true;
    }

    public void Remove(RuleViewModel rule)
    {
        int i = Rules.IndexOf(rule);
        rule.Changed -= OnRuleChanged;
        Rules.Remove(rule);
        Selected = Rules.Count == 0 ? null : Rules[Math.Min(i, Rules.Count - 1)];
        IsDirty = true;
    }

    public void Move(RuleViewModel rule, int delta)
    {
        int i = Rules.IndexOf(rule), j = i + delta;
        if (i < 0 || j < 0 || j >= Rules.Count) return;
        Rules.Move(i, j);
        Selected = rule;
        IsDirty = true;
    }

    void OnRuleChanged()
    {
        IsDirty = true;
        UpdatePreview();
        RefreshGroups();
    }

    void RefreshGroups()
    {
        var groups = Rules.Select(r => r.Group.Trim()).Where(g => g.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(g => g).ToList();
        // Every rule group gets a row for its look; a row with the normal look goes when its group does.
        foreach (var row in GroupLooks.ToList())
            if (row.Name != Ungrouped && row.ToLook().IsDefault && !groups.Contains(row.Name, StringComparer.OrdinalIgnoreCase)) GroupLooks.Remove(row);
        foreach (var g in groups)
            if (!GroupLooks.Any(r => r.Name.Equals(g, StringComparison.OrdinalIgnoreCase)))
            {
                int at = GroupLooks.TakeWhile(r => r.Name != Ungrouped && string.Compare(r.Name, g, StringComparison.OrdinalIgnoreCase) < 0).Count();
                AddGroupLook(g, GroupLook.Default, at);
            }
        if (groups.SequenceEqual(GroupOptions)) return;
        GroupOptions.Clear();
        foreach (var g in groups) GroupOptions.Add(g);
    }

    /// <summary>Fills the selected rule's match from an open window: its app, plus its title as an exact phrase.</summary>
    public void FillFrom(WindowInfo w)
    {
        if (Selected is not { } r) return;
        r.Process = w.ProcessName;
        r.Title = TitleSuggestion(w);
        if (r.Name.Length == 0) r.Name = w.ProcessName;
    }

    /// <summary>
    /// Browsers append their own name to the page title ("Lofi - YouTube - Google Chrome"); suggest the part before
    /// it, so the rule keeps matching the site whatever the browser calls itself.
    /// </summary>
    static string TitleSuggestion(WindowInfo w)
    {
        var page = QuickRules.PageTitle(w);
        if (page != w.Title) return Regex.Escape(page);
        // For other apps the title often holds a document name; matching the app alone is usually what's wanted.
        return QuickRules.IsBrowser(w) ? Regex.Escape(w.Title) : "";
    }

    // ---------- Environment (desktops, monitors, windows) ----------

    public void RefreshEnvironment()
    {
        DesktopOptions.Clear();
        DesktopOptions.Add(new Option("Leave it where it opens", ""));
        DesktopOptions.Add(new Option("All desktops", "all"));
        if (_vd.IsAvailable)
            foreach (var d in _vd.GetDesktops())
            {
                bool named = d.Name != $"Desktop {d.Number}";
                DesktopOptions.Add(new Option($"{d.Number}  {d.Name}", named ? d.Name : d.Number.ToString()));
            }

        MonitorOptions.Clear();
        MonitorOptions.Add(new Option("Leave it where it opens", ""));
        MonitorOptions.Add(new Option("Primary monitor", "primary"));
        MonitorOptions.Add(new Option("Any monitor except the primary", "secondary"));
        foreach (var m in Monitors.GetAll())
            MonitorOptions.Add(new Option(Describe(m), m.Number.ToString()));

        var showOn = ShowOn;
        ShowOnOptions.Clear();
        ShowOnOptions.Add(new Option("The monitor the mouse is on", "cursor"));
        ShowOnOptions.Add(new Option("The monitor of the window you're in", "active"));
        ShowOnOptions.Add(new Option("The primary monitor", "primary"));
        foreach (var m in Monitors.GetAll())
            ShowOnOptions.Add(new Option(Describe(m), m.Number.ToString()));
        EnsureOption(ShowOnOptions, showOn, v => $"{v} (not found)");
        _showOn = ShowOnOptions.First(o => o.Value.Equals(showOn, StringComparison.OrdinalIgnoreCase)).Value;
        Raise(nameof(ShowOn));

        var linksOn = LinksOn;
        LinksOptions.Clear();
        LinksOptions.Add(new Option("The same monitor as new windows", ""));
        LinksOptions.Add(new Option("Wherever the browser puts them", "off"));
        LinksOptions.Add(new Option("The primary monitor", "primary"));
        LinksOptions.Add(new Option("The monitor the mouse is on", "mouse"));
        foreach (var m in Monitors.GetAll())
            LinksOptions.Add(new Option(Describe(m), m.Number.ToString()));
        EnsureOption(LinksOptions, linksOn, v => $"{v} (not found)");
        _linksOn = LinksOptions.First(o => o.Value.Equals(linksOn, StringComparison.OrdinalIgnoreCase)).Value;
        Raise(nameof(LinksOn));
        var newOn = NewWindowsOn;
        NewWindowsOptions.Clear();
        NewWindowsOptions.Add(new Option("Wherever the app puts them", ""));
        NewWindowsOptions.Add(new Option("The primary monitor", "primary"));
        NewWindowsOptions.Add(new Option("The monitor the mouse is on", "mouse"));
        foreach (var m in Monitors.GetAll())
            NewWindowsOptions.Add(new Option(Describe(m), m.Number.ToString()));
        EnsureOption(NewWindowsOptions, newOn, v => $"{v} (not found)");
        _newWindowsOn = NewWindowsOptions.First(o => o.Value.Equals(newOn, StringComparison.OrdinalIgnoreCase)).Value;
        Raise(nameof(NewWindowsOn));

        _openWindows = WindowEnumerator.GetAppWindows().Where(w => w.ProcessId != (uint)Environment.ProcessId).ToList();
        OpenWindows.Clear();
        foreach (var w in _openWindows.OrderBy(w => w.ProcessName, StringComparer.OrdinalIgnoreCase))
            OpenWindows.Add(new WindowChoice($"{w.ProcessName}  —  {Trim(w.Title, 70)}", w));

        if (_selected is not null)
        {
            EnsureOption(DesktopOptions, _selected.Desktop, v => $"{v} (not found)");
            EnsureOption(MonitorOptions, _selected.Monitor, v => $"{v} (not found)");
        }
        UpdatePreview();
    }

    static void EnsureOption(ObservableCollection<Option> options, string value, Func<string, string> label)
    {
        if (options.Any(o => o.Value.Equals(value, StringComparison.OrdinalIgnoreCase))) return;
        options.Add(new Option(label(value), value));
    }

    void UpdatePreview()
    {
        MatchPreview.Clear();
        if (_selected is not { } r) { MatchCount = ""; return; }
        if (!r.IsValid) { MatchCount = r.MatchError ?? "Fix the pattern to see matches."; return; }
        List<WindowInfo> matches;
        try { matches = _openWindows.Where(r.ToMatch().IsMatch).ToList(); }
        catch (RegexMatchTimeoutException) { MatchCount = "The pattern is too slow to check."; return; }
        MatchCount = matches.Count switch
        {
            0 => "No open window matches right now.",
            1 => "1 open window matches:",
            var n => $"{n} open windows match:",
        };
        foreach (var w in matches.Take(8)) MatchPreview.Add($"{w.ProcessName}  —  {Trim(w.Title, 90)}");
        if (matches.Count > 8) MatchPreview.Add($"…and {matches.Count - 8} more");
    }

    static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
