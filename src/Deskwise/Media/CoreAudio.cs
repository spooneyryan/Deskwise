using System.Runtime.InteropServices;

namespace Deskwise.Media;

/// <summary>One app's audio stream on one output device, as the volume mixer shows it.</summary>
public sealed record AudioSession(uint ProcessId, bool Active, float Peak, bool Muted);

/// <summary>
/// Reads the audio sessions of every active output device through Core Audio (the API behind the volume mixer), and
/// mutes them. Sessions belong to processes, not windows.
/// </summary>
public static class CoreAudio
{
    const int eRender = 0, DEVICE_STATE_ACTIVE = 1, CLSCTX_ALL = 23, AudioSessionStateActive = 1;

    public static List<AudioSession> GetSessions()
    {
        var list = new List<AudioSession>();
        ForEachSession((control, pid) =>
        {
            control.GetState(out int state);
            float peak = 0;
            bool muted = false;
            if (control is IAudioMeterInformation meter) meter.GetPeakValue(out peak);
            if (control is ISimpleAudioVolume volume) volume.GetMute(out muted);
            list.Add(new AudioSession(pid, state == AudioSessionStateActive, peak, muted));
        });
        return list;
    }

    /// <summary>Mutes or unmutes every session of the given processes, on every device. Returns how many changed.</summary>
    public static int SetMute(IReadOnlySet<uint> processIds, bool mute)
    {
        int n = 0;
        var ctx = Guid.Empty;
        ForEachSession((control, pid) =>
        {
            if (!processIds.Contains(pid) || control is not ISimpleAudioVolume volume) return;
            volume.SetMute(mute, ref ctx);
            n++;
        });
        return n;
    }

    static void ForEachSession(Action<IAudioSessionControl2, uint> visit)
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        var release = new List<object> { enumerator };
        try
        {
            if (enumerator.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, out var devices) != 0) return;
            release.Add(devices);
            devices.GetCount(out uint deviceCount);
            for (uint d = 0; d < deviceCount; d++)
            {
                if (devices.Item(d, out var device) != 0) continue;
                release.Add(device);
                var iid = typeof(IAudioSessionManager2).GUID;
                if (device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var o) != 0) continue;
                release.Add(o);
                var manager = (IAudioSessionManager2)o;
                if (manager.GetSessionEnumerator(out var sessions) != 0) continue;
                release.Add(sessions);
                sessions.GetCount(out int count);
                for (int i = 0; i < count; i++)
                {
                    if (sessions.GetSession(i, out var control) != 0) continue;
                    release.Add(control);
                    if (control.IsSystemSoundsSession() == 0) continue; // S_OK means it is the system sounds session
                    control.GetProcessId(out uint pid);
                    if (pid == 0) continue;
                    try { visit(control, pid); } catch (COMException) { /* the session just ended */ }
                }
            }
        }
        catch (COMException) { /* no audio service, or a device went away mid-way */ }
        finally
        {
            foreach (var r in release) if (r is not null && Marshal.IsComObject(r)) Marshal.ReleaseComObject(r);
        }
    }

    // ---------- COM declarations (Windows SDK mmdeviceapi.h, audiopolicy.h, endpointvolume.h) ----------

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        // (GetDefaultAudioEndpoint, GetDevice and the notification methods follow; not used)
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        // IAudioSessionManager
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, int flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, int flags, out IntPtr volume);
        // IAudioSessionManager2
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, out IAudioSessionControl2 session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        // IAudioSessionControl
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr name, IntPtr eventContext);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr eventContext);
        [PreserveSig] int GetGroupingParam(out Guid param);
        [PreserveSig] int SetGroupingParam(IntPtr param, IntPtr eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
        // IAudioSessionControl2
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint pid);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference(bool optOut);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float peak);
    }
}

/// <summary>
/// Parent processes, to trace audio back to a window's process: Chrome, Edge and Firefox play sound from helper
/// processes they start, and WebView2 apps (Teams, …) from msedgewebview2.exe.
/// </summary>
public sealed class ProcessTree
{
    readonly Dictionary<uint, uint> _parent = new();
    readonly Dictionary<uint, long> _started = new();

    public bool Knows(uint pid) => _parent.ContainsKey(pid);

    public static ProcessTree Snapshot()
    {
        var tree = new ProcessTree();
        var snap = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return tree;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (bool ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                tree._parent[e.th32ProcessID] = e.th32ParentProcessID;
        }
        finally { CloseHandle(snap); }
        return tree;
    }

    /// <summary>
    /// The first of <paramref name="pid"/> and its ancestors that is in <paramref name="owners"/>, or null.
    /// A parent that started after its child is a different process that reused the number, so the walk stops there.
    /// </summary>
    public uint? FindOwner(uint pid, IReadOnlySet<uint> owners)
    {
        long childStart = StartTime(pid);
        for (int depth = 0; depth < 8; depth++)
        {
            if (owners.Contains(pid)) return pid;
            if (!_parent.TryGetValue(pid, out var parent) || parent == 0 || parent == pid) return null;
            long parentStart = StartTime(parent);
            if (parentStart == 0 || (childStart != 0 && parentStart > childStart)) return null;
            pid = parent;
            childStart = parentStart;
        }
        return null;
    }

    long StartTime(uint pid)
    {
        if (_started.TryGetValue(pid, out var t)) return t;
        return _started[pid] = ReadStartTime(pid);
    }

    static long ReadStartTime(uint pid)
    {
        var h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == IntPtr.Zero) return 0;
        try { return GetProcessTimes(h, out long created, out _, out _, out _) ? created : 0; }
        finally { CloseHandle(h); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr h, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
}
