using System.Runtime.InteropServices;

namespace FocusApp;

/// Which processes are playing (or recording) sound right now: an active session on any active audio
/// endpoint (Core Audio, IAudioSessionManager2), counted for the process's parents too. Efficiency mode
/// leaves those alone, since a player or a call in a hidden view is still working. Asked on a pool thread (MTA,
/// Efficiency.Audio); any thread works.
public static class AudioSessions
{
    static bool _failLogged;
    /// How far up the parent chain a playing process counts for its parents: Chromium, Electron and
    /// WebView2 apps play from a child audio-service process (browser > utility, or app > webview > utility).
    const int MaxParentLevels = 4;

    /// The pids with an active session, plus their parents up to MaxParentLevels (see AddParents; isHeld
    /// says which pids Focus holds in a view). Throws if Core Audio can't be asked, or no endpoint can (logged
    /// once): that answer isn't "nothing plays" (sweep 2 #1), so Efficiency keeps its last one. A failed endpoint
    /// among working ones is skipped (sweep 3, 2) and counted in failedDevices: the answer then lifts what it shows
    /// playing, but nothing new is throttled on it (review-296 S1, PerfRules.AudioMayThrottle). Every COM object is released before returning: this runs every few seconds.
    public static HashSet<uint> ActivePids(Func<uint, bool> isHeld, out int failedDevices)
    {
        var pids = new HashSet<uint>();
        int failed = 0, total = 0;
        failedDevices = 0;
        object? enumeratorObj = null;
        try
        {
            enumeratorObj = new MMDeviceEnumerator();
            var enumerator = (IMMDeviceEnumerator)enumeratorObj;
            foreach (var flow in new[] { eRender, eCapture })
            {
                IMMDeviceCollection? devices = null;
                try
                {
                    if (enumerator.EnumAudioEndpoints(flow, DEVICE_STATE_ACTIVE, out devices) is var hr and not 0)
                        throw Marshal.GetExceptionForHR(hr) ?? new InvalidOperationException($"0x{hr:X8}");
                    devices.GetCount(out var count);
                    total += (int)count;
                    for (uint i = 0; i < count; i++) if (!AddDevice(devices, i, pids)) failed++;
                }
                finally { Release(devices); }
            }
        }
        catch (Exception ex) { LogFailure(ex); throw; }
        finally { Release(enumeratorObj); }
        pids = PerfRules.AudioAnswer(pids, failed, total);
        failedDevices = failed;
        if (pids.Count > 0) AddParents(pids, isHeld);
        return pids;
    }

    /// One endpoint, read on even if another failed (unplugged mid-call, a broken driver). False: it failed.
    static bool AddDevice(IMMDeviceCollection devices, uint index, HashSet<uint> pids)
    {
        IMMDevice? device = null;
        object? managerObj = null;
        IAudioSessionEnumerator? sessions = null;
        try
        {
            if (devices.Item(index, out device) != 0) return false;
            var iid = typeof(IAudioSessionManager2).GUID;
            if (device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out managerObj) != 0 || managerObj is not IAudioSessionManager2 manager) return false;
            if (manager.GetSessionEnumerator(out sessions) != 0) return false;
            sessions.GetCount(out var n);
            for (var j = 0; j < n; j++)
            {
                object? session = null;
                try
                {
                    if (sessions.GetSession(j, out session) != 0 || session is not IAudioSessionControl2 control) continue;
                    // GetProcessId gives AUDCLNT_S_NO_SINGLE_PROCESS (a success code) for a shared session.
                    if (control.GetState(out var state) >= 0 && state == AudioSessionStateActive
                        && control.GetProcessId(out var pid) >= 0 && pid != 0 && !HandsOff.Pid(pid)) // Decision 18
                        pids.Add(pid);
                }
                finally { Release(session); }
            }
            return true;
        }
        catch (Exception ex) { LogFailure(ex); return false; }
        finally
        {
            Release(sessions);
            Release(managerObj);
            Release(device);
        }
    }

    static void Release(object? o)
    {
        try { if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); }
        catch { }
    }

    static void LogFailure(Exception ex)
    {
        if (!_failLogged) Store.Log($"efficiency: can't list audio sessions: {ex.Message}");
        _failLogged = true;
    }

    /// Adds each playing process's parents, a few levels up, but never past the app itself: the climb
    /// stops at the first pid Focus holds (that is the app; whatever launched it, say Steam or a terminal
    /// in another view, isn't playing), and at the first parent with a different exe name (Chromium and
    /// Electron children share the browser's exe; a launcher doesn't). The embedded-browser helpers in
    /// HelperExes are always hosted, so they count for the different exe above them (app > msedgewebview2,
    /// steam > steamwebhelper). A parent counts only if it started before its child, so a reused parent
    /// pid (the real parent ended) is never taken for it. If either start time can't be read (a sandboxed
    /// process refuses even a limited open), the parent still counts: the worst case is one process left
    /// unthrottled, never a playing one throttled.
    static void AddParents(HashSet<uint> pids, Func<uint, bool> isHeld)
    {
        var procs = Processes();
        foreach (var pid in pids.ToList())
        {
            if (isHeld(pid) || !procs.TryGetValue(pid, out var info)) continue;
            var child = pid;
            var childStart = Native.GetProcessStartTime(child);
            var chainExe = info.Exe;
            for (var level = 0; level < MaxParentLevels; level++)
            {
                var parent = procs[child].Parent;
                if (parent <= 4 || parent == child || !procs.TryGetValue(parent, out var p) || HandsOff.Pid(parent)) break; // Decision 18
                var sameExe = string.Equals(p.Exe, chainExe, StringComparison.OrdinalIgnoreCase);
                if (!sameExe && !HelperExes.Contains(chainExe)) break;
                var parentStart = Native.GetProcessStartTime(parent);
                if (childStart != 0 && parentStart != 0 && parentStart > childStart) break;
                pids.Add(parent);
                if (isHeld(parent)) break;
                child = parent;
                childStart = parentStart;
                chainExe = p.Exe;
            }
        }
    }

    /// Embedded-browser or helper exes that play sound for a host app with another exe name.
    static readonly HashSet<string> HelperExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedgewebview2.exe", "steamwebhelper.exe", "EpicWebHelper.exe", "QtWebEngineProcess.exe",
        "CefSharp.BrowserSubprocess.exe",
    };

    /// pid to parent pid and exe name for every process (Toolhelp32 snapshot: needs no process handle).
    static Dictionary<uint, (uint Parent, string Exe)> Processes()
    {
        var map = new Dictionary<uint, (uint, string)>();
        var snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == INVALID_HANDLE_VALUE) return map;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (var ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                map[e.th32ProcessID] = (e.th32ParentProcessID, e.szExeFile ?? "");
        }
        finally { CloseHandle(snap); }
        return map;
    }

    const uint TH32CS_SNAPPROCESS = 0x2;
    static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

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
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    const int eRender = 0, eCapture = 1;
    const uint DEVICE_STATE_ACTIVE = 1, CLSCTX_ALL = 0x17;
    const int AudioSessionStateActive = 1;

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IMMDeviceCollection devices);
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
        [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object o);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        // IAudioSessionManager
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, uint flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, uint flags, out IntPtr volume);
        // IAudioSessionManager2
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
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
        [PreserveSig] int GetGroupingParam(out Guid grouping);
        [PreserveSig] int SetGroupingParam(IntPtr grouping, IntPtr eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
        // IAudioSessionControl2
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint pid);
    }
}
