using System.IO;
using System.Windows.Automation;
using System.Windows.Threading;
using Deskwise.Core.Interop;
using Deskwise.Core.Rules;
using Deskwise.Core.Windowing;
using Windows.Media.Control;

namespace Deskwise.Media;

public enum MediaStatus { Stopped, Paused, Playing }

/// <summary>A player Windows knows about (one per Chrome tab playing media): what the media keys and flyout control.</summary>
public sealed class MediaSource
{
    public required GlobalSystemMediaTransportControlsSession Session { get; init; }
    public required string AppId { get; init; }
    public required string Title { get; init; }
    public required string Artist { get; init; }
    /// <summary>The session the play/pause key goes to.</summary>
    public bool IsCurrent { get; set; }

    public MediaStatus Status
    {
        get
        {
            try
            {
                return Session.GetPlaybackInfo().PlaybackStatus switch
                {
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing => MediaStatus.Playing,
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused => MediaStatus.Paused,
                    _ => MediaStatus.Stopped,
                };
            }
            catch { return MediaStatus.Stopped; }
        }
    }

    public bool CanSkip
    {
        get { try { return Session.GetPlaybackInfo().Controls.IsNextEnabled; } catch { return false; } }
    }

    public string Describe() => Artist.Length > 0 ? $"{Title} — {Artist}" : Title;
}

/// <summary>What a window is doing with sound right now.</summary>
public sealed class WindowMedia
{
    /// <summary>Its app is making sound (heard within the last moment).</summary>
    public bool Audible { get; init; }
    /// <summary>Its app's audio is muted in the volume mixer.</summary>
    public bool Muted { get; init; }
    /// <summary>Muted, with a stream open: it would be making sound.</summary>
    public bool MutedPlaying { get; init; }
    /// <summary>The app has audio streams open, so it can be muted.</summary>
    public bool HasAudio { get; init; }
    /// <summary>The processes whose audio sessions belong to this window's app (to mute them).</summary>
    public IReadOnlySet<uint> AudioProcesses { get; init; } = new HashSet<uint>();
    /// <summary>
    /// Sound or media is known only for the app, not for this window: e.g. Chrome plays something and nothing says
    /// which of its windows.
    /// </summary>
    public bool AppLevel { get; init; }
    public MediaSource? Source { get; init; }
    public bool KeyTarget => Source?.IsCurrent == true;
}

/// <summary>
/// Works out which windows are playing sound and which player the media keys control, from Core Audio's sessions
/// (per process) and Windows' media sessions (per app, one per playing Chrome tab). Where an app has several windows,
/// the media title picks the window: a browser's window title is its active tab's, and other tabs are read through
/// UI Automation.
/// </summary>
public sealed class MediaMonitor
{
    readonly Dispatcher _dispatcher;
    GlobalSystemMediaTransportControlsSessionManager? _manager;
    List<MediaSource> _sources = new();
    bool _refreshing, _refreshAgain;
    readonly Dictionary<uint, DateTime> _lastHeard = new();
    readonly Dictionary<IntPtr, string?> _viewIds = new();
    readonly Dictionary<IntPtr, string[]> _tabs = new();
    readonly HashSet<IntPtr> _tabsWanted = new();
    ProcessTree? _tree;
    readonly VirtualDesktopService? _vd;

    /// <summary>Raised on the UI thread when media sessions or tab names have been read.</summary>
    public event Action? Changed;

    public MediaMonitor(Dispatcher dispatcher, VirtualDesktopService? vd)
    {
        _dispatcher = dispatcher;
        _vd = vd;
        _ = Connect();
    }

    async Task Connect()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.SessionsChanged += (_, _) => _dispatcher.BeginInvoke(() => _ = RefreshAsync());
            _manager.CurrentSessionChanged += (_, _) => _dispatcher.BeginInvoke(() => _ = RefreshAsync());
            await _dispatcher.InvokeAsync(() => RefreshAsync()).Task.Unwrap();
        }
        catch { /* no media session service: audio badges still work */ }
    }

    /// <summary>Re-reads the media sessions and their titles (on the UI thread), then raises <see cref="Changed"/>.</summary>
    public async Task RefreshAsync()
    {
        if (_manager is null) return;
        if (_refreshing) { _refreshAgain = true; return; }
        _refreshing = true;
        try
        {
            do
            {
                _refreshAgain = false;
                var manager = _manager;
                var list = await Task.Run(async () =>
                {
                    var result = new List<MediaSource>();
                    var current = manager.GetCurrentSession();
                    string? currentTitle = null;
                    try { currentTitle = current is null ? null : (await current.TryGetMediaPropertiesAsync())?.Title?.Trim(); }
                    catch { /* gone */ }
                    foreach (var s in manager.GetSessions())
                    {
                        string title = "", artist = "";
                        try
                        {
                            var p = await s.TryGetMediaPropertiesAsync();
                            title = p?.Title?.Trim() ?? "";
                            artist = p?.Artist?.Trim() ?? "";
                        }
                        catch { /* the player went away */ }
                        result.Add(new MediaSource
                        {
                            Session = s, AppId = s.SourceAppUserModelId ?? "", Title = title, Artist = artist,
                            // Sessions come back as new objects each time: the same app and title is the same player.
                            IsCurrent = current is not null && current.SourceAppUserModelId == s.SourceAppUserModelId
                                        && (currentTitle ?? "") == title,
                        });
                    }
                    return result;
                });
                _sources = list;
            } while (_refreshAgain);
        }
        catch { /* keep what we had */ }
        finally { _refreshing = false; }
        Changed?.Invoke();
    }

    /// <summary>Who's playing what, for these windows. Reads audio levels, so call it a few times a second for live badges.</summary>
    public Dictionary<IntPtr, WindowMedia> Map(IReadOnlyList<WindowInfo> windows)
    {
        var result = new Dictionary<IntPtr, WindowMedia>();
        var owners = windows.Select(w => w.ProcessId).ToHashSet();
        var byPid = windows.GroupBy(w => w.ProcessId).ToDictionary(g => g.Key, g => g.ToList());
        var now = DateTime.UtcNow;

        // ----- Sound, per window process -----
        var sessions = CoreAudio.GetSessions();
        // The process list is re-read only when a sound comes from a process it doesn't know.
        if (_tree is null || sessions.Any(s => !_tree.Knows(s.ProcessId))) _tree = ProcessTree.Snapshot();
        var tree = _tree;
        var audioPids = new Dictionary<uint, HashSet<uint>>();
        var unmuted = new HashSet<uint>();
        var active = new HashSet<uint>();
        foreach (var s in sessions)
        {
            if (tree.FindOwner(s.ProcessId, owners) is not { } owner) continue;
            if (!audioPids.TryGetValue(owner, out var set)) audioPids[owner] = set = new();
            set.Add(s.ProcessId);
            if (!s.Muted) unmuted.Add(owner);
            if (s.Active) active.Add(owner);
            if (s.Active && s.Peak > 0.0005f && !s.Muted) _lastHeard[owner] = now;
        }
        bool Heard(uint pid) => _lastHeard.TryGetValue(pid, out var t) && now - t < TimeSpan.FromSeconds(1.5);

        // ----- Players, per window -----
        var status = _sources.ToDictionary(s => s, s => s.Status); // one call to each player per update
        var sourceFor = new Dictionary<IntPtr, MediaSource>();
        var appLevelSource = new Dictionary<IntPtr, MediaSource>();
        // The current one first, so it wins when two players land on one window.
        foreach (var src in _sources.OrderByDescending(s => s.IsCurrent).ThenByDescending(s => status[s]))
        {
            var candidates = windows.Where(w => AppMatches(src.AppId, w)).ToList();
            if (candidates.Count == 0) continue;
            var exact = candidates.Count == 1 ? candidates : FindByTitle(src, candidates);
            if (exact.Count > 0)
                foreach (var w in exact) sourceFor.TryAdd(w.Handle, src);
            else
                foreach (var w in candidates) appLevelSource.TryAdd(w.Handle, src);
        }

        foreach (var w in windows)
        {
            bool hasAudio = audioPids.ContainsKey(w.ProcessId);
            bool heard = Heard(w.ProcessId);
            // Muted but with a stream open: it would be making sound.
            bool mutedPlaying = hasAudio && !unmuted.Contains(w.ProcessId) && active.Contains(w.ProcessId);
            var siblings = byPid[w.ProcessId];
            bool appLevel = false;
            if ((heard || mutedPlaying) && siblings.Count > 1)
            {
                // Several windows share the process: the sound is this window's if a playing player was matched to it.
                bool anyMatched = siblings.Any(s => sourceFor.TryGetValue(s.Handle, out var m) && status[m] == MediaStatus.Playing);
                if (anyMatched)
                {
                    bool mine = sourceFor.TryGetValue(w.Handle, out var m) && status[m] == MediaStatus.Playing;
                    heard &= mine;
                    mutedPlaying &= mine;
                }
                else appLevel = true;
            }
            var source = sourceFor.GetValueOrDefault(w.Handle);
            if (source is null && appLevelSource.TryGetValue(w.Handle, out var shared)) { source = shared; appLevel = true; }
            result[w.Handle] = new WindowMedia
            {
                Audible = heard,
                Muted = hasAudio && !unmuted.Contains(w.ProcessId), // every one of its audio sessions is muted
                MutedPlaying = mutedPlaying,
                HasAudio = hasAudio,
                AudioProcesses = audioPids.GetValueOrDefault(w.ProcessId) ?? new HashSet<uint>(),
                AppLevel = appLevel,
                Source = source,
            };
        }
        return result;
    }

    /// <summary>Matching windows whose title (or, for browsers, one of whose tabs) contains the media's title.</summary>
    List<WindowInfo> FindByTitle(MediaSource src, List<WindowInfo> candidates)
    {
        if (src.Title.Length < 3) return [];
        var byTitle = candidates.Where(w => w.Title.Contains(src.Title, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byTitle.Count > 0) return byTitle;

        // A media tab that isn't the active one: read the windows' tab names (once per switcher opening).
        var unread = candidates.Where(w => QuickRules.IsBrowser(w) && !_tabs.ContainsKey(w.Handle)).Select(w => w.Handle).ToList();
        if (unread.Count > 0) ReadTabs(unread);
        return candidates.Where(w => _tabs.TryGetValue(w.Handle, out var tabs)
            && tabs.Any(t => t.Contains(src.Title, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    /// <summary>Forgets tab names and processes read earlier (call when the switcher opens), so they're read afresh.</summary>
    public void ForgetTabs() { _tabs.Clear(); _tabsWanted.Clear(); _tree = null; }

    void ReadTabs(List<IntPtr> windows)
    {
        var wanted = windows.Where(_tabsWanted.Add).ToList();
        if (wanted.Count == 0) return;
        Task.Run(() =>
        {
            var found = new Dictionary<IntPtr, string[]>();
            var isTab = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem);
            foreach (var hwnd in wanted)
            {
                try
                {
                    var tabs = AutomationElement.FromHandle(hwnd).FindAll(TreeScope.Descendants, isTab);
                    found[hwnd] = tabs.Cast<AutomationElement>().Select(t => t.Current.Name ?? "").ToArray();
                }
                catch { found[hwnd] = []; }
            }
            _dispatcher.BeginInvoke(() =>
            {
                foreach (var (h, t) in found) _tabs[h] = t;
                Changed?.Invoke();
            });
        });
    }

    bool AppMatches(string appId, WindowInfo w)
    {
        if (appId.Length == 0) return false;
        if (!_viewIds.TryGetValue(w.Handle, out var view))
        {
            try { view = _vd?.IsAvailable == true ? _vd.GetWindowAppId(w.Handle) : null; } catch { view = null; }
            _viewIds[w.Handle] = view;
        }
        static bool Eq(string a, string? b) => b is not null && a.Equals(b, StringComparison.OrdinalIgnoreCase);
        if (Eq(appId, w.AppId) || Eq(appId, view)) return true;
        // Desktop apps without an ID of their own report their file name ("Spotify.exe"); the shell knows them by path.
        string exe = w.ProcessPath is { } p ? Path.GetFileName(p) : w.ProcessName + ".exe";
        if (Eq(appId, exe) || Eq(appId, w.ProcessName)) return true;
        if (view is not null && view.EndsWith("\\" + appId, StringComparison.OrdinalIgnoreCase)) return true;
        // Browsers use short IDs of their own: "Chrome" for chrome.exe, "MSEdge" for msedge.exe.
        return w.AppId is null && appId.Length >= 4 && w.ProcessName.Length >= 4
            && appId.Contains(w.ProcessName, StringComparison.OrdinalIgnoreCase);
    }
}
