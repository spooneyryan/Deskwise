using System.Text.RegularExpressions;
using Deskwise.Core.Windowing;

namespace Deskwise.Core.Rules;

/// <summary>What a rule made from a window applies to.</summary>
public enum RuleScope
{
    /// <summary>Every window of the window's app.</summary>
    App,
    /// <summary>Browser windows showing the same site (matched on the page title).</summary>
    Site,
}

/// <summary>
/// Rules made with one click from a window (the switcher's right-click menu): finds the rule that a choice
/// should change, or creates it where it takes effect, and tidies up a rule that ends up doing nothing.
/// </summary>
public static class QuickRules
{
    static readonly string[] BrowserSuffixes =
        [" - Google Chrome", " - Microsoft​ Edge", " - Microsoft Edge", " — Mozilla Firefox", " - Mozilla Firefox", " - Brave"];

    public static bool IsBrowser(WindowInfo w) =>
        w.ProcessName.ToLowerInvariant() is "chrome" or "msedge" or "firefox" or "brave" or "vivaldi" or "opera";

    /// <summary>The page title without the browser's own name ("Lofi - YouTube - Google Chrome" → "Lofi - YouTube").</summary>
    public static string PageTitle(WindowInfo w)
    {
        foreach (var suffix in BrowserSuffixes)
            if (w.Title.EndsWith(suffix, StringComparison.Ordinal)) return w.Title[..^suffix.Length];
        return w.Title;
    }

    /// <summary>
    /// A guess at the site a browser window shows: sites put their name last in the title
    /// ("Lofi beats - YouTube", "Issues · repo | GitHub"). Null for windows that aren't browsers.
    /// </summary>
    public static string? SiteName(WindowInfo w)
    {
        if (!IsBrowser(w)) return null;
        var page = PageTitle(w).Trim();
        var parts = page.Split([" - ", " | ", " — ", " – ", " · "], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var site = parts.Length > 0 ? parts[^1] : page;
        return site.Length is > 0 and <= 60 ? site : null;
    }

    public static WindowMatch MatchFor(WindowInfo w, RuleScope scope) => scope switch
    {
        RuleScope.Site when SiteName(w) is { } site => new WindowMatch { Process = w.ProcessName, Title = Regex.Escape(site) },
        _ => new WindowMatch { Process = w.ProcessName },
    };

    public static string NameFor(WindowInfo w, RuleScope scope, string appName) => scope switch
    {
        RuleScope.Site when SiteName(w) is { } site => $"{site} in {appName}",
        _ => appName,
    };

    /// <summary>The enabled rule whose match is exactly <paramref name="match"/>, if there is one.</summary>
    public static Rule? Find(RuleConfig config, WindowMatch match) =>
        config.Rules.FirstOrDefault(r => !r.Disabled && SameMatch(r.Match, match));

    /// <summary>
    /// Finds the rule for this window and scope, or adds one. A new rule goes above the first rule that matches this
    /// window and is no more specific than it, so it decides for this window instead of a broader rule further up,
    /// while rules aimed more narrowly at this window (a site rule above an app rule) still come first.
    /// </summary>
    public static Rule FindOrCreate(RuleConfig config, WindowInfo w, RuleScope scope, string appName)
    {
        var match = MatchFor(w, scope);
        if (Find(config, match) is { } existing) return existing;
        var rule = new Rule { Name = NameFor(w, scope, appName), Match = match };
        int fields = FieldCount(match);
        int at = config.Rules.FindIndex(r => !r.Disabled && SafeMatch(r.Match, w) && FieldCount(r.Match) <= fields);
        config.Rules.Insert(at < 0 ? config.Rules.Count : at, rule);
        return rule;
    }

    /// <summary>Removes the rule if it no longer changes anything.</summary>
    public static bool RemoveIfEmpty(RuleConfig config, Rule rule)
    {
        if (rule.Desktop is not null || rule.Monitor is not null || rule.Group is not null || rule.Hide is true) return false;
        return config.Rules.Remove(rule);
    }

    /// <summary>
    /// After a change to <paramref name="rule"/>: if an earlier rule still decides that setting for this window,
    /// a sentence saying so; otherwise null.
    /// </summary>
    public static string? Overridden(RuleConfig config, WindowInfo w, Rule rule, string setting)
    {
        if (!config.Rules.Contains(rule)) return null;
        var resolved = config.Resolve(w);
        Rule? winner = setting switch
        {
            "desktop" when rule.Desktop is not null => resolved.DesktopRule,
            "monitor" when rule.Monitor is not null => resolved.MonitorRule,
            "group" when rule.Group is not null => config.Rules.FirstOrDefault(r => !r.Disabled && r.Group is not null && SafeMatch(r.Match, w)),
            "hide" when rule.Hide is not null => config.Rules.FirstOrDefault(r => !r.Disabled && r.Hide is not null && SafeMatch(r.Match, w)),
            _ => null,
        };
        if (winner is null || ReferenceEquals(winner, rule)) return null;
        return $"Saved, but the rule “{winner}” comes earlier in the list and still decides the {setting} for this window. "
             + "Move it below in the rules editor if this one should win.";
    }

    static bool SafeMatch(WindowMatch m, WindowInfo w)
    {
        try { return m.IsMatch(w); }
        catch (RegexMatchTimeoutException) { return false; }
        catch (ArgumentException) { return false; }
    }

    static int FieldCount(WindowMatch m) =>
        (m.Process is null ? 0 : 1) + (m.Title is null ? 0 : 1) + (m.Class is null ? 0 : 1) + (m.AppId is null ? 0 : 1) + (m.Path is null ? 0 : 1);

    static bool SameMatch(WindowMatch a, WindowMatch b) =>
        Same(StripExe(a.Process), StripExe(b.Process)) && Same(a.Title, b.Title) && Same(a.Class, b.Class)
        && Same(a.AppId, b.AppId) && Same(a.Path, b.Path);

    static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    static string? StripExe(string? s) => s is not null && s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? s[..^4] : s;
}
