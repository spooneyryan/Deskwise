using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Deskwise.Core.Windowing;
using Microsoft.Win32;

namespace Deskwise.Touch;

/// <summary>A touchscreen, and the display Windows sends its touches to.</summary>
/// <param name="DevicePath">Its device path (\\?\HID#…), the name Windows' touch mapping is stored under.</param>
/// <param name="Monitor">The display its touches go to, by its GDI name (\\.\DISPLAY2), if Windows says.</param>
public sealed record TouchScreen(string DevicePath, string Name, int Contacts, string? Monitor);

/// <summary>
/// Finds touchscreens and changes which display each one's touches go to: the setting Windows' Tablet PC Settings
/// "Setup" changes. Windows keeps it under HKLM, so changing it needs administrator permission; an elevated copy of
/// Deskwise (<c>--map-touch</c>) writes it and restarts the touch device so Windows reads it again.
/// </summary>
static class TouchScreens
{
    const string MappingKey = @"SOFTWARE\Microsoft\Wisp\Pen\Digimon";
    /// <summary>The prefix Windows gives a touch device's entry (pen devices get "10-").</summary>
    const string TouchPrefix = "20-";

    public static List<TouchScreen> GetAll()
    {
        var list = new List<TouchScreen>();
        uint count = 0;
        try
        {
            if (!GetPointerDevices(ref count, null) || count == 0) return list;
            var devices = new POINTER_DEVICE_INFO[count];
            if (!GetPointerDevices(ref count, devices)) return list;
            foreach (var d in devices.Take((int)count))
            {
                if (d.pointerDeviceType != POINTER_DEVICE_TYPE_TOUCH) continue;
                var path = DevicePathOf(d.device);
                if (path is null || list.Any(t => t.DevicePath.Equals(path, StringComparison.OrdinalIgnoreCase))) continue;
                string name = string.IsNullOrWhiteSpace(d.productString) ? "Touchscreen" : d.productString.Trim();
                list.Add(new TouchScreen(path, name, d.maxActiveContacts, MonitorName(d.monitor)));
            }
        }
        catch (EntryPointNotFoundException) { /* no pointer API: no touch */ }
        return list;
    }

    /// <summary>The GDI names (\\.\DISPLAY2) of the displays that touchscreens send their touches to.</summary>
    public static HashSet<string> TouchMonitors() =>
        GetAll().Where(t => t.Monitor is not null).Select(t => t.Monitor!).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>A display's device interface path (\\?\DISPLAY#…), which is how Windows' touch mapping names it.</summary>
    public static string? MonitorInterfacePath(string gdiName)
    {
        var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
        return EnumDisplayDevices(gdiName, 0, ref dd, EDD_GET_DEVICE_INTERFACE_NAME) && dd.DeviceID.Length > 0 ? dd.DeviceID : null;
    }

    /// <summary>The display path Windows has stored for this touchscreen, if any. Reading needs no permission.</summary>
    public static string? StoredMapping(string devicePath)
    {
        using var key = Registry.LocalMachine.OpenSubKey(MappingKey);
        return key?.GetValue(TouchPrefix + devicePath) as string;
    }

    /// <summary>\\?\HID#VID_0484&amp;PID_5750&amp;Col01#9&amp;2a1cc0d1&amp;0&amp;0000#{…} → HID\VID_0484&amp;PID_5750&amp;COL01\9&amp;2A1CC0D1&amp;0&amp;0000</summary>
    public static string InstanceIdFromPath(string path)
    {
        var s = path.StartsWith(@"\\?\") ? path[4..] : path;
        int guid = s.LastIndexOf("#{", StringComparison.Ordinal);
        if (guid > 0) s = s[..guid];
        return s.Replace('#', '\\').ToUpperInvariant();
    }

    /// <summary>
    /// Asks Windows to send this touchscreen's touches to <paramref name="monitor"/>. Windows asks for administrator
    /// permission. Returns what happened, in words, once Windows reports the new display (or gives up waiting).
    /// </summary>
    public static async Task<(bool Ok, string Message)> MapAsync(TouchScreen screen, MonitorInfo monitor)
    {
        var target = MonitorInterfacePath(monitor.DeviceName);
        if (target is null) return (false, $"Couldn't find {monitor.Title}'s device.");
        Process? p;
        try
        {
            p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--map-touch \"{screen.DevicePath}\" \"{target}\"")
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
            });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // the person said no
        {
            return (false, "Not changed: Windows needs administrator permission for this setting.");
        }
        if (p is null) return (false, "Couldn't start the change.");
        await p.WaitForExitAsync();
        int code = p.ExitCode;
        p.Dispose();
        if (code is not (0 or 3010 or 4)) return (false, code == 3 ? "Not changed: that isn't a touchscreen or display Windows knows." : $"Windows didn't save the change (code {code}).");

        // The touchscreen restarts; wait for it to come back and report where its touches go now.
        for (int i = 0; i < 40; i++)
        {
            await Task.Delay(250);
            var now = GetAll().FirstOrDefault(t => t.DevicePath.Equals(screen.DevicePath, StringComparison.OrdinalIgnoreCase));
            if (now?.Monitor is { } m && m.Equals(monitor.DeviceName, StringComparison.OrdinalIgnoreCase))
                return (true, $"Done: its touches now go to {monitor.Title}.");
        }
        return (false, code == 3010 || code == 4
            ? "Saved. Windows needs a restart (or unplugging and replugging the touchscreen's USB cable) to use it."
            : "Saved, but Windows hasn't switched yet. Unplug and replug the touchscreen's USB cable, or sign out and in.");
    }

    /// <summary>
    /// <c>Deskwise --map-touch &lt;device path&gt; &lt;display path&gt;</c>, run as administrator: stores the mapping where
    /// Windows keeps it and restarts the touchscreen so Windows reads it. Exit codes: 0 done, 4 saved but the device
    /// didn't restart (3010 when Windows says it needs a reboot), 3 a path that isn't a present touchscreen or display.
    /// </summary>
    public static int ApplyMapping(string devicePath, string displayPath)
    {
        // Only a touchscreen that's here now, and a display that's connected now.
        if (!GetAll().Any(t => t.DevicePath.Equals(devicePath, StringComparison.OrdinalIgnoreCase))) return 3;
        if (!Monitors.GetAll().Any(m => string.Equals(MonitorInterfacePath(m.DeviceName), displayPath, StringComparison.OrdinalIgnoreCase))) return 3;
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(MappingKey, writable: true);
            key.SetValue(TouchPrefix + devicePath, displayPath, RegistryValueKind.String);
        }
        catch (Exception) { return 2; }
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"), $"/restart-device \"{InstanceIdFromPath(devicePath)}\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            };
            using var p = Process.Start(psi)!;
            p.StandardOutput.ReadToEnd();
            p.WaitForExit(15000);
            return p.ExitCode == 0 ? 0 : p.ExitCode == 3010 ? 3010 : 4;
        }
        catch (Exception) { return 4; }
    }

    /// <summary>Opens Windows' own touch setup, which asks you to touch the screen it shows.</summary>
    public static void OpenWindowsSetup() =>
        Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "MultiDigiMon.exe"), "-touch") { UseShellExecute = true });

    static string? DevicePathOf(IntPtr device)
    {
        uint size = 0;
        GetRawInputDeviceInfo(device, RIDI_DEVICENAME, null, ref size);
        if (size == 0) return null;
        var sb = new System.Text.StringBuilder((int)size + 1);
        return GetRawInputDeviceInfo(device, RIDI_DEVICENAME, sb, ref size) > 0 ? sb.ToString() : null;
    }

    static string? MonitorName(IntPtr monitor)
    {
        if (monitor == IntPtr.Zero) return null;
        var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
        return GetMonitorInfo(monitor, ref mi) ? mi.szDevice : null;
    }

    const int POINTER_DEVICE_TYPE_TOUCH = 3;
    const uint RIDI_DEVICENAME = 0x20000007, EDD_GET_DEVICE_INTERFACE_NAME = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct POINTER_DEVICE_INFO
    {
        public uint displayOrientation;
        public IntPtr device;
        public int pointerDeviceType;
        public IntPtr monitor;
        public uint startingCursorId;
        public ushort maxActiveContacts;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 520)] public string productString;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX
    {
        public int cbSize;
        public int l, t, r, b, wl, wt, wr, wb;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", SetLastError = true)] static extern bool GetPointerDevices(ref uint count, [Out] POINTER_DEVICE_INFO[]? devices);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint GetRawInputDeviceInfo(IntPtr device, uint command, System.Text.StringBuilder? data, ref uint size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplayDevices(string device, uint index, ref DISPLAY_DEVICE dd, uint flags);
}
