# Deskwise

A Windows 11 desktop manager and window switcher:

- **Rules** put windows on a particular virtual desktop, on all desktops, or on a particular monitor, matched by
  app, window title (e.g. a Chrome window on one site), window class, AppUserModelID or exe path.
- **Sticky monitors**: everything on a chosen monitor shows on every desktop, so switching desktops only changes
  the other monitors.
- **Instant desktop switching** (`instantDesktopSwitch`): Windows slides every monitor when you change desktop,
  sticky ones too, and has no per-monitor setting. With this on, Deskwise takes over Ctrl+Win+Left/Right and
  switches without the slide, as do the switcher and rules that `follow`. Task View, touchpad swipes and the
  taskbar still slide.
- **New windows on one monitor** (`newWindowsOn`): new windows open on the primary monitor (or another one, or the
  one with the mouse) wherever the app would have put them. A rule that picks a monitor still wins, a tab dragged
  out of a browser stays where it's dropped, dialogs stay by their window, and an app that's just starting keeps its
  windows where it remembers them unless `newWindowsIncludeStartup` is on. Set it in *Settings → Monitors → New windows*.
- **Switcher** replaces Win+Tab: every window from every desktop as live previews, grouped by your rules, with
  some apps hidden, type-to-filter, and a desktop strip. It shows everything in one place, split into a section
  per monitor, or opens on every monitor with that monitor's windows. Right-click a window to move it or to make a
  rule for it. Each group can have its own size, or be listed as just icons and titles.
- **Touchscreens**: shows which display a touchscreen's touches go to, and changes it (a Windows setting, with an
  administrator prompt), for when touching one screen moves the pointer on another.

It uses Windows' own virtual desktops (switching, Task View and the taskbar keep working as before), driven
through Explorer's internal COM interfaces.

## Projects

| Path | What |
| --- | --- |
| `src/Deskwise.Core` | Virtual desktop interop, window enumeration, monitors, config model, rule engine |
| `src/Deskwise` | Tray app: rule engine, Win+Tab switcher, config hot reload |
| `src/Deskwise.Cli` | `deskwise` command line: diagnostics, dry runs, one-off moves |

Build with .NET 10 (`dotnet build Deskwise.sln`), or open `Deskwise.sln` in Visual Studio.

## Running

Start `src/Deskwise/bin/Debug/net10.0-windows/Deskwise.exe` (from the project folder, or give its full path). It sits in the tray; left-click opens the switcher,
right-click has *Settings…*, *Pause rules*, *Recent activity* and *Utilities* (*Open config file*, *Start with Windows* and
*Remove Deskwise from this PC…*).

**Settings window.** *Settings…* in the tray menu (or `Deskwise.exe --edit`) opens a window with a page list on the left: *Rules* (the rule list and editor), *Switcher* (shortcut, previews, how groups look), *Quick view* (its size and which windows it lists), *Desktops*, *Monitors* (sticky monitors, new windows, touchscreens) and *Advanced*. One Save at the bottom covers every page. On the Rules page you build rules:
- Fill a rule in from an open window.
- Pick desktops and monitors by name from drop-downs.
- See which open windows a rule matches as you type.
- Reorder rules and turn them on and off.
- Set sticky monitors on the *Monitors* page and switcher options on the *Switcher* page.

*Save* applies the rules immediately, to open windows too. Only what you changed is applied: a window you've moved by
hand stays put unless a rule now sends it somewhere else. While rules are paused nothing moves, and resuming catches up.
The window uses the system's light or dark theme.

*Find a setting*, above the page list (or Ctrl+F), finds settings on every page by name. Use the arrows and Enter, or
click one, and Deskwise goes to its page and outlines it for a moment. A rule's settings are shown for the selected rule.

**Switcher.** Win+Tab (or a left-click on the tray icon) opens it. Type to filter, use the arrows or Tab to
move, and press Enter or click to switch. While it's open, Alt+Tab (Alt+Shift+Tab back) moves the highlight
the way Windows' Alt+Tab does, and letting go of Alt switches to the highlighted window. Delete or
middle-click or the X on its card closes a window, Ctrl+1–9 switches desktop and Esc cancels. The gear at the top right
opens the settings.

**Links.** A link clicked in another app opens as a tab in whichever browser window you used last, even one on
another monitor, and a tab can't be moved afterwards. So Deskwise can be the app Windows gives links to: on the
*Monitors* page choose *Set up Deskwise for links*, then pick Deskwise for HTTP and HTTPS in Windows' default
apps (only you can make that choice). For each link, Deskwise brings forward your most recent browser window on
the chosen monitor (`linksOn`, or the `newWindowsOn` monitor) so the link opens as a tab there; with no browser
window there, it opens a new one and moves it there. The link goes to the browser that was your default when you
set this up (`linkBrowser` overrides it). If Deskwise is moved or deleted while it is the default, links stop
opening until you set it up again or choose your browser in Windows' default apps.

**Two views, two shortcuts.** That switcher is the *full view*. The *quick view* is a single strip of the
current desktop's windows, most recent first, with no search, groups or desktop buttons: hold the keys, press Tab
(Shift+Tab back) to move, let go to switch. On the *Switcher* page, Alt+Tab and Win+Tab can each open Windows'
Alt+Tab, Windows' Task View, the quick view or the full view. Alt+Tab is Windows' own and Win+Tab the full view
unless you change them. On the *Quick view* page you can set how wide it may get (more windows than fit start another
row), the size of its cards, and whether they are live previews, icons or just titles. You can also choose how many
windows it lists, whether it takes in other desktops, only the monitor you're working on, or skips minimized windows,
and which apps to always leave out (or only their windows with a certain title). Those stay in the full view. Deskwise builds
the switcher out of sight when it starts, so the first open is as quick as the rest.

Drag a card onto a desktop button at the top right to move that window to that desktop. While you drag,
*New desktop* and *All desktops* buttons appear too. The switcher stays open on the moved window, so you can
move several in a row. Dropping anywhere else, or pressing Esc, cancels the drag.

Cards show what's making sound. A speaker marks a window playing sound (crossed out when its app is muted). A
play or pause sign marks a media player, and it's highlighted on the one your keyboard's play/pause key controls.
Hover over it for the track. Sound comes from apps, not windows, so when an app has several windows (Chrome),
the media title picks the window: the window's title, or for a tab in the background, the tab names. If nothing
matches, every window of that app gets the badge, and its tooltip says so.

*Show each app's icon big* (Settings → Switcher, under *Show live previews*) puts the app's icon, three times the
caption's size, in the bottom-left corner of each live preview. A minimized window has no preview, so it keeps its
small icon. The big icons are drawn in a see-through layer above the switcher, because Windows draws the live
previews over the switcher's own content.

**How groups look.** Each group can be shown at its own size (from 45% to 125%), and with live previews or *as
text*: one compact row per window with its icon and title. Right-click a window and use *Show the "…" group*, or
set it under *How groups look* on the Switcher page. "Windows" is the group of windows no rule groups.

**Only the most recent few.** A group can show just its most recent windows (3, 5, 8 or 10; any number in the
config file) with a *Show all* button beside its name for the rest. *Show 5* folds it back, Ctrl+E does the same
for the highlighted window's group, and typing in the search box searches every window, shown or not. A group
opened up folds back the next time the switcher opens. Set it in the same two places as the group's size.

Right-click a window (or press the menu key or Shift+F10) for:
- **Sound and media**, when it has them: *Pause*/*Play* and *Next track* for its player, *Mute*/*Unmute* the app
  (all its windows, as in the volume mixer).
- **This window, now:** *Move to desktop*, *Show on all desktops*, *Move to monitor*, *Close window*.
- **Show the "*group*" group:** its size, and live previews or text only, for every window in the group.
- **Always for *app*:** saves a rule for every window of that app: which desktop and monitor it opens on,
  *Keep it there*, its switcher group, or *Hide from switcher*. Windows already open follow it too. Choosing *Wherever it opens* and *No group* again removes
  the rule.
- **Always for "*site*" in *browser*:** the same for browser windows whose title contains the site's name, taken
  from the end of the page title ("… | Printables.com").
- *Open this rule in the editor…* for anything more, such as matching on a different part of the title.

A new rule from the menu goes above the broader rules that also match the window, so it takes effect. If an
earlier rule still wins, a notification names it. Like the editor, the menu rewrites the config file (keeping
`config.json.bak`).

The rules live in `%APPDATA%\Deskwise\config.json`, which is created with disabled examples on first run. You can also
edit the file by hand; saved changes are picked up and applied automatically. Saving from the editor rewrites the file without
your comments, and the previous version is kept as `config.json.bak`. A log is written next to it (`deskwise.log`).
Use `--config <path>` to run with another file.

## Removing Deskwise

There is no installer: Deskwise is the one exe, and it can live in any folder. Start with Windows and the link
setup remember that folder, so move the exe before turning them on, not after.

To remove it, choose *Utilities → Remove Deskwise from this PC…* in the tray menu. It turns off Start with Windows, takes
Deskwise out of the apps that can open links, asks whether to delete your rules and settings, quits, and shows
Deskwise.exe in Explorer for you to delete. It doesn't undo Windows settings you changed through Deskwise, such as
which display a touchscreen goes to. If Deskwise was your app for links, Windows asks which browser to use the
next time you click one.

When Deskwise isn't running, `Deskwise.exe --uninstall` does the same. `--uninstall --quiet` asks nothing and
keeps the settings, and with `--delete-settings` it deletes them too. Only `config.json`, `config.json.bak` and
`deskwise.log` are deleted, then the folder if it's left empty. The exit code is 0 when everything was removed, 1
when something wasn't, and 2 when Deskwise is running.

## Config

```jsonc
{
  "rules": [
    // Discord follows you to every desktop.
    { "match": { "process": "Discord" }, "desktop": "all", "group": "Chat" },

    // A Chrome window showing YouTube opens on the "Media" desktop and the small monitor.
    { "match": { "process": "chrome", "title": "YouTube" }, "desktop": "Media", "monitor": 2 },

    // Topaz always goes back to the main monitor, even if dragged away.
    { "match": { "process": "Topaz*" }, "monitor": "primary", "enforce": true },

    // Keep Settings out of the switcher.
    { "match": { "process": "SystemSettings" }, "hide": true }
  ],
  "stickyMonitors": [2],
  "switcher": {
    "enabled": true, "winTab": "full", "altTab": "quick", "hotkey": "", "groupBy": "rule", "allDesktops": true, "thumbnails": true,
    "monitors": "one", "showOn": "cursor", "monitorSections": true, "largeIcons": true,
    "groups": {
      "Google Chrome": { "scale": 0.6, "style": "previews" },
      "Chat": { "scale": 1, "style": "text" }
    }
  },
  "applyOnStartup": true,
  "createMissingDesktops": false,
  "instantDesktopSwitch": true,
  "newWindowsOn": "primary"
}
```

`newWindowsOn` takes `"primary"`, a monitor number, a device name or `"mouse"`; leave it out for wherever the app
puts them. Windows count as new if they were created after Deskwise started, so an app restored from the tray
isn't moved. New tabs open inside an existing browser window, so they go wherever that window is.

**match** (every field given must match)

| Field | Matching |
| --- | --- |
| `process` | exe name without `.exe`, case-insensitive, `*`/`?` wildcards |
| `title` | regex anywhere in the title, case-insensitive |
| `class` | window class, wildcards |
| `appId` | regex on the window's AppUserModelID (Chrome sets `Chrome`; installed PWAs get their own) |
| `path` | full exe path, wildcards |

**Rule settings.** For each setting, the first matching rule that sets it wins.

| Setting | Meaning |
| --- | --- |
| `desktop` | `3` (number), `"Media"` (name) or `"all"` |
| `monitor` | `1` (the primary is always 1; others left to right), `"primary"`, `"secondary"`, or a device name like `"DISPLAY2"` |
| `enforce` | `false`: place the window when it opens, then leave it alone. `true`: put it back whenever it is moved, restored or retitled |
| `position` | where on its monitor: `"maximized"`, `"left"`, `"right-third"`, `"top-left"`… or `"x,y,width,height"` in percent |
| `follow` | switch to the rule's desktop when it sends a new window there |
| `group` | switcher group name |
| `hide` | leave out of the switcher |
| `disabled` | turn the rule off without deleting it |

**Switcher settings**

| Setting | Meaning |
| --- | --- |
| `winTab` | what Win+Tab opens: `"full"`, `"quick"`, `"taskview"` (Windows' own) or `"alttab"` (Windows' Alt+Tab, staying open) |
| `altTab` | what Alt+Tab opens: `"alttab"` (Windows' own), `"quick"`, `"full"` or `"taskview"` |
| `quick` | the quick view: `width` (the widest it gets, in percent of the monitor, 20 to 100, default 85), `size` (of its cards, 0.4 to 1.5, default 0.8), `show` (how many windows, the most recent; leave out for all), `style` (`"previews"`, `"icons"` or `"text"`; leave out to follow `thumbnails`), `allDesktops`, `activeMonitor` (only the monitor of the window you're in, and open there), `skipMinimized`, and `exclude`: windows to leave out, each matched as in a rule, e.g. `[{ "process": "Discord" }, { "process": "chrome", "title": "YouTube" }]`. An older `quickActiveMonitor` still works |
| `hotkey` | an extra shortcut for the full view, e.g. `"Ctrl+Alt+Space"`; empty for none. In older configs `"Win+Tab"` here meant what `"winTab": "full"` means now |
| `groupBy` | `"rule"` (rule groups, the rest together), `"app"`, `"desktop"` or `"none"` |
| `allDesktops` | include windows from other desktops |
| `thumbnails` | live previews instead of icons |
| `monitors` | `"one"`: one switcher with every window. `"each"`: a switcher on every monitor, showing that monitor's windows |
| `showOn` | where it opens (with `"each"`, the one you type into): `"cursor"`, `"active"` (monitor of the window you're in), `"primary"` or a monitor number |
| `monitorSections` | with `"one"`, split the windows into a section per monitor, each under a divider |
| `largeIcons` | the app's icon, three times as big, in the corner of each live preview |
| `appearance` | `theme` (`"dark"`, `"light"`, `"black"`, `"auto"`), `accent` (a colour or `"windows"`), `background`, `cards`, `text` (`"#RRGGBB"` or a name; left out, the theme's), `opacity` (0.3 to 1), `blur`, `blurAmount` (2 to 60, default 30), `corners` (0 to 16) |
| `groups` | by group name (any case): `scale` (1 is normal, 0.3 to 2) `style`, `"previews"` or `"text"` (icon and title only), and `show`: how many of its most recent windows to show before a *Show all* button (leave out for all) |

**Monitor names.** Under *Names* on the Monitors page, give a monitor a name such as Main or Touch;
*Show which is which* puts each one's name and number on it for a few seconds. The name is shown in the
switcher, its right-click menu, the activity log and the lists in Settings, and anywhere a monitor is named it
can be used in place of its number (`"monitor": "Touch"`). Names are kept by Windows' device name
(`"monitorNames": { "DISPLAY2": "Touch" }`), so they stay with the monitor if the numbers change. A name can't
be a number or a word that already picks a monitor (primary, secondary, mouse…).

**Appearance.** Under *Appearance* on the Switcher page: a theme (dark, light, black, or following Windows),
the accent, background, card and text colours, how see-through the switcher is, whether what's behind is blurred
and how strongly, and how round the corners are, with a small likeness of the switcher that changes as you pick. In the config
file it is `switcher.appearance`, e.g. `{ "theme": "light", "accent": "windows", "opacity": 0.8, "corners": 14 }`.
See-through uses Windows 11's own frame over the whole switcher, so live previews keep working. Frosted is
drawn by Deskwise: Windows' own blur has one strength (and its newer backdrop goes flat grey whenever the
switcher hasn't the focus), so as the switcher opens Deskwise reads the band of the screen it will cover,
shrinks and blurs it by the blur amount (how far the blur reaches, in pixels; 30 is about Windows' own), and
lays it under the background colour. Reading the screen runs while the switcher builds its cards, so it opens
no slower. The picture is still: something moving behind the switcher stays as it was when it opened. The cards stay more solid than the background so they stay readable. A new look takes effect the
next time the switcher opens; Deskwise rebuilds it, unseen, after each save.

**Desktop shortcuts.** On the *Desktops* page, pick the keys that, held with a number from 1 to 9, switch to
that desktop, and another set that sends the window you're in there (optionally going with it). They work
anywhere. Off by default. In the config file:
`"desktopKeys": { "switch": "Ctrl+Win", "move": "Ctrl+Win+Shift", "moveFollows": true }`. A window shown on every
desktop can't be sent to one.

**Size and place.** A rule can also say where on its monitor a window goes: `"position"` is `"maximized"`,
`"left"`, `"right"`, `"top"`, `"bottom"`, `"left-third"`, `"middle-third"`, `"right-third"`, `"left-two-thirds"`,
`"right-two-thirds"`, a corner (`"top-left"`…), `"center"`, or `"x,y,width,height"` in percent of the screen
(`"25,0,50,100"` is the middle half). It applies on the rule's monitor, or wherever the window opens, once when
the window opens, or every time it is moved with `enforce`. Deskwise allows for the invisible borders Windows
gives windows, so halves and thirds meet without gaps.

**Putting windows back.** With *Put windows back where they were…* on the *Monitors* page (`"restoreLayout": true`),
Deskwise notes every window's place every two seconds, per arrangement of monitors. When the arrangement changes
and comes back (a monitor unplugged, a PC waking with its displays re-detected), it waits for things to settle and
puts the windows back, maximized ones included; minimized windows stay minimized and return to their old place
when restored. It remembers only while it runs and only windows that were open before the change.

**Rules for links.** While Deskwise is the app Windows gives links to, `linkRules` (the *Rules for certain sites*
list on the *Monitors* page) send some sites elsewhere: each has a `match` (`"github.com"` covers its subdomains;
with a slash, `"google.com/maps"`, it is the start of the address; `*` is anything) and any of `browser` (a path
or a program name such as `"msedge"`), `profile` (a Chrome, Edge, Brave or Vivaldi profile folder such as
`"Profile 1"`) and `monitor`. The first that fits wins. With a profile, the browser puts the link in that
profile's own last window, wherever it is; only a window it newly opens is moved to the monitor.

**Touchscreens.** Windows decides which display a touchscreen's touches land on, and sometimes picks the wrong
one. The Monitors page lists each touchscreen and the display its touches go to (that display is also marked
"touchscreen" in the monitor lists). Pick another and press *Apply*. Windows asks for administrator permission,
because it keeps this setting for all users: an elevated copy of Deskwise (`--map-touch`) stores it where Windows'
own *Tablet PC Settings → Setup* does, and restarts the touchscreen so Windows uses it. Deskwise then waits until
Windows reports the new display, and says if it hasn't. *Windows' touch setup…* opens Windows' own version, where
you touch the screen it names. This isn't part of the config file.

**Matching Chrome on a site.** Chrome's window title is the active tab's title. A title rule therefore matches
a window when it *opens* on that site: title changes during its first 15 seconds count. Switching tabs later
won't make a normal browsing window jump desktops, unless the rule has `enforce`. For a site you keep open,
use Chrome's *Cast, save and share → Install page as app* (or a shortcut with `--app=https://…`). That gives
the site a window of its own, whose title is always that site.

## Command line

```
deskwise diag                     which virtual desktop interfaces work on this Windows build
deskwise desktops | monitors      what rules can refer to
deskwise list                     every app window with its desktop and monitor
deskwise check [--config f]       dry run: which rules match which windows and what would move
deskwise run [--config f]         the rule engine without the tray app
deskwise move chrome Media        one-off moves; also pin / unpin / switch
```

For development, `Deskwise.exe --config <file> --render-editor out.png` renders the rules editor off-screen,
without taking focus, to `out.png` and `out.settings.png`. It also writes `out.png.txt`, reporting whether the
config survives a load and save through the editor unchanged, and whether the settings search finds every setting and
goes to it (`out.search.png`, `out.found.png`).
`--render-switcher out.png` does the same for the switcher in both monitor layouts (`out.one-1.png`,
`out.each-N.png`), the quick view (`out.quick.png`, `out.quick-monitor.png`; `out.quick-narrow.png`, `out.quick-text.png` and `out.quick-icons.png` with some of its settings, which it also checks) and its right-click menu (`out.menu.png`). It also uses the menu's rule items on a copy of the
config and checks that undoing them restores it, and that the gear opens the settings. Both renders can run while Deskwise is running and touch no
windows.
`--render-tray out.png` draws the tray menu and its *Utilities* submenu (`out.utilities.png`).
`--render-media out.png` opens the switcher off-screen, waits for the sound and media badges and writes what each
window got (`out.png.txt`), a picture and the media window's menu. `--media-probe out.txt` lists the raw audio
sessions, media sessions and window app IDs. `--test-mute App` mutes a silent app's audio and puts it back.
`--test-links out.txt` checks which browser window a link would go to, with made-up windows; it opens nothing.
`--probe-backdrop out.txt` shows test windows for a few seconds and reads the screen to see which ways of
making a window see-through work on this PC.
`--test-see-through out.txt` opens the real switcher, red and half solid, over a green window, and reads
the screen: solid, clear and frosted, on a first and a second open; then over sharp stripes, that a light blur
keeps them, lined up with the screen, and a strong one smooths them, and how long opening and taking the picture take.
`--test-extras out.txt` checks the appearance (including a see-through window on screen), desktop shortcut keys (no desktop is switched), sizing and placing a window,
applying changed rules to an open window, putting windows back, and link rules; it shows a small window of its own for a few seconds.
`--test-alt-tab out.txt` sends Alt+Tab and Ctrl+Win+arrow presses through the keyboard hook (claimed, so nothing
switches) and checks what comes out. `--render-looks out.png` shows the switcher with big icons on, one group at 60% and one as text, checks the cards
and icons, and tries the menu's group items on a copy of the config. `--test-touch out.txt` lists touchscreens and
where their touches go, and checks the stored mapping reads back as Deskwise would write it (it changes nothing).
`--test-drag out.txt` drags a test window of its own over every desktop
button, then drops it on another desktop, on *All desktops* and back, checking where Windows says it is each
time (`out.png` shows the switcher mid-drag). `--test-new-windows out.txt` runs the rule engine with `newWindowsOn`
set to the primary monitor while a second Deskwise process opens windows on another monitor, and checks that only the
plain new one moves (not one opened during start-up, one a rule places, a dialog, or one hidden and shown again).

## How it works and caveats

- **Virtual desktops.** Reading a window's desktop uses the documented `IVirtualDesktopManager`. Moving other
  apps' windows, pinning, switching and creating desktops need Explorer's undocumented
  `IVirtualDesktopManagerInternal`, whose interface IDs and method order change between Windows releases.
  `VirtualDesktopService` calls it through raw vtables and picks a known layout at startup (24H2+, 22H2/23H2).
  If a future Windows update breaks it, `deskwise diag` shows which part failed, and the fix is a new row in
  `Layouts`. Verified on build 26300.
- **Win+Tab.** Win+Tab can only be taken over with a low-level keyboard hook (RegisterHotKey refuses shell keys).
  Like every unelevated hook, it doesn't see keys while an administrator window has focus; Task View opens then.
  The same goes for moving elevated windows between monitors.
- Monitors are numbered by Deskwise (primary = 1, then left to right), not by Windows' display numbers, which can
  change after driver updates.
- Quitting Deskwise unpins windows it pinned because of a sticky monitor; rule placements stay as they are.
