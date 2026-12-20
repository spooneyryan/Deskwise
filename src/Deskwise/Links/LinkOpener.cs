using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Deskwise.Core.Interop;
using Deskwise.Core.Rules;
using Deskwise.Core.Windowing;
using Deskwise.Switcher;
using Microsoft.Win32;

namespace Deskwise.Links;

/// <summary>A browser window a link could open in. <paramref name="Monitor"/> is its monitor's handle.</summary>
public sealed record BrowserWindow(IntPtr Handle, string Title, string ProcessName, IntPtr Monitor, bool Minimized, bool OtherDesktop);

/// <summary>
/// How to hand a link to the browser: the window to bring forward first (zero for none), the arguments to start the
/// browser with, and whether the window it opens should then be moved to the target monitor.
/// </summary>
public sealed record LinkPlan(IntPtr Activate, IReadOnlyList<string> Arguments, bool PlaceNewWindow);

/// <summary>
/// Deskwise as the app Windows gives web links to. A browser puts a link from another app in whichever of its windows
/// was used last, wherever that is. Deskwise decides first: it brings forward the most recent browser window on the
/// chosen monitor so the link becomes a tab there, or has the browser open a new window and moves it there.
/// </summary>
public static class LinkOpener
{
    public const string ProgId = "DeskwiseURL";
    const string ClientKey = @"Software\Clients\StartMenuInternet\Deskwise";
    const string OwnKey = @"Software\Deskwise";

    public static bool IsWebLink(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    /// <summary>The windows that have tabs: a browser's app windows (a site installed as an app) can't take a link.</summary>
    static bool HasTabs(string browser, string title) => browser switch
    {
        "chrome" => title.EndsWith("Google Chrome", StringComparison.OrdinalIgnoreCase),
        "msedge" => title.Contains("Edge", StringComparison.OrdinalIgnoreCase),
        "brave" => title.EndsWith("Brave", StringComparison.OrdinalIgnoreCase),
        "firefox" => title.Contains("Firefox", StringComparison.OrdinalIgnoreCase),
        _ => true,
    };

    /// <summary>The switch that makes this browser open a link in a new window, or null if Deskwise doesn't know it.</summary>
    static string? NewWindowSwitch(string browser) => browser switch
    {
        "chrome" or "msedge" or "brave" or "vivaldi" or "opera" or "chromium" => "--new-window",
        "firefox" or "librewolf" or "waterfox" => "-new-window",
        _ => null,
    };

    /// <param name="browser">The browser's executable name without ".exe".</param>
    /// <param name="targetMonitor">The monitor links should open on; null to leave it to the browser.</param>
    /// <param name="windows">Open windows, most recently used first.</param>
    /// <param name="profile">
    /// A browser profile's folder name. The browser then puts the link in that profile's own last window, which
    /// can't be told apart from outside, so no window is brought forward; a window it newly opens is still placed.
    /// </param>
    public static LinkPlan Plan(string url, string browser, IntPtr? targetMonitor, IEnumerable<BrowserWindow> windows, string? profile = null)
    {
        browser = browser.ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(profile) && NewWindowSwitch(browser) == "--new-window")
            return new LinkPlan(IntPtr.Zero, [$"--profile-directory={profile.Trim()}", url], targetMonitor is not null);
        if (targetMonitor is not { } target) return new LinkPlan(IntPtr.Zero, [url], false);
        var there = windows.Where(w => w.ProcessName.Equals(browser, StringComparison.OrdinalIgnoreCase) && !w.OtherDesktop
                                       && w.Monitor == target && HasTabs(browser, w.Title)).ToList();
        var pick = there.FirstOrDefault(w => !w.Minimized) ?? there.FirstOrDefault();
        if (pick is not null) return new LinkPlan(pick.Handle, [url], false);
        return NewWindowSwitch(browser) is { } sw ? new LinkPlan(IntPtr.Zero, [sw, url], true) : new LinkPlan(IntPtr.Zero, [url], false);
    }

    /// <summary>
    /// Opens a link Windows gave us (`Deskwise --open-link url`). Whatever goes wrong, the link still reaches the
    /// browser if there is one. Returns 0 when it was handed over.
    /// </summary>
    public static int Open(string url, string configPath)
    {
        if (!IsWebLink(url)) return 2; // only web links are ours to pass on
        string? browser = null;
        bool started = false;
        try
        {
            RuleConfig? config = null;
            try { if (File.Exists(configPath)) config = ConfigStore.Load(configPath); } catch (Exception) { /* open it anyway */ }
            Monitors.SetNames(config?.MonitorNames);
            var rule = Uri.TryCreate(url, UriKind.Absolute, out var address) ? RuleFor(config, address) : null;
            browser = FindBrowser(ResolveBrowser(rule?.Browser) ?? config?.LinkBrowser);
            if (browser is null) return 3;

            var monitors = Monitors.GetAll();
            var target = TargetMonitor(config, monitors, rule?.Monitor);
            string name = Path.GetFileNameWithoutExtension(browser);
            List<BrowserWindow> Windows() => WindowEnumerator.GetAppWindows()
                .Select(w => new BrowserWindow(w.Handle, w.Title, w.ProcessName, Monitors.ForWindow(w.Handle, monitors)?.Handle ?? IntPtr.Zero, w.Minimized, w.OnOtherDesktop))
                .ToList();
            var before = Windows();
            var plan = Plan(url, name, target?.Handle, before, rule?.Profile);

            if (plan.Activate != IntPtr.Zero)
            {
                // The browser opens the link in the window it saw activated last, so it has to notice this one first.
                ShellInterop.ForceForeground(plan.Activate);
                var until = Stopwatch.StartNew();
                while (Native.GetForegroundWindow() != plan.Activate && until.ElapsedMilliseconds < 400) Thread.Sleep(10);
                Thread.Sleep(60);
            }
            Start(browser, plan.Arguments);
            started = true;
            string by = rule is null ? "" : " (a link rule)";
            Log(configPath, plan.Arguments.Count > 0 && plan.Arguments[0].StartsWith("--profile-directory=") ? $"Link passed to the browser's profile {rule!.Profile}{by}" :
                plan.Activate != IntPtr.Zero ? $"Link opened as a tab in 0x{plan.Activate.ToInt64():X} on {target!.LogName}"
                : plan.PlaceNewWindow ? $"Link opened in a new window for {target!.LogName}{by}" : $"Link passed to the browser{by}");

            if (plan.PlaceNewWindow && target is not null)
            {
                var known = before.Select(w => w.Handle).ToHashSet();
                var wait = Stopwatch.StartNew();
                while (wait.ElapsedMilliseconds < 4000)
                {
                    Thread.Sleep(50);
                    var fresh = Windows().FirstOrDefault(w => !known.Contains(w.Handle) && !w.Minimized
                        && w.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (fresh is null) continue;
                    if (fresh.Monitor != target.Handle) Monitors.MoveWindowTo(fresh.Handle, target);
                    break;
                }
            }
            return 0;
        }
        catch (Exception ex)
        {
            Log(configPath, $"Link opener: {ex.Message}");
            if (browser is null || started) return started ? 0 : 4;
            try { Start(browser, [url]); return 0; } catch (Exception) { return 4; }
        }
    }

    static void Start(string browser, IReadOnlyList<string> arguments)
    {
        var info = new ProcessStartInfo(browser) { UseShellExecute = false };
        foreach (var a in arguments) info.ArgumentList.Add(a);
        Process.Start(info)?.Dispose();
    }

    static void Log(string configPath, string line)
    {
        try { File.AppendAllText(Path.Combine(Path.GetDirectoryName(configPath)!, "deskwise.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}{Environment.NewLine}"); }
        catch (Exception) { /* the log is a courtesy */ }
    }

    /// <summary>"linksOn", or failing that where new windows go; null to leave links to the browser.</summary>
    static MonitorInfo? TargetMonitor(RuleConfig? config, List<MonitorInfo> monitors, string? ruleMonitor = null)
    {
        var spec = (!string.IsNullOrWhiteSpace(ruleMonitor) ? ruleMonitor : string.IsNullOrWhiteSpace(config?.LinksOn) ? config?.NewWindowsOn : config.LinksOn)?.Trim();
        if (string.IsNullOrEmpty(spec) || spec.Equals("off", StringComparison.OrdinalIgnoreCase) || spec.Equals("browser", StringComparison.OrdinalIgnoreCase)) return null;
        if (spec.Equals("mouse", StringComparison.OrdinalIgnoreCase) || spec.Equals("cursor", StringComparison.OrdinalIgnoreCase))
        {
            Native.GetCursorPos(out var p);
            var r = new RECT(p.X, p.Y, p.X + 1, p.Y + 1);
            var h = Native.MonitorFromRect(ref r, Native.MONITOR_DEFAULTTONEAREST);
            return monitors.FirstOrDefault(m => m.Handle == h);
        }
        return Monitors.Resolve(spec, monitors);
    }

    // ---------- Link rules ----------

    /// <summary>The first link rule whose site fits this address.</summary>
    public static LinkRule? RuleFor(RuleConfig? config, Uri address)
    {
        if (config?.LinkRules is null) return null;
        foreach (var r in config.LinkRules)
        {
            try { if (r.IsMatch(address)) return r; }
            catch (Exception) { /* a pattern that can't be read matches nothing */ }
        }
        return null;
    }

    /// <summary>A link rule's browser as a path: the path itself, or a program name ("msedge") looked up in Windows' app paths.</summary>
    public static string? ResolveBrowser(string? browser)
    {
        browser = browser?.Trim().Trim('"');
        if (string.IsNullOrEmpty(browser)) return null;
        if (Path.IsPathRooted(browser)) return browser;
        string exe = browser.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? browser : browser + ".exe";
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = hive.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\App Paths\{exe}");
                if (ExeOf(key?.GetValue(null) as string) is { } path && File.Exists(path)) return path;
            }
            catch (Exception) { }
        }
        return InstalledBrowsers().FirstOrDefault(b => Path.GetFileName(b.Path).Equals(exe, StringComparison.OrdinalIgnoreCase)).Path;
    }

    /// <summary>The browsers Windows knows of (not Deskwise), by name and program.</summary>
    public static List<(string Name, string Path)> InstalledBrowsers()
    {
        var found = new List<(string, string)>();
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var clients = hive.OpenSubKey(@"Software\Clients\StartMenuInternet");
                if (clients is null) continue;
                foreach (var id in clients.GetSubKeyNames())
                {
                    using var client = clients.OpenSubKey(id);
                    using var cmd = client?.OpenSubKey(@"shell\open\command");
                    var path = ExeOf(cmd?.GetValue(null) as string);
                    if (path is null || !File.Exists(path) || IsOwn(path) || Path.GetFileName(path) is var file && (file.Equals("iexplore.exe", StringComparison.OrdinalIgnoreCase) || file.Equals("Deskwise.exe", StringComparison.OrdinalIgnoreCase)) || found.Any(f => f.Item2.Equals(path, StringComparison.OrdinalIgnoreCase))) continue;
                    found.Add((client?.GetValue(null) as string is { Length: > 0 } name ? name : Path.GetFileNameWithoutExtension(path), path));
                }
            }
            catch (Exception) { }
        }
        return found;
    }

    /// <summary>A Chrome-family browser's profiles: each folder name ("Profile 1") with the name the browser shows for it.</summary>
    public static List<(string Folder, string Name)> Profiles(string? browserPath)
    {
        var list = new List<(string, string)>();
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string? data = Path.GetFileNameWithoutExtension(browserPath ?? "").ToLowerInvariant() switch
        {
            "chrome" => @"Google\Chrome\User Data",
            "msedge" => @"Microsoft\Edge\User Data",
            "brave" => @"BraveSoftware\Brave-Browser\User Data",
            "vivaldi" => @"Vivaldi\User Data",
            _ => null,
        };
        if (data is null) return list;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(local, data, "Local State")));
            if (doc.RootElement.TryGetProperty("profile", out var profile) && profile.TryGetProperty("info_cache", out var cache))
                foreach (var p in cache.EnumerateObject())
                    list.Add((p.Name, p.Value.TryGetProperty("name", out var n) && n.GetString() is { Length: > 0 } shown ? shown : p.Name));
        }
        catch (Exception) { /* no profiles to offer */ }
        return list;
    }

    // ---------- Which browser ----------

    static bool IsOwn(string? path) =>
        path is not null && Environment.ProcessPath is { } me && string.Equals(Path.GetFullPath(path), Path.GetFullPath(me), StringComparison.OrdinalIgnoreCase);

    static bool Usable(string? path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path) && !IsOwn(path);

    /// <summary>
    /// The browser links are passed to: the config's "linkBrowser", else the one that was the default when Deskwise
    /// was set up, else the current default, else Chrome or Edge where they usually are. Never Deskwise itself.
    /// </summary>
    public static string? FindBrowser(string? configured)
    {
        if (Usable(configured)) return configured;
        string? remembered = null;
        try { using var key = Registry.CurrentUser.OpenSubKey(OwnKey); remembered = key?.GetValue("PreviousBrowser") as string; } catch (Exception) { }
        if (Usable(remembered)) return remembered;
        if (DefaultBrowser() is { } current && Usable(current)) return current;
        string[] roots = [Environment.GetEnvironmentVariable("ProgramFiles") ?? "", Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? "",
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)];
        foreach (var tail in new[] { @"Google\Chrome\Application\chrome.exe", @"Microsoft\Edge\Application\msedge.exe" })
            foreach (var root in roots)
                if (root.Length > 0 && Usable(Path.Combine(root, tail))) return Path.Combine(root, tail);
        return null;
    }

    /// <summary>The app Windows gives https links to now, by its link type's name (e.g. "ChromeHTML").</summary>
    public static string? DefaultProgId()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            return key?.GetValue("ProgId") as string;
        }
        catch (Exception) { return null; }
    }

    /// <summary>The executable of Windows' current default browser, unless that is Deskwise.</summary>
    static string? DefaultBrowser()
    {
        var id = DefaultProgId();
        if (string.IsNullOrEmpty(id) || id == ProgId) return null;
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey(id + @"\shell\open\command");
            return ExeOf(key?.GetValue(null) as string);
        }
        catch (Exception) { return null; }
    }

    /// <summary>The program in a command line such as `"C:\x\chrome.exe" --single-argument %1`.</summary>
    public static string? ExeOf(string? command)
    {
        command = command?.Trim();
        if (string.IsNullOrEmpty(command)) return null;
        if (command[0] == '"')
        {
            int end = command.IndexOf('"', 1);
            return end > 1 ? command[1..end] : null;
        }
        int exe = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? command[..(exe + 4)] : command.Split(' ')[0];
    }

    // ---------- Registering with Windows ----------

    static string OwnCommand => $"\"{Environment.ProcessPath}\" --open-link \"%1\"";

    /// <summary>The copy of Deskwise that Windows would start for a link, or null if none is set up.</summary>
    public static string? RegisteredExe()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{ProgId}\shell\open\command");
            return ExeOf(key?.GetValue(null) as string);
        }
        catch (Exception) { return null; }
    }

    public static bool IsRegisteredHere => IsOwn(RegisteredExe());
    public static bool IsDefault => DefaultProgId() == ProgId;

    /// <summary>
    /// Tells Windows that Deskwise can open web links, so it can be chosen in Default apps. Only the user can make
    /// that choice; this changes nothing about where links go until they do.
    /// </summary>
    public static void Register()
    {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("Can't tell where Deskwise is running from.");
        // Remember the browser links go to now, because once Deskwise is the default Windows no longer says.
        if (DefaultBrowser() is { } browser && Usable(browser))
        {
            using var own = Registry.CurrentUser.CreateSubKey(OwnKey);
            own.SetValue("PreviousBrowser", browser);
        }
        using (var cls = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ProgId}"))
        {
            cls.SetValue(null, "Deskwise link");
            cls.SetValue("URL Protocol", "");
            using var icon = cls.CreateSubKey("DefaultIcon");
            icon.SetValue(null, $"\"{exe}\",0");
            using var cmd = cls.CreateSubKey(@"shell\open\command");
            cmd.SetValue(null, OwnCommand);
        }
        using (var client = Registry.CurrentUser.CreateSubKey(ClientKey))
        {
            client.SetValue(null, "Deskwise");
            using var cmd = client.CreateSubKey(@"shell\open\command");
            cmd.SetValue(null, $"\"{exe}\"");
            using var caps = client.CreateSubKey("Capabilities");
            caps.SetValue("ApplicationName", "Deskwise");
            caps.SetValue("ApplicationDescription", "Opens links in your browser on the monitor you chose.");
            using var urls = caps.CreateSubKey("URLAssociations");
            urls.SetValue("http", ProgId);
            urls.SetValue("https", ProgId);
        }
        using (var apps = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications"))
            apps.SetValue("Deskwise", ClientKey + @"\Capabilities");
        SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Takes Deskwise out of Windows' list of apps that can open links.</summary>
    public static void Unregister()
    {
        using (var apps = Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications", writable: true))
            apps?.DeleteValue("Deskwise", throwOnMissingValue: false);
        Registry.CurrentUser.DeleteSubKeyTree(ClientKey, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\{ProgId}", throwOnMissingSubKey: false);
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
    }

    [DllImport("shell32.dll")] static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
}
