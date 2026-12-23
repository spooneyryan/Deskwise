using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Deskwise.Core.Windowing;

namespace Deskwise.Core.Rules;

/// <summary>The whole config file: rules plus switcher and global settings.</summary>
public sealed class RuleConfig
{
    public List<Rule> Rules { get; set; } = new();
    public SwitcherConfig Switcher { get; set; } = new();

    /// <summary>
    /// Monitors whose windows are shown on every desktop, so switching desktops only changes the other monitors.
    /// Windows dragged onto one of these monitors are pinned; dragged off, they are unpinned.
    /// </summary>
    [JsonConverter(typeof(LooseStringListConverter))]
    public List<string> StickyMonitors { get; set; } = new();

    /// <summary>
    /// Names for monitors, by device ("DISPLAY2": "Touch"). Shown wherever Deskwise lists monitors, and usable
    /// anywhere a monitor is named ("monitor": "Touch").
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? MonitorNames { get; set; }

    /// <summary>Apply rules to windows that are already open when Deskwise starts. A rule that changes is always applied to them.</summary>
    public bool ApplyOnStartup { get; set; } = true;

    /// <summary>If a rule names desktop 5 and only 4 exist, create the missing ones.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CreateMissingDesktops { get; set; }

    /// <summary>
    /// Switch desktops at once, without Windows' slide. Deskwise takes over Ctrl+Win+Left/Right, and its own switches
    /// (the switcher, a rule's <c>follow</c>) skip the slide too. Windows has no per-monitor setting, so this is how a
    /// sticky monitor stays still. Task View, touchpad swipes and the taskbar still slide.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InstantDesktopSwitch { get; set; }

    /// <summary>
    /// The monitor new windows open on: "primary", a number, a device name, or "mouse" (the monitor with the
    /// mouse pointer). Empty or missing: wherever the app puts them. A rule that picks a monitor still wins, and a
    /// window opened by dragging (a tab dragged out of a browser) stays where it was dropped.
    /// </summary>
    [JsonConverter(typeof(LooseStringConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NewWindowsOn { get; set; }

    /// <summary>
    /// With <see cref="NewWindowsOn"/>: also move the windows an app opens while it is starting up. Off (default),
    /// an app that is just starting keeps its windows where it remembers them, such as a browser restoring its session.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NewWindowsIncludeStartup { get; set; }

    /// <summary>
    /// When Deskwise is the app Windows gives links to: the monitor whose browser window gets them ("primary", a
    /// number, a device name or "mouse"), or "off" to leave it to the browser. Null: the same as <see cref="NewWindowsOn"/>.
    /// </summary>
    [JsonConverter(typeof(LooseStringConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LinksOn { get; set; }

    /// <summary>The browser links are passed to (its full path). Null: the one that was the default when Deskwise was set up.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LinkBrowser { get; set; }

    /// <summary>
    /// Rules for links, checked top to bottom, when Deskwise is the app Windows gives links to: the first whose
    /// "match" fits the address picks the browser, its profile and the monitor.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<LinkRule>? LinkRules { get; set; }

    /// <summary>Shortcuts that work anywhere: a set of modifier keys plus 1 to 9, to switch desktop or send the window you're in to one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DesktopKeys? DesktopKeys { get; set; }

    /// <summary>
    /// Remember where windows are for each arrangement of monitors and put them back when it returns (a monitor
    /// reconnected, the PC woken).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RestoreLayout { get; set; }

    /// <summary>First matching rule wins for each setting; later rules fill in settings earlier ones left out.</summary>
    public ResolvedRules Resolve(WindowInfo w)
    {
        Rule? desktop = null, monitor = null, group = null, hide = null, position = null;
        foreach (var r in Rules)
        {
            if (r.Disabled || !r.Match.IsMatch(w)) continue;
            desktop ??= r.Desktop is null ? null : r;
            monitor ??= r.Monitor is null ? null : r;
            group ??= r.Group is null ? null : r;
            hide ??= r.Hide is null ? null : r;
            position ??= string.IsNullOrWhiteSpace(r.Position) ? null : r;
        }
        return new ResolvedRules(desktop, monitor, group?.Group, hide?.Hide ?? false, position);
    }
}

public sealed record ResolvedRules(Rule? DesktopRule, Rule? MonitorRule, string? Group, bool HideFromSwitcher, Rule? PositionRule = null);

/// <summary>Modifier keys ("Ctrl+Win", "Alt+Win+Shift"…) that, held with a number from 1 to 9, act on that desktop. Empty: off.</summary>
public sealed class DesktopKeys
{
    /// <summary>Held with 1 to 9: switch to that desktop.</summary>
    public string? Switch { get; set; }
    /// <summary>Held with 1 to 9: send the window you're in to that desktop.</summary>
    public string? Move { get; set; }
    /// <summary>After sending a window to a desktop, go there with it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MoveFollows { get; set; }

    [JsonIgnore] public bool IsEmpty => string.IsNullOrWhiteSpace(Switch) && string.IsNullOrWhiteSpace(Move);
}

/// <summary>Where links to certain sites go.</summary>
public sealed class LinkRule
{
    /// <summary>
    /// The site: "github.com" (that site and its subdomains) or, with a slash, the start of an address after
    /// "https://" ("google.com/maps"). * stands for anything.
    /// </summary>
    public string Match { get; set; } = "";
    /// <summary>The browser's full path, or its program name ("chrome", "msedge", "firefox"). Null: the usual browser.</summary>
    public string? Browser { get; set; }
    /// <summary>A Chrome, Edge or Brave profile, by folder name ("Default", "Profile 1") .</summary>
    public string? Profile { get; set; }
    /// <summary>The monitor, as for "linksOn". Null: the same as other links.</summary>
    [JsonConverter(typeof(LooseStringConverter))]
    public string? Monitor { get; set; }

    Regex? _regex;

    public bool IsMatch(Uri url)
    {
        string pattern = Match.Trim().ToLowerInvariant();
        foreach (var scheme in new[] { "https://", "http://" }) if (pattern.StartsWith(scheme)) pattern = pattern[scheme.Length..];
        if (pattern.StartsWith("www.")) pattern = pattern[4..];
        if (pattern.Length == 0) return false;
        string host = url.Host.ToLowerInvariant();
        if (host.StartsWith("www.")) host = host[4..];
        string Glob(string p) => Regex.Escape(p).Replace(@"\*", ".*");
        _regex ??= pattern.Contains('/')
            ? new Regex("^(.*\\.)?" + Glob(pattern.TrimEnd('*')) + ".*$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50))
            : new Regex("^(.*\\.)?" + Glob(pattern) + "$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
        return _regex.IsMatch(pattern.Contains('/') ? host + url.PathAndQuery.ToLowerInvariant() : host);
    }
}

public sealed class Rule
{
    public string? Name { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Disabled { get; set; }
    public WindowMatch Match { get; set; } = new();

    /// <summary>Desktop number (1-based), desktop name, or "all".</summary>
    [JsonConverter(typeof(LooseStringConverter))]
    public string? Desktop { get; set; }

    /// <summary>Monitor number (1 = primary), "primary", "secondary", or a device name like "DISPLAY2".</summary>
    [JsonConverter(typeof(LooseStringConverter))]
    public string? Monitor { get; set; }

    /// <summary>
    /// False (default): the rule places a window once, when it opens (title changes in its first 15 seconds count,
    /// so a browser window that loads a site still matches), and then lets you move it.
    /// True: the rule keeps putting it back whenever the window is moved, restored, or its title changes.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Enforce { get; set; }

    /// <summary>When the rule sends a new window to another desktop, switch to that desktop too.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Follow { get; set; }

    /// <summary>
    /// Where on its monitor the window goes: "maximized", "left", "right", "top", "bottom", "left-third",
    /// "middle-third", "right-third", "left-two-thirds", "right-two-thirds", a corner ("top-left"…), "center", or
    /// "x,y,width,height" in percent of the screen ("25,0,50,100"). On the rule's monitor, or wherever the window is.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Position { get; set; }

    /// <summary>Group name for the switcher.</summary>
    public string? Group { get; set; }

    /// <summary>Leave matching windows out of the switcher.</summary>
    public bool? Hide { get; set; }

    public override string ToString() => Name ?? Match.ToString();
}

/// <summary>
/// Which windows a rule applies to. Every field that is set must match.
/// process / class / path: exact, case-insensitive, with * and ? wildcards.
/// title / appId: regular expressions, case-insensitive, matched anywhere ("YouTube" matches "Lofi - YouTube - Google Chrome").
/// </summary>
public sealed class WindowMatch
{
    public string? Process { get; set; }
    public string? Title { get; set; }
    public string? Class { get; set; }
    public string? AppId { get; set; }
    public string? Path { get; set; }

    Regex? _process, _title, _class, _appId, _path;

    [JsonIgnore]
    public bool IsEmpty => Process is null && Title is null && Class is null && AppId is null && Path is null;

    public bool IsMatch(WindowInfo w)
    {
        if (IsEmpty) return false;
        if (Process is not null && !(_process ??= Glob(StripExe(Process))).IsMatch(w.ProcessName)) return false;
        if (Class is not null && !(_class ??= Glob(Class)).IsMatch(w.ClassName)) return false;
        if (Path is not null && !(_path ??= Glob(Path)).IsMatch(w.ProcessPath ?? "")) return false;
        if (Title is not null && !(_title ??= Re(Title)).IsMatch(w.Title)) return false;
        if (AppId is not null && !(_appId ??= Re(AppId)).IsMatch(w.AppId ?? "")) return false;
        return true;
    }

    static string StripExe(string s) => s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? s[..^4] : s;

    static Regex Re(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    static Regex Glob(string pattern) =>
        Re("^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$");

    public override string ToString() => string.Join(" ", new[]
    {
        Process is null ? null : $"process={Process}",
        Title is null ? null : $"title=/{Title}/",
        Class is null ? null : $"class={Class}",
        AppId is null ? null : $"appId=/{AppId}/",
        Path is null ? null : $"path={Path}",
    }.Where(s => s is not null));
}

public sealed class SwitcherConfig
{
    public bool Enabled { get; set; } = true;
    /// <summary>
    /// An extra shortcut that opens the full view, e.g. "Ctrl+Alt+Space"; empty for none. In configs from before
    /// <see cref="WinTab"/> and <see cref="AltTab"/> existed, "Win+Tab" or "Alt+Tab" here meant that key opens the full view.
    /// </summary>
    public string Hotkey { get; set; } = "Win+Tab";

    /// <summary>
    /// What Win+Tab opens: "full" (Deskwise's switcher with search, groups and desktops), "quick" (Deskwise's strip of
    /// the current desktop's windows), "taskview" (Windows' own Task View) or "alttab" (Windows' Alt+Tab, staying open).
    /// </summary>
    public string? WinTab { get; set; }

    /// <summary>What Alt+Tab opens: "alttab" (Windows' own), "quick", "full" or "taskview". See <see cref="WinTab"/>.</summary>
    public string? AltTab { get; set; }

    /// <summary>What the quick view shows and how big it is. Null: all of it as usual.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QuickViewSettings? Quick { get; set; }
    [JsonIgnore] public QuickViewSettings QuickView => Quick ?? QuickViewSettings.Default;

    /// <summary>Where <see cref="QuickViewSettings.ActiveMonitor"/> was before the quick view had settings of its own.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool QuickActiveMonitor { get; set; }

    [JsonIgnore] public string WinTabAction => Action(WinTab) ?? (IsCombo(Hotkey, "win") ? "full" : "taskview");
    [JsonIgnore] public string AltTabAction => Action(AltTab) ?? (IsCombo(Hotkey, "alt") ? "full" : "alttab");
    /// <summary>The extra shortcut, or null for none (Win+Tab and Alt+Tab have their own settings).</summary>
    [JsonIgnore] public string? ExtraHotkey =>
        string.IsNullOrWhiteSpace(Hotkey) || IsCombo(Hotkey, "win") || IsCombo(Hotkey, "alt") ? null : Hotkey.Trim();

    /// <summary>Spells out what each shortcut does, so an old config and its newer form read the same.</summary>
    public void Normalize()
    {
        var (win, alt, extra) = (WinTabAction, AltTabAction, ExtraHotkey);
        WinTab = win;
        AltTab = alt;
        Hotkey = extra ?? "";
        if (QuickActiveMonitor)
        {
            (Quick ??= new()).ActiveMonitor = true;
            QuickActiveMonitor = false;
        }
        if (Quick is { IsDefault: true }) Quick = null;
    }

    static string? Action(string? value) => value?.Trim().ToLowerInvariant().Replace("-", "").Replace("+", "").Replace(" ", "") switch
    {
        "full" => "full",
        "quick" => "quick",
        "taskview" or "wintab" => "taskview",
        "alttab" => "alttab",
        _ => null,
    };

    /// <summary>True for "Win+Tab" (or "Alt+Tab"), in either order and any case.</summary>
    static bool IsCombo(string? text, string modifier)
    {
        var parts = (text ?? "").Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.ToLowerInvariant()).Select(p => p == "windows" ? "win" : p).ToList();
        return parts.Count == 2 && parts.Contains("tab") && parts.Contains(modifier);
    }
    /// <summary>"rule" (rule groups, then app), "app", "desktop" or "none".</summary>
    public string GroupBy { get; set; } = "rule";
    /// <summary>Show windows from every desktop, not just the current one.</summary>
    public bool AllDesktops { get; set; } = true;
    /// <summary>Live window previews (DWM thumbnails) instead of icons only.</summary>
    public bool Thumbnails { get; set; } = true;

    /// <summary>
    /// "one": every window in one switcher, on the monitor chosen by <see cref="ShowOn"/>.
    /// "each": a switcher on every monitor, showing the windows on that monitor.
    /// </summary>
    public string Monitors { get; set; } = "one";

    /// <summary>
    /// Where the switcher opens (with "each", the one that takes the keyboard): "cursor" (the monitor the mouse is on),
    /// "active" (the monitor of the window you're in), "primary", or a monitor number.
    /// </summary>
    [JsonConverter(typeof(LooseStringConverter))]
    public string? ShowOn { get; set; } = "cursor";

    /// <summary>With "monitors": "one" and more than one monitor, split the windows into a section per monitor.</summary>
    public bool MonitorSections { get; set; } = true;

    /// <summary>Big app icons (three times the caption's) in the corner of each live preview.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LargeIcons { get; set; }

    /// <summary>The switcher's colours, see-through and corners. Null: the dark look.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SwitcherAppearance? Appearance { get; set; }

    /// <summary>How each group looks in the switcher, by group name: its size, and previews or text only.</summary>
    public Dictionary<string, GroupLook>? Groups { get; set; }

    [JsonIgnore] public bool OnEachMonitor => Monitors.Equals("each", StringComparison.OrdinalIgnoreCase);

    /// <summary>The look for this group (names match ignoring case); the default look if none is set.</summary>
    public GroupLook LookFor(string group)
    {
        if (Groups is null) return GroupLook.Default;
        foreach (var (name, look) in Groups)
            if (string.Equals(name, group, StringComparison.OrdinalIgnoreCase)) return look;
        return GroupLook.Default;
    }
}

/// <summary>The quick view: which windows it lists, and its size.</summary>
public sealed class QuickViewSettings
{
    public static readonly QuickViewSettings Default = new();

    /// <summary>The widest it gets, in percent of the monitor (20 to 100). It is narrower when its windows need less, and starts another row when they need more.</summary>
    public double Width { get; set; } = 85;
    /// <summary>Size of its cards: 1 is the full view's normal size (0.4 to 1.5).</summary>
    public double Size { get; set; } = 0.8;
    /// <summary>List only this many windows, the most recent; 0 lists them all.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Show { get; set; }
    /// <summary>"previews" (live previews), "icons" or "text" (icon and title only). Null: previews or icons, as the full view has them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Style { get; set; }
    /// <summary>List windows from every desktop, not just the current one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllDesktops { get; set; }
    /// <summary>List only the windows on the monitor of the window you're in, and open there.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ActiveMonitor { get; set; }
    /// <summary>Leave out minimized windows.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SkipMinimized { get; set; }
    /// <summary>Windows to leave out, matched as in rules. The full view still lists them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<WindowMatch>? Exclude { get; set; }

    [JsonIgnore] public double SafeWidth => double.IsFinite(Width) ? Math.Clamp(Width, 20, 100) : 85;
    [JsonIgnore] public double SafeSize => double.IsFinite(Size) ? Math.Clamp(Size, 0.4, 1.5) : 0.8;
    [JsonIgnore] public int Limit => Math.Clamp(Show, 0, 99);
    [JsonIgnore] public string? SafeStyle => Style?.Trim().ToLowerInvariant() is "previews" or "icons" or "text" ? Style.Trim().ToLowerInvariant() : null;
    [JsonIgnore] public bool IsDefault => Math.Abs(SafeWidth - 85) < 0.01 && Math.Abs(SafeSize - 0.8) < 0.001 && Limit == 0 && SafeStyle is null
        && !AllDesktops && !ActiveMonitor && !SkipMinimized && Exclude is null or { Count: 0 };

    /// <summary>On the exclude list. A pattern that can't be read, or takes too long, leaves nothing out.</summary>
    public bool Excludes(WindowInfo w)
    {
        foreach (var m in Exclude ?? [])
            try { if (m.IsMatch(w)) return true; }
            catch (ArgumentException) { }
            catch (RegexMatchTimeoutException) { }
        return false;
    }
}

/// <summary>How the switcher looks. Colours are "#RRGGBB" or a name; left out, they come from the theme.</summary>
public sealed class SwitcherAppearance
{
    /// <summary>"dark", "light", "black" or "auto" (light or dark, as Windows' apps are).</summary>
    public string? Theme { get; set; }
    /// <summary>The highlight round the chosen window and the current desktop; "windows" for Windows' accent colour.</summary>
    public string? Accent { get; set; }
    public string? Background { get; set; }
    public string? Cards { get; set; }
    public string? Text { get; set; }
    /// <summary>How solid the switcher's background is: 1 is solid, 0.3 mostly see-through. Cards stay more solid.</summary>
    public double Opacity { get; set; } = 1;
    /// <summary>When see-through, blur what's behind (frosted glass) instead of showing it clearly.</summary>
    public bool Blur { get; set; } = true;
    /// <summary>How strong the blur is: how far it reaches, in pixels (2 to 60; 30 is about as strong as Windows' own).</summary>
    public double BlurAmount { get; set; } = 30;
    /// <summary>How round the corners of the switcher and its cards are: 0 (square) to 16.</summary>
    public double Corners { get; set; } = 8;

    [JsonIgnore] public double SafeOpacity => double.IsFinite(Opacity) ? Math.Clamp(Opacity, 0.3, 1) : 1;
    [JsonIgnore] public double SafeBlurAmount => double.IsFinite(BlurAmount) ? Math.Clamp(BlurAmount, 2, 60) : 30;
    [JsonIgnore] public double SafeCorners => double.IsFinite(Corners) ? Math.Clamp(Corners, 0, 16) : 8;
    [JsonIgnore] public bool IsDefault =>
        (Theme is null || Theme.Equals("dark", StringComparison.OrdinalIgnoreCase)) && string.IsNullOrWhiteSpace(Accent)
        && string.IsNullOrWhiteSpace(Background) && string.IsNullOrWhiteSpace(Cards) && string.IsNullOrWhiteSpace(Text)
        && SafeOpacity >= 0.999 && Blur && Math.Abs(SafeBlurAmount - 30) < 0.01 && Math.Abs(SafeCorners - 8) < 0.01;
}

/// <summary>How one switcher group looks.</summary>
public sealed class GroupLook
{
    public static readonly GroupLook Default = new();

    /// <summary>Size of its cards: 1 is normal, 0.5 half size (0.3 to 2).</summary>
    public double Scale { get; set; } = 1;

    /// <summary>"previews" (cards with live previews) or "text" (each window's icon and title only).</summary>
    public string Style { get; set; } = "previews";

    /// <summary>Show only this many of the group's most recent windows, with a button for the rest; 0 shows them all.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Show { get; set; }

    [JsonIgnore] public int Limit => Math.Clamp(Show, 0, 99);
    [JsonIgnore] public bool TextOnly => Style.Equals("text", StringComparison.OrdinalIgnoreCase);
    [JsonIgnore] public double SafeScale => double.IsFinite(Scale) ? Math.Clamp(Scale, 0.3, 2) : 1;
    [JsonIgnore] public bool IsDefault => Math.Abs(SafeScale - 1) < 0.001 && !TextOnly && Limit == 0;
}

public static class ConfigStore
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Keep "Win+Tab" and accented titles readable in the file (it is never embedded in HTML).
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Deskwise", "config.json");

    /// <summary>
    /// Writes the config. The previous file is kept as config.json.bak (hand-written comments live on there),
    /// and the new one is written to a temp file and swapped in, so a crash never leaves half a file.
    /// </summary>
    public static void Save(string path, RuleConfig config)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var text = "// Deskwise config. Edit it in Deskwise's rules editor or by hand; saved changes are picked up automatically.\n"
                 + JsonSerializer.Serialize(config, Options) + "\n";
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        if (File.Exists(path)) File.Copy(path, path + ".bak", overwrite: true);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>A deep copy, so an editor can change it without touching the live config.</summary>
    public static RuleConfig Clone(RuleConfig config) =>
        JsonSerializer.Deserialize<RuleConfig>(JsonSerializer.Serialize(config, Options), Options)!;

    public static RuleConfig Load(string path)
    {
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, SampleConfig);
        }
        var cfg = JsonSerializer.Deserialize<RuleConfig>(File.ReadAllText(path), Options) ?? new RuleConfig();
        cfg.Switcher ??= new SwitcherConfig();
        cfg.Switcher.Normalize();
        foreach (var r in cfg.Rules)
            if (r.Match.IsEmpty)
                throw new InvalidDataException($"Rule '{r}' has an empty \"match\"; it would match nothing.");
        return cfg;
    }

    public const string SampleConfig = """
        // Deskwise config. Saved changes are picked up automatically.
        // Rules are checked top to bottom; for each setting (desktop, monitor, group, hide) the first matching rule wins.
        // The example rules below start out disabled: delete a rule's "disabled": true line to turn it on.
        {
          "rules": [
            {
              "name": "Discord on every desktop",
              "disabled": true,
              "match": { "process": "Discord" },
              "desktop": "all"
            },
            {
              // A Chrome window showing a particular site. Chrome's window title is the active tab's title,
              // so for a site you keep open, "Install as app" / "Create shortcut > Open as window" in Chrome
              // gives it its own window whose title never changes to another tab's.
              "name": "YouTube goes to Media",
              "disabled": true,
              "match": { "process": "chrome", "title": "YouTube" },
              "desktop": "Media",
              "group": "Media"
            },
            {
              "name": "Topaz stays on the main monitor",
              "disabled": true,
              "match": { "process": "Topaz Video AI" },
              "monitor": "primary",
              "enforce": true
            },
            {
              "name": "Keep Settings out of the switcher",
              "disabled": true,
              "match": { "process": "SystemSettings" },
              "hide": true
            }
          ],

          // Windows on these monitors show on all desktops, so only the other monitors change when you switch.
          "stickyMonitors": [],

          "switcher": {
            "enabled": true,
            "hotkey": "Win+Tab",
            "groupBy": "rule",
            "allDesktops": true,
            "thumbnails": true,
            // "one": all windows in one switcher, split into a section per monitor. "each": a switcher on every monitor.
            "monitors": "one",
            // Where it opens: "cursor", "active" (monitor of the window you're in), "primary" or a monitor number.
            "showOn": "cursor",
            "monitorSections": true,
            // Big app icons in the corner of each live preview.
            "largeIcons": false,
            // How a group looks, by name: "scale" (1 is normal, 0.6 smaller), "style": "previews" or "text", and "show": 5 for only its 5 most recent windows.
            "groups": {
              "Media": { "scale": 0.75, "style": "previews" }
            }
          },

          "applyOnStartup": true,
          "createMissingDesktops": false,
          // Switch desktops without the slide animation (Deskwise takes over Ctrl+Win+Left/Right).
          "instantDesktopSwitch": false
        }
        """;
}

/// <summary>Lets "desktop": 3 and "desktop": "3" both mean the same thing.</summary>
public sealed class LooseStringConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type t, JsonSerializerOptions o) => reader.TokenType switch
    {
        JsonTokenType.Number => reader.GetInt32().ToString(),
        JsonTokenType.String => reader.GetString(),
        JsonTokenType.Null => null,
        _ => throw new JsonException("Expected a number or a string."),
    };

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions o)
    {
        if (value is null) writer.WriteNullValue();
        else if (int.TryParse(value, out int n)) writer.WriteNumberValue(n);
        else writer.WriteStringValue(value);
    }
}

public sealed class LooseStringListConverter : JsonConverter<List<string>>
{
    static readonly LooseStringConverter Item = new();

    public override List<string> Read(ref Utf8JsonReader reader, Type t, JsonSerializerOptions o)
    {
        var list = new List<string>();
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            if (Item.Read(ref reader, typeof(string), o) is { } single) list.Add(single);
            return list;
        }
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            if (Item.Read(ref reader, typeof(string), o) is { } s) list.Add(s);
        return list;
    }

    public override void Write(Utf8JsonWriter writer, List<string> value, JsonSerializerOptions o)
    {
        writer.WriteStartArray();
        foreach (var s in value) Item.Write(writer, s, o);
        writer.WriteEndArray();
    }
}
