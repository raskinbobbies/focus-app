using System.Runtime.InteropServices;

namespace FocusApp;

/// The overview's live pictures (fractal PR 8a): DWM thumbnails of held windows, drawn onto the overview window.
/// Register is the only place in Focus that calls DwmRegisterThumbnail (a test pins it). Nothing is registered
/// while no overview is open, and Dispose unregisters every one.
sealed class OverviewThumbs : IDisposable
{
    /// At most this many live pictures at once; the rest get their icon.
    public const int Max = 24;

    readonly IntPtr _dest;
    readonly Dictionary<WindowTab, IntPtr> _live = [];

    public OverviewThumbs(IntPtr dest) => _dest = dest;

    public bool IsLive(WindowTab tab) => _live.ContainsKey(tab);

    /// Gives the tab a live picture, or false: the tile shows its icon. The Hands off gate comes first, then the pid
    /// check as HideRule does it; only after both does anything else take the window's handle. A refusal from DWM
    /// (an admin window it won't share, say) is a false too.
    public bool Register(WindowTab tab, PreviewFacts facts)
    {
        if (OverviewRules.Preview(facts, Settings.Current.HandsOffApps) != Preview.Live) return false;
        var saved = tab.Saved.Pid;
        var pid = Native.GetPid(tab.Hwnd);
        if (saved == 0 || pid != saved || !AskRules.MayAsk(HandsOff.LookPid(pid, saved))) return false;
        if (_dest == IntPtr.Zero || _live.Count >= Max || _live.ContainsKey(tab)) return false;
        // Asked not to be captured, or unknown (IconicBitmaps.Protected fails closed): its icon, live included.
        if (IconicBitmaps.Protected(tab.Hwnd)) return false;
        if (DwmRegisterThumbnail(_dest, tab.Hwnd, out var thumb) != 0 || thumb == IntPtr.Zero) return false;
        _live[tab] = thumb;
        return true;
    }

    /// Draws the tab's picture over rect, in the overview window's physical pixels. Its client area only, so the
    /// app's own frame isn't drawn into the pane.
    public void Place(WindowTab tab, int left, int top, int right, int bottom)
    {
        if (!_live.TryGetValue(tab, out var thumb)) return;
        var p = new ThumbProps
        {
            Flags = RectDestination | Visible | Opacity | ClientAreaOnly,
            Destination = new Native.RECT { Left = left, Top = top, Right = right, Bottom = bottom },
            Opacity = 255, Visible = true, ClientAreaOnly = true,
        };
        DwmUpdateThumbnailProperties(thumb, ref p);
    }

    /// Drops one tab's picture: its tab left the view, or its window went.
    public void Unregister(WindowTab tab)
    {
        if (_live.Remove(tab, out var thumb)) DwmUnregisterThumbnail(thumb);
    }

    public void Dispose()
    {
        foreach (var thumb in _live.Values) DwmUnregisterThumbnail(thumb);
        _live.Clear();
    }

    const int RectDestination = 0x1, Opacity = 0x4, Visible = 0x8, ClientAreaOnly = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    struct ThumbProps
    {
        public int Flags;
        public Native.RECT Destination;
        public Native.RECT Source;
        public byte Opacity;
        [MarshalAs(UnmanagedType.Bool)] public bool Visible;
        [MarshalAs(UnmanagedType.Bool)] public bool ClientAreaOnly;
    }

    [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);
    [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(IntPtr thumb);
    [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref ThumbProps props);
}
