using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Deskwise.Core.Interop;

public sealed record DesktopInfo(int Index, Guid Id, string Name, bool IsCurrent)
{
    /// <summary>1-based number, as shown to users.</summary>
    public int Number => Index + 1;
}

/// <summary>
/// Talks to Explorer's virtual desktop implementation.
///
/// Reading which desktop a window is on uses the documented IVirtualDesktopManager.
/// Everything else (listing, switching, creating desktops, moving other apps' windows, pinning to
/// all desktops) needs the undocumented IVirtualDesktopManagerInternal family, whose interface IDs and
/// method order change between Windows builds. Instead of compiling against one build's interfaces,
/// this class calls through raw vtables and picks a known layout at startup by probing which
/// interface ID Explorer accepts. Adding support for a new build means adding a row to <see cref="Layouts"/>.
///
/// All calls must be made from the STA thread that created the instance.
/// </summary>
public sealed unsafe class VirtualDesktopService : IDisposable
{
    static readonly Guid CLSID_ImmersiveShell = new("C2F03A33-21F5-47FA-B4BB-156362A2F239");
    static readonly Guid CLSID_VDMInternal = new("C5E0CDCA-7B6E-41B2-9FC4-D93975CC467B");
    static readonly Guid CLSID_PinnedApps = new("B5A399E7-1C87-46B8-88E9-FC5747B171BD");
    static readonly Guid CLSID_VDManager = new("AA509086-5CA9-4C25-8F95-589D3C07B48A");
    static readonly Guid IID_IServiceProvider = new("6D5140C1-7436-11CE-8034-00AA006009FA");
    static readonly Guid IID_IApplicationViewCollection = new("1841C6D7-4F9D-42C0-AF41-8747538F10E5");
    static readonly Guid IID_IPinnedApps = new("4CE81583-1E4C-4632-A621-07A53543148F");
    static readonly Guid IID_IVDManager = new("A5CD92FF-29BE-454C-8D04-D82879FB3F1B");

    /// <summary>Vtable slot numbers of IVirtualDesktopManagerInternal per known Windows layout.</summary>
    sealed record Layout(string Name, Guid Iid, int GetCount, int MoveView, int GetCurrent, int GetDesktops,
                         int Switch, int Create, int Remove, int Find, int SetName);

    static readonly Layout[] Layouts =
    {
        new("Windows 11 24H2+", new("53F5CA0B-158F-4124-900C-057158060B27"), 3, 4, 6, 7, 9, 11, 13, 14, 16),
        new("Windows 11 22H2/23H2", new("A3175F2D-239C-4BD2-8AA0-EEBA8B0B138E"), 3, 4, 6, 7, 9, 10, 12, 13, 15),
    };

    static readonly Guid[] DesktopIids =
    {
        new("3F07F4BE-B107-441A-AF0F-39D82529072C"), // 22H2 (22621.2215+) and 24H2+
        new("536D3495-B208-4CC9-AE26-DE8111275BF8"), // 21H2 / early 22H2
    };

    // IApplicationView is IInspectable-based: 3 IUnknown + 3 IInspectable slots come first.
    const int View_SwitchTo = 7, View_GetAppUserModelId = 17;
    const int Collection_GetViewForHwnd = 6;
    const int Pinned_IsAppIdPinned = 3, Pinned_PinAppId = 4, Pinned_UnpinAppId = 5,
              Pinned_IsViewPinned = 6, Pinned_PinView = 7, Pinned_UnpinView = 8;
    const int Desktop_GetId = 4;

    IntPtr _shell, _vdmi, _views, _pinned, _vdManager;
    Layout? _layout;
    Guid _desktopIid;

    public string? LayoutName => _layout?.Name;
    public Guid DesktopIid => _desktopIid;
    public List<string> Diagnostics { get; } = new();
    public bool IsAvailable => _vdmi != IntPtr.Zero && _views != IntPtr.Zero;

    public VirtualDesktopService() => Connect();

    static IntPtr* V(IntPtr p) => *(IntPtr**)p;
    static void Release(ref IntPtr p) { if (p != IntPtr.Zero) { Marshal.Release(p); p = IntPtr.Zero; } }

    void Connect()
    {
        Diagnostics.Clear();
        int hr = Native.CoCreateInstance(CLSID_ImmersiveShell, IntPtr.Zero, Native.CLSCTX_LOCAL_SERVER, IID_IServiceProvider, out _shell);
        Diagnostics.Add($"ImmersiveShell: 0x{hr:X8}");
        if (hr != 0) return;

        foreach (var layout in Layouts)
        {
            hr = QueryService(CLSID_VDMInternal, layout.Iid, out var p);
            Diagnostics.Add($"IVirtualDesktopManagerInternal {layout.Iid} ({layout.Name}): 0x{hr:X8}");
            if (hr == 0) { _vdmi = p; _layout = layout; break; }
        }

        hr = QueryService(IID_IApplicationViewCollection, IID_IApplicationViewCollection, out _views);
        Diagnostics.Add($"IApplicationViewCollection: 0x{hr:X8}");
        hr = QueryService(CLSID_PinnedApps, IID_IPinnedApps, out _pinned);
        Diagnostics.Add($"IVirtualDesktopPinnedApps: 0x{hr:X8}");
        hr = Native.CoCreateInstance(CLSID_VDManager, IntPtr.Zero, Native.CLSCTX_ALL, IID_IVDManager, out _vdManager);
        Diagnostics.Add($"IVirtualDesktopManager (documented): 0x{hr:X8}");

        if (_vdmi != IntPtr.Zero) ProbeDesktopIid();
    }

    void ProbeDesktopIid()
    {
        var arr = GetDesktopArray();
        try
        {
            foreach (var iid in DesktopIids)
            {
                var g = iid;
                IntPtr d;
                int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, Guid*, IntPtr*, int>)V(arr)[4])(arr, 0, &g, &d);
                Diagnostics.Add($"IVirtualDesktop {iid}: 0x{hr:X8}");
                if (hr == 0) { Marshal.Release(d); _desktopIid = iid; return; }
            }
        }
        finally { Marshal.Release(arr); }
    }

    int QueryService(Guid service, Guid iid, out IntPtr obj)
    {
        IntPtr o;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, IntPtr*, int>)V(_shell)[3])(_shell, &service, &iid, &o);
        obj = hr == 0 ? o : IntPtr.Zero;
        return hr;
    }

    /// <summary>Re-acquires the COM objects, e.g. after Explorer restarts.</summary>
    public void Reconnect()
    {
        Dispose();
        Connect();
    }

    // RPC_S_SERVER_UNAVAILABLE, RPC_E_DISCONNECTED, RPC_S_CALL_FAILED: Explorer went away.
    static bool IsDisconnected(int hr) => hr is unchecked((int)0x800706BA) or unchecked((int)0x80010108) or unchecked((int)0x800706BE);

    T WithReconnect<T>(Func<T> f)
    {
        try { return f(); }
        catch (COMException e) when (IsDisconnected(e.HResult))
        {
            Reconnect();
            return f();
        }
    }

    void Require()
    {
        if (!IsAvailable)
            throw new InvalidOperationException("The virtual desktop API is not available on this Windows build. Run `deskwise diag` for details.");
    }

    static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }

    IntPtr GetDesktopArray()
    {
        IntPtr arr;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)V(_vdmi)[_layout!.GetDesktops])(_vdmi, &arr));
        return arr;
    }

    static Guid GetDesktopId(IntPtr desktop)
    {
        Guid id;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, int>)V(desktop)[Desktop_GetId])(desktop, &id));
        return id;
    }

    // ---------- Desktops ----------

    public IReadOnlyList<DesktopInfo> GetDesktops() => WithReconnect(() =>
    {
        Require();
        var current = GetCurrentDesktopId();
        var arr = GetDesktopArray();
        try
        {
            uint count;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)V(arr)[3])(arr, &count));
            var list = new List<DesktopInfo>((int)count);
            var iid = _desktopIid;
            for (uint i = 0; i < count; i++)
            {
                IntPtr d;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, Guid*, IntPtr*, int>)V(arr)[4])(arr, i, &iid, &d));
                try
                {
                    var id = GetDesktopId(d);
                    list.Add(new DesktopInfo((int)i, id, ReadDesktopName(id) ?? $"Desktop {i + 1}", id == current));
                }
                finally { Marshal.Release(d); }
            }
            return (IReadOnlyList<DesktopInfo>)list;
        }
        finally { Marshal.Release(arr); }
    });

    public Guid GetCurrentDesktopId() => WithReconnect(() =>
    {
        Require();
        IntPtr d;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)V(_vdmi)[_layout!.GetCurrent])(_vdmi, &d));
        try { return GetDesktopId(d); } finally { Marshal.Release(d); }
    });

    static string? ReadDesktopName(Guid id)
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            $@"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops\Desktops\{id:B}");
        return key?.GetValue("Name") as string is { Length: > 0 } s ? s : null;
    }

    IntPtr FindDesktop(Guid id)
    {
        IntPtr d;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)V(_vdmi)[_layout!.Find])(_vdmi, &id, &d));
        return d;
    }

    public void SwitchTo(Guid desktopId) => WithReconnect(() =>
    {
        Require();
        var d = FindDesktop(desktopId);
        try { Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)V(_vdmi)[_layout!.Switch])(_vdmi, d)); }
        finally { Marshal.Release(d); }
        return 0;
    });

    public Guid CreateDesktop() => WithReconnect(() =>
    {
        Require();
        IntPtr d;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)V(_vdmi)[_layout!.Create])(_vdmi, &d));
        try { return GetDesktopId(d); } finally { Marshal.Release(d); }
    });

    // ---------- Windows ----------

    /// <summary>Gets the Explorer "application view" for a top-level window, or zero if it has none.</summary>
    IntPtr GetView(IntPtr hwnd)
    {
        IntPtr view;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)V(_views)[Collection_GetViewForHwnd])(_views, hwnd, &view);
        if (IsDisconnected(hr)) Marshal.ThrowExceptionForHR(hr);
        return hr == 0 ? view : IntPtr.Zero;
    }

    /// <summary>Which desktop a window is on (documented API). Null if unknown.</summary>
    public Guid? GetWindowDesktopId(IntPtr hwnd)
    {
        if (_vdManager == IntPtr.Zero) return null;
        Guid id;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, int>)V(_vdManager)[4])(_vdManager, hwnd, &id);
        return hr == 0 && id != Guid.Empty ? id : null;
    }

    public bool MoveWindowToDesktop(IntPtr hwnd, Guid desktopId) => WithReconnect(() =>
    {
        Require();
        var view = GetView(hwnd);
        if (view == IntPtr.Zero) return false;
        try
        {
            var d = FindDesktop(desktopId);
            try
            {
                return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)V(_vdmi)[_layout!.MoveView])(_vdmi, view, d) == 0;
            }
            finally { Marshal.Release(d); }
        }
        finally { Marshal.Release(view); }
    });

    public bool IsWindowPinned(IntPtr hwnd) => WithReconnect(() =>
    {
        if (_pinned == IntPtr.Zero || _views == IntPtr.Zero) return false;
        var view = GetView(hwnd);
        if (view == IntPtr.Zero) return false;
        try
        {
            int pinned;
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int*, int>)V(_pinned)[Pinned_IsViewPinned])(_pinned, view, &pinned);
            return hr == 0 && pinned != 0;
        }
        finally { Marshal.Release(view); }
    });

    /// <summary>Shows (or stops showing) one window on all desktops.</summary>
    public bool SetWindowPinned(IntPtr hwnd, bool pinned) => WithReconnect(() =>
    {
        Require();
        var view = GetView(hwnd);
        if (view == IntPtr.Zero) return false;
        try
        {
            int slot = pinned ? Pinned_PinView : Pinned_UnpinView;
            return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)V(_pinned)[slot])(_pinned, view) == 0;
        }
        finally { Marshal.Release(view); }
    });

    public string? GetWindowAppId(IntPtr hwnd) => WithReconnect(() =>
    {
        if (_views == IntPtr.Zero) return null;
        var view = GetView(hwnd);
        if (view == IntPtr.Zero) return null;
        try
        {
            IntPtr s;
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)V(view)[View_GetAppUserModelId])(view, &s);
            if (hr != 0 || s == IntPtr.Zero) return null;
            var id = Marshal.PtrToStringUni(s);
            Marshal.FreeCoTaskMem(s);
            return id;
        }
        finally { Marshal.Release(view); }
    });

    /// <summary>Shows (or stops showing) every window of an app on all desktops ("Show windows from this app on all desktops").</summary>
    public bool SetAppPinned(string appId, bool pinned) => WithReconnect(() =>
    {
        Require();
        fixed (char* p = appId)
        {
            int slot = pinned ? Pinned_PinAppId : Pinned_UnpinAppId;
            return ((delegate* unmanaged[Stdcall]<IntPtr, char*, int>)V(_pinned)[slot])(_pinned, p) == 0;
        }
    });

    public bool IsAppPinned(string appId) => WithReconnect(() =>
    {
        if (_pinned == IntPtr.Zero) return false;
        fixed (char* p = appId)
        {
            int pinned;
            return ((delegate* unmanaged[Stdcall]<IntPtr, char*, int*, int>)V(_pinned)[Pinned_IsAppIdPinned])(_pinned, p, &pinned) == 0 && pinned != 0;
        }
    });

    /// <summary>Switches to the window's desktop and activates it, the way Task View does.</summary>
    public bool ActivateWindow(IntPtr hwnd) => WithReconnect(() =>
    {
        if (_views == IntPtr.Zero) return false;
        var view = GetView(hwnd);
        if (view == IntPtr.Zero) return false;
        try { return ((delegate* unmanaged[Stdcall]<IntPtr, int>)V(view)[View_SwitchTo])(view) == 0; }
        finally { Marshal.Release(view); }
    });

    public void Dispose()
    {
        Release(ref _vdmi);
        Release(ref _views);
        Release(ref _pinned);
        Release(ref _vdManager);
        Release(ref _shell);
        _layout = null;
    }
}
