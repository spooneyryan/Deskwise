# Why Deskwise.exe is 78 MB

Measured 2026-12-14 on the self-contained single-file build:

```powershell
dotnet publish src\Deskwise\Deskwise.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o dist\Deskwise
```

The exe carries its own copy of .NET, so a friend can run it without installing anything.

- Unpacked, the contents come to 195 MB in 475 files.
- The exe stores them compressed, at 78 MB.
- Zipped with the readme, it's 72 MB.

## What's inside (unpacked sizes)

| Part | Size | What it's for |
|---|---|---|
| .NET runtime and base libraries | 82 MB | The engine, plus the libraries for JSON, collections and the like. The biggest are `System.Private.CoreLib` (15 MB) and `System.Private.Xml` (7 MB). |
| WPF | 45 MB | The switcher, the rules editor and the drag label. Includes `PresentationFramework` (15 MB) and its graphics and DirectX helpers. |
| WinForms | 27 MB | Only the tray icon and its right-click menu (`NotifyIcon`, `ContextMenuStrip`). |
| Windows SDK layer | 24 MB | `Microsoft.Windows.SDK.NET.dll`. Used only to read media sessions (`Windows.Media.Control`) for the ▶ and 🔊 badges. |
| Translations | 17 MB | .NET's own messages in 13 languages, in 221 satellite resource files. |
| **Deskwise itself** | **0.5 MB** | `Deskwise.dll` (216 KB) and `Deskwise.Core.dll` (75 KB), plus the launcher and config files. |

The exe compresses its contents to about 40% of their size, so roughly 0.4 × each unpacked figure is what that part adds to the exe.

## Ways to make it smaller (not done)

| Option | Saves in the exe | Cost |
|---|---|---|
| Leave out translations (`-p:SatelliteResourceLanguages=en`) | ~6 MB | None for English speakers. |
| Draw the tray icon with `Shell_NotifyIcon` and a WPF menu instead of WinForms | ~10 MB | About a day's work. AudioHotkeys uses WinForms' `NotifyIcon` too, so there's no ready-made code to reuse there. |
| Read media sessions through raw COM instead of the Windows SDK layer | ~9 MB | Fiddly to write. The app could then target plain `net10.0-windows`. |
| Framework-dependent build (`--self-contained false`) | the exe drops to under 1 MB | The friend must first install the ".NET 10 Desktop Runtime" (~55 MB, one time). |
| Trimming unused code (`PublishTrimmed`) | n/a | Not supported for WPF apps, so not an option. |

**Decision (2026-12-14):** keep the 78 MB self-contained build as it is.
