using Deskwise.Core.Engine;
using Deskwise.Core.Interop;
using Deskwise.Core.Rules;
using Deskwise.Core.Windowing;

namespace Deskwise.Cli;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        Native.UsePerMonitorDpi();
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var configPath = ConfigStore.DefaultPath;
        var rest = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--config" && i + 1 < args.Length) configPath = Path.GetFullPath(args[++i]);
            else rest.Add(args[i]);
        }
        var cmd = rest.Count > 0 ? rest[0].ToLowerInvariant() : "help";
        var a = rest.Skip(1).ToArray();
        try
        {
            return cmd switch
            {
                "diag" => Diag(),
                "desktops" => Desktops(),
                "monitors" => MonitorsCmd(),
                "list" => List(),
                "check" => Check(configPath),
                "run" => Run(configPath),
                "move" when a.Length == 2 => Move(a[0], a[1]),
                "pin" when a.Length == 1 => Pin(a[0], true),
                "unpin" when a.Length == 1 => Pin(a[0], false),
                "switch" when a.Length == 1 => Switch(a[0]),
                _ => Help(),
            };
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            return 1;
        }
    }

    static int Help()
    {
        Console.WriteLine("""
            deskwise <command>
              diag        check which virtual desktop interfaces work on this Windows build
              desktops    list virtual desktops
              monitors    list monitors and the numbers rules use for them
              list        list app windows with their desktop and monitor
              check       show what the rules would do to the open windows, without changing anything
              run         apply the rules and keep watching for new windows (Ctrl+C to stop)
              move <window> <desktop>   move windows to a desktop (number or name)
              pin <window>              show windows on all desktops
              unpin <window>            show windows on their current desktop only
              switch <desktop>          switch to a desktop (number or name)

            <window> is a handle (0x1A2B) or a process name (chrome). Options:
              --config <path>   config file (default: %APPDATA%\Deskwise\config.json)
            """);
        return 0;
    }

    static int Diag()
    {
        Console.WriteLine($"Windows {Environment.OSVersion.Version}");
        using var vd = new VirtualDesktopService();
        foreach (var line in vd.Diagnostics) Console.WriteLine("  " + line);
        Console.WriteLine(vd.IsAvailable
            ? $"OK: using layout '{vd.LayoutName}', IVirtualDesktop {vd.DesktopIid}"
            : "NOT AVAILABLE: no known IVirtualDesktopManagerInternal layout matched this build.");
        if (vd.IsAvailable) Desktops(vd);
        return vd.IsAvailable ? 0 : 2;
    }

    static RuleEngine CreateEngine(VirtualDesktopService vd, string configPath, bool dryRun)
    {
        Console.WriteLine($"Config: {configPath}");
        var engine = new RuleEngine(vd, ConfigStore.Load(configPath)) { DryRun = dryRun };
        engine.Log += m => Console.WriteLine($"{DateTime.Now:HH:mm:ss}  {m}");
        return engine;
    }

    static int Check(string configPath)
    {
        using var vd = new VirtualDesktopService();
        using var engine = CreateEngine(vd, configPath, dryRun: true);
        var config = engine.Config;
        foreach (var w in WindowEnumerator.GetAppWindows())
        {
            var r = config.Resolve(w);
            var parts = new List<string>();
            if (r.DesktopRule is { } d) parts.Add($"desktop={d.Desktop} [{d}]");
            if (r.MonitorRule is { } m) parts.Add($"monitor={m.Monitor} [{m}]");
            if (r.Group is { } g) parts.Add($"group={g}");
            if (r.HideFromSwitcher) parts.Add("hidden from switcher");
            if (parts.Count > 0) Console.WriteLine($"{w}\n    {string.Join("; ", parts)}");
        }
        Console.WriteLine("--- dry run:");
        engine.ApplyAll();
        return 0;
    }

    static int Run(string configPath)
    {
        using var vd = new VirtualDesktopService();
        if (!vd.IsAvailable) { Console.Error.WriteLine("Virtual desktop API unavailable; run `deskwise diag`."); return 2; }
        using var engine = CreateEngine(vd, configPath, dryRun: false);
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        engine.Start();
        Console.WriteLine("Watching windows. Ctrl+C to stop.");
        MessageLoop.Run(cts.Token);
        return 0;
    }

    static List<WindowInfo> FindWindows(string spec)
    {
        if (spec.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(spec[2..], System.Globalization.NumberStyles.HexNumber, null, out long h))
            return WindowInfo.From(new IntPtr(h)) is { } one ? [one] : [];
        var match = new WindowMatch { Process = spec };
        var found = WindowEnumerator.GetAppWindows().Where(match.IsMatch).ToList();
        if (found.Count == 0) Console.Error.WriteLine($"No app windows for '{spec}'.");
        return found;
    }

    static DesktopInfo? FindDesktop(VirtualDesktopService vd, string spec)
    {
        var all = vd.GetDesktops();
        var d = int.TryParse(spec, out int n) ? all.FirstOrDefault(x => x.Number == n)
                                              : all.FirstOrDefault(x => x.Name.Equals(spec, StringComparison.OrdinalIgnoreCase));
        if (d is null) Console.Error.WriteLine($"No desktop '{spec}'.");
        return d;
    }

    static int Move(string window, string desktop)
    {
        using var vd = new VirtualDesktopService();
        if (FindDesktop(vd, desktop) is not { } d) return 1;
        int failed = 0;
        foreach (var w in FindWindows(window))
        {
            bool ok = vd.MoveWindowToDesktop(w.Handle, d.Id);
            Console.WriteLine($"{(ok ? "moved" : "FAILED")}  {w} -> {d.Number} {d.Name}");
            if (!ok) failed++;
        }
        return failed == 0 ? 0 : 1;
    }

    static int Pin(string window, bool pin)
    {
        using var vd = new VirtualDesktopService();
        int failed = 0;
        foreach (var w in FindWindows(window))
        {
            bool ok = vd.SetWindowPinned(w.Handle, pin);
            Console.WriteLine($"{(ok ? (pin ? "pinned" : "unpinned") : "FAILED")}  {w}");
            if (!ok) failed++;
        }
        return failed == 0 ? 0 : 1;
    }

    static int Switch(string desktop)
    {
        using var vd = new VirtualDesktopService();
        if (FindDesktop(vd, desktop) is not { } d) return 1;
        vd.SwitchTo(d.Id);
        return 0;
    }

    static int Desktops() { using var vd = new VirtualDesktopService(); return Desktops(vd); }

    static int Desktops(VirtualDesktopService vd)
    {
        foreach (var d in vd.GetDesktops())
            Console.WriteLine($"{(d.IsCurrent ? "*" : " ")} {d.Number}  {d.Name,-20} {d.Id}");
        return 0;
    }

    static int MonitorsCmd()
    {
        foreach (var m in Monitors.GetAll()) Console.WriteLine(m);
        return 0;
    }

    static int List()
    {
        using var vd = new VirtualDesktopService();
        var desktops = vd.IsAvailable ? vd.GetDesktops() : [];
        var monitors = Monitors.GetAll();
        foreach (var w in WindowEnumerator.GetAppWindows())
        {
            var did = vd.GetWindowDesktopId(w.Handle);
            string desk = vd.IsWindowPinned(w.Handle) ? "all"
                : desktops.FirstOrDefault(d => d.Id == did)?.Number.ToString() ?? "?";
            var mon = Monitors.ForWindow(w.Handle)?.Number.ToString() ?? "?";
            Console.WriteLine($"desk {desk,-3} mon {mon}  {w}{(w.AppId is { } a ? $"  appid={a}" : "")}");
        }
        return 0;
    }
}
