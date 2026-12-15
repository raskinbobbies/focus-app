using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace FocusApp;

/// The global hotkeys (docs/PLAN.md, Keyboard): Alt+` switches views and opens the search, Ctrl+Alt+1…9
/// switch to view N, Ctrl+Alt+0 shows all windows. Ctrl+Alt+Space opens the search (the quick switcher)
/// too, as a backup that needs no reading of Alt: over an elevated window, or without Alt+`.
/// Registered on a message-only window. A key another
/// app already took is logged and skipped; the rest still work. Ctrl+Alt is AltGr on many layouts
/// (German, Polish, Nordic: AltGr+7 types {), so a digit whose AltGr combination types a character in
/// any installed keyboard layout is not registered: taking it would stop every app from typing it.
/// Checked at start and again on each input-language change (HotkeyDigits), so a layout installed later
/// counts from the first switch to it.
/// Alt+` and Alt+Shift+` (CycleNext, CyclePrev) cycle views like Alt+Tab. The key is the one left of 1
/// by position (scan code 0x29: ` on US, ^ on German, ½ on Nordic), mapped in the foreground app's
/// layout and mapped again when the foreground changes, the shell reports a layout change, or the key
/// is pressed. Only a punctuation key (VK_OEM_*) is taken: on Japanese keyboards 0x29 is the IME's
/// Hankaku/Zenkaku key. No character check: Alt alone doesn't change what a key types, AltGr
/// (Ctrl+Alt) doesn't fire a MOD_ALT hotkey, and the hotkey eats the key-down before a dead key starts.
/// While Focus runs, Alt+that key belongs to Focus in every app.
/// A hotkey another app holds (or an older Focus still exiting) is tried again on a later foreground
/// change, at most every RetryMs, so it starts working once that app lets it go.
/// Ctrl+Alt+G saves a glitch report. Space and G are given up for AltGr like the digits.
/// Every hotkey is given up while a Hands off or unknown app, or a full-screen one, is in front (HotkeyGate,
/// owner 2026-12-07), so the key reaches it, and taken back when another window comes to the front.
public sealed class Hotkeys : IDisposable
{
    public const int Switcher = HotkeyIds.Switcher;
    /// Ctrl+Alt+digit: the id is DigitBase + the digit (0 = Show all windows).
    public const int DigitBase = HotkeyIds.DigitBase;
    /// Alt+` and Alt+Shift+`.
    public const int CycleNext = HotkeyIds.CycleNext, CyclePrev = HotkeyIds.CyclePrev;
    /// Alt+Q: the overview (9a). Only with the setting on and no Hands off or unknown app in front (WantHotkey, checked
    /// on each foreground change), so such an app keeps its Alt+Q. Office's Search box key too: the setting frees it.
    public const int Overview = HotkeyIds.Overview;
    const uint VK_Q = 0x51;
    bool _overviewOn;
    SwitcherShortcut _switcherShortcut;

    const int WM_HOTKEY = 0x0312, WM_INPUTLANGCHANGE = 0x0051, HSHELL_LANGUAGE = 8;
    const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_NOREPEAT = 0x4000;
    /// The scan code of the key left of 1, whatever it types.
    const uint ScanLeftOf1 = 0x29;
    const uint VK_SPACE = 0x20, VK_0 = 0x30, VK_G = 0x47;
    public const int Glitch = HotkeyIds.Glitch;
    const int RetryMs = 3000;

    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll")] static extern bool RegisterShellHookWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool DeregisterShellHookWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int RegisterWindowMessage(string name);

    readonly HwndSource _window;
    /// The hotkeys Windows gave Focus, with their key, so a quiet spell (HotkeyGate) can take them back.
    readonly Dictionary<int, (uint Vk, uint Mods, string Name)> _registered = new();
    /// While quiet: the Ctrl+Alt hotkeys given up for it (registered or waiting on a retry), taken back after.
    bool _quiet;
    readonly List<(int Id, uint Vk, uint Mods, string Name)> _quieted = new();
    readonly HashSet<string> _logged = new();
    /// Hotkeys another app had when Focus asked, tried again by RetryMissing. Not Alt+` (CycleNext),
    /// which CheckLayout retries itself because its key depends on the layout.
    readonly List<(int Id, uint Vk, uint Mods, string Name)> _missing = new();
    long _retryAt;
    readonly int _shellMsg;

    /// A registered hotkey was pressed (its id, and when, on Windows' message clock). Runs on the UI thread. Windows gives the foreground
    /// right to the process that receives WM_HOTKEY, so a handler may bring a Focus window to the front.
    public event Action<int, uint>? Pressed;

    /// Whether Windows gave Focus this hotkey (not another app's, not given up for AltGr). For Settings' key list.
    public bool IsRegistered(int id) => _registered.ContainsKey(id);

    /// True while the configured Quick Switcher shortcut is enabled but held by another app.
    public bool SwitcherConflict => _switcherShortcut != SwitcherShortcut.Off && _missing.Any(m => m.Id == HotkeyIds.Switcher);

    readonly Func<IReadOnlyDictionary<IntPtr, uint>> _heldPids;
    /// Runs only while the name of the window in front can't be read: looks again until it can, as no
    /// foreground change may come. Each look is a handle, a pid and the process list.
    readonly System.Windows.Threading.DispatcherTimer _again = new() { Interval = TimeSpan.FromMilliseconds(ExeNameCache.MaxAgeMs) };

    /// heldPids: the windows Focus holds, with their saved pids (HandsOff.Look).
    public Hotkeys(Func<IReadOnlyDictionary<IntPtr, uint>> heldPids, SwitcherShortcut switcherShortcut = SwitcherShortcut.CtrlAltSpace)
    {
        _heldPids = heldPids;
        _switcherShortcut = switcherShortcut;
        _again.Tick += (_, _) => CheckLayout(Native.GetForegroundWindow());
        // HWND_MESSAGE: a message-only window, never shown and not in any window list.
        _window = new HwndSource(new HwndSourceParameters("Focus hotkeys") { ParentWindow = new IntPtr(-3), Width = 0, Height = 0 });
        _window.AddHook(WndProc);
        // HSHELL_LANGUAGE: the app in front switched layout (Win+Space), which posts nothing to Focus.
        _shellMsg = RegisterWindowMessage("SHELLHOOK");
        if (!RegisterShellHookWindow(_window.Handle)) Store.Log("hotkeys: no shell hook; Alt+` follows a layout change on the next foreground change or press");
        CheckDigits(); // Ctrl+Alt+Space and Ctrl+Alt+G too
        CheckLayout(Native.GetForegroundWindow());
    }

    /// The installed layouts CheckDigits last looked at.
    HashSet<IntPtr>? _digitLayouts;

    /// The Ctrl+Alt hotkeys AltGr may type with: the digits, the active quick-switcher key (if any), and G (a glitch report).
    IEnumerable<(int Id, uint Vk, string Name)> AltGrKeys()
    {
        for (var d = 0; d < 10; d++) yield return (DigitBase + d, VK_0 + (uint)d, $"Ctrl+Alt+{d}");
        if (SwitcherShortcutRule.Key(_switcherShortcut) is { Vk: > 0, Label: { } label } k)
            yield return (Switcher, k.Vk, label);
        yield return (Glitch, VK_G, "Ctrl+Alt+G");
    }

    /// Each of AltGrKeys whose AltGr combination types nothing in any installed layout (HotkeyDigits.Blocks). Cheap
    /// when the installed layouts haven't changed. Not while quiet: looked at when the keys come back.
    void CheckDigits()
    {
        if (_window.IsDisposed || _quiet) return;
        var layouts = InstalledLayouts();
        var start = _digitLayouts == null;
        if (_digitLayouts != null && _digitLayouts.SetEquals(layouts)) return;
        _digitLayouts = layouts.ToHashSet();
        var keys = AltGrKeys().ToArray();
        var typed = new Dictionary<uint, (IntPtr Layout, string Text)>();
        foreach (var k in keys)
            if (layouts.Select(l => (Layout: l, Text: AltGrTypes(k.Vk, l))).FirstOrDefault(x => HotkeyDigits.Blocks(k.Vk, x.Text)) is { Text: { } t } x)
                typed[k.Vk] = (x.Layout, t);
        var taken = keys.Where(k => _registered.ContainsKey(k.Id) || _missing.Any(m => m.Id == k.Id)).Select(k => k.Vk).ToHashSet();
        var (giveUp, take) = HotkeyDigits.Plan(keys.Select(k => k.Vk), taken, typed.ContainsKey);
        foreach (var k in keys.Where(k => giveUp.Contains(k.Vk)))
        {
            if (_registered.Remove(k.Id)) UnregisterHotKey(_window.Handle, k.Id);
            _missing.RemoveAll(m => m.Id == k.Id);
        }
        foreach (var k in keys)
            if (typed.TryGetValue(k.Vk, out var t) && (start || giveUp.Contains(k.Vk)))
                Store.Log($"hotkey {k.Name} not registered: AltGr+{k.Name[9..]} types \"{t.Text}\" in keyboard layout {t.Layout.ToInt64():X}");
        foreach (var k in keys.Where(k => take.Contains(k.Vk)))
            if (Register(k.Id, k.Vk, k.Name) && !start)
                Store.Log($"hotkey {k.Name} registered: AltGr+{k.Name[9..]} types nothing in the keyboard layouts installed now");
    }

    /// Give every hotkey up while quiet (HotkeyGate), or take back the ones given up. Alt+` and Alt+Q follow in
    /// CheckLayout. A key another app took meanwhile waits on a retry as usual.
    void SetQuiet(bool quiet, string why)
    {
        if (quiet == _quiet) return;
        _quiet = quiet;
        Store.Log(quiet ? $"hotkeys given up: {why}" : "hotkeys taken back: another window is in front");
        if (quiet)
        {
            foreach (var (id, k) in _registered.Where(r => r.Key is not (CycleNext or CyclePrev or Overview)).ToList())
            {
                UnregisterHotKey(_window.Handle, id);
                _registered.Remove(id);
                _quieted.Add((id, k.Vk, k.Mods, k.Name));
            }
            _quieted.AddRange(_missing.Where(m => m.Id is not (Overview or CyclePrev)));
            _missing.RemoveAll(m => m.Id is not (Overview or CyclePrev));
            return;
        }
        foreach (var k in _quieted) Register(k.Id, k.Vk, k.Mods, k.Name);
        _quieted.Clear();
        CheckDigits(); // a layout installed while quiet
    }

    /// The virtual key Alt+`/Alt+Shift+` is registered for now; 0 when they aren't registered.
    uint _cycleVk;
    /// The layout and key CheckLayout last chose. Layout: null before the first, zero for the key all share.
    IntPtr? _cycleLayout;
    uint _cycleKey;
    /// Alt+` couldn't be registered for _cycleLayout's key (another app has it): retry when due.
    bool _cycleMissing;

    /// Alt+` moves the open switcher's highlight: the key stays where it is meanwhile.
    public Func<bool> Cycling { get; set; } = () => false;

    /// Reads the foreground window's Hands off, unknown, and full-screen state without changing hotkeys or timers.
    /// Zero new Win32 calls on a listed or unknown window (HotkeyGate.Quiet skips FullScreenInFront for them).
    (uint Thread, bool Own, ZSeen? Seen, bool Quiet) InspectForeground(IntPtr fg)
    {
        uint pid = 0;
        var thread = fg != IntPtr.Zero ? Native.GetWindowThreadProcessId(fg, out pid) : 0;
        var own = thread != 0 && pid == (uint)Environment.ProcessId;
        var heldPid = _heldPids().GetValueOrDefault(fg);
        var seen = HandsOff.LookPid(pid, heldPid); // before the thread is used
        var held = heldPid != 0 && heldPid == pid; // a tab's or popped-out app's window: never a game
        var quiet = HotkeyGate.Quiet(fg == IntPtr.Zero, own, held, seen, () => ViewOverlay.FullScreenInFront(fg));
        return (thread, own, seen, quiet);
    }

    /// True while a Hands off app, an unknown app, or a full-screen window Focus doesn't hold is in front (S1).
    /// UI-thread read with no hotkey registration or side effects.
    public bool IsQuietInFront() => InspectForeground(Native.GetForegroundWindow()).Quiet;

    /// Map the key left of 1 in fg's keyboard layout (each app thread may have its own) and register
    /// Alt+it and Alt+Shift+it for that key if it changed. Cheap when nothing changed. A Focus window
    /// in front counts with Focus's own layout, except while the cycle switcher is open (Cycling): its
    /// coming to the front must not move the key mid-cycle.
    /// With a Hands off window in front, or one whose name can't be read, its thread isn't asked: Alt+` stays
    /// only if the key is the same in every installed layout. Otherwise it's given up until another window is
    /// in front (or the name can be read: _again), so the game loses no other key. Since 2026-12-07 every key,
    /// Ctrl+Alt ones too, is given up meanwhile, and while a full-screen app is in front (SetQuiet).
    public void CheckLayout(IntPtr fg)
    {
        if (_window.IsDisposed) return;
        var due = Environment.TickCount64 >= _retryAt;
        var (thread, own, seen, quiet) = InspectForeground(fg);
        _again.IsEnabled = seen == ZSeen.Unknown;
        SetQuiet(quiet, HotkeyGate.Why(fg == IntPtr.Zero, own, seen));
        // Before the retry, so a missing Alt+Q isn't taken back while a Hands off app is in front.
        SetOverviewKey(!quiet && OverviewKeys.WantHotkey(_overviewOn, fg == IntPtr.Zero, own, seen));
        if (quiet) { DropCycle(); return; }
        if (due) RetryMissing();
        if (own && Cycling() && _cycleLayout != null) return;
        var from = AskRules.LayoutFrom(thread, own, seen);
        var hkl = from == AskRules.Layout.Front ? GetKeyboardLayout(thread) : IntPtr.Zero;
        if (hkl == IntPtr.Zero && from != AskRules.Layout.Shared) hkl = GetKeyboardLayout(0); // Focus's own (UI) thread's
        var why = "a Hands off or unknown app is in front, and the installed layouts don't share a punctuation key there";
        var vk = from == AskRules.Layout.Shared
            ? AskRules.SharedKey(InstalledLayouts().Select(l => CycleKey(l, out _))) : CycleKey(hkl, out why);
        if (hkl == _cycleLayout && vk == _cycleKey && !(_cycleMissing && due)) return;
        (_cycleLayout, _cycleKey) = (hkl, vk);
        _cycleMissing = false;
        if (vk != 0 && vk == _cycleVk) return;
        UnregisterCycle();
        if (vk == 0) { LogOnce($"hotkey Alt+` not registered in keyboard layout {hkl.ToInt64():X}: {why}"); return; }
        if (!Register(CycleNext, vk, MOD_ALT, "Alt+`"))
        {
            _cycleMissing = true;
            _retryAt = Environment.TickCount64 + RetryMs;
            return;
        }
        _cycleVk = vk;
        Register(CyclePrev, vk, MOD_ALT | MOD_SHIFT, "Alt+Shift+`");
        LogOnce($"hotkey Alt+` registered for vk 0x{vk:X2} in keyboard layout {hkl.ToInt64():X}");
    }

    void UnregisterCycle()
    {
        if (_cycleVk == 0) return;
        UnregisterHotKey(_window.Handle, CycleNext);
        UnregisterHotKey(_window.Handle, CyclePrev);
        _registered.Remove(CycleNext);
        _registered.Remove(CyclePrev);
        _missing.RemoveAll(m => m.Id == CyclePrev); // for the old key
        _cycleVk = 0;
    }

    /// Quiet: Alt+` given up, and chosen afresh once another window is in front.
    void DropCycle()
    {
        UnregisterCycle();
        _missing.RemoveAll(m => m.Id == CyclePrev);
        (_cycleLayout, _cycleKey, _cycleMissing) = (null, 0, false);
    }

    /// The shell said an app entered or left full screen (ABN_FULLSCREENAPP, which the view overlay's appbar gets):
    /// look again once it settles, so the keys come back when a game leaves full screen with no foreground change,
    /// and are given up when one goes full screen after taking the front. Without the overlay no notice comes: then
    /// only the next foreground change or press does (a first press over a game that went full screen in front is
    /// used up and does nothing).
    public void CheckSoon()
    {
        if (_checkPending || _window.IsDisposed) return;
        _checkPending = true;
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => { _checkPending = false; CheckLayout(Native.GetForegroundWindow()); },
            System.Windows.Threading.DispatcherPriority.Background);
    }

    bool _checkPending;

    /// Settings → Overview shortcut (Alt+Q) changed (or was read): Alt+Q follows it at once, for the window in front.
    public void SetOverviewOn(bool on)
    {
        _overviewOn = on;
        CheckLayout(Native.GetForegroundWindow());
    }

    /// Settings → Quick switcher shortcut changed (or was read): unregisters any existing switcher key,
    /// removes it from _missing and _quieted so Focus never fights another app for the old key, and registers
    /// the new key if enabled, not quiet, and not blocked by AltGr.
    public void SetSwitcherShortcut(SwitcherShortcut shortcut)
    {
        if (_window.IsDisposed) return;
        var same = shortcut == _switcherShortcut;
        _switcherShortcut = shortcut;
        if (same && (shortcut == SwitcherShortcut.Off
            || _registered.ContainsKey(HotkeyIds.Switcher)
            || _missing.Any(m => m.Id == HotkeyIds.Switcher)
            || _quieted.Any(q => q.Id == HotkeyIds.Switcher)))
            return;
        if (_registered.Remove(HotkeyIds.Switcher)) UnregisterHotKey(_window.Handle, HotkeyIds.Switcher);
        _missing.RemoveAll(m => m.Id == HotkeyIds.Switcher);
        _quieted.RemoveAll(q => q.Id == HotkeyIds.Switcher);
        if (SwitcherShortcutRule.Key(shortcut) is not { Vk: > 0, Label: { } label } k) return;
        var layouts = InstalledLayouts();
        if (layouts.Select(l => (Layout: l, Text: AltGrTypes(k.Vk, l))).FirstOrDefault(x => HotkeyDigits.Blocks(k.Vk, x.Text)) is { Text: { } t } blocked)
        {
            Store.Log($"hotkey {label} not registered: AltGr+{label[9..]} types \"{t}\" in keyboard layout {blocked.Layout.ToInt64():X}");
            return;
        }
        if (_quiet)
        {
            _quieted.Add((HotkeyIds.Switcher, k.Vk, MOD_CONTROL | MOD_ALT, label));
            return;
        }
        Register(HotkeyIds.Switcher, k.Vk, label);
    }

    /// Registers Alt+Q (Register: logged once, retried while another app has it) or gives it up, retry included.
    void SetOverviewKey(bool want)
    {
        var (register, unregister, dropRetry) = OverviewKeys.KeyPlan(want, _registered.ContainsKey(Overview), _missing.Any(m => m.Id == Overview));
        if (register) Register(Overview, VK_Q, MOD_ALT, "Alt+Q");
        if (unregister && _registered.Remove(Overview)) UnregisterHotKey(_window.Handle, Overview);
        if (dropRetry) _missing.RemoveAll(m => m.Id == Overview);
    }

    /// The virtual key at the position left of 1 in layout hkl, or 0 (with why) when it isn't a
    /// punctuation key there.
    public static uint CycleKey(IntPtr hkl, out string why)
    {
        const uint MAPVK_VSC_TO_VK_EX = 3;
        var vk = MapVirtualKeyEx(ScanLeftOf1, MAPVK_VSC_TO_VK_EX, hkl);
        why = IsPunctuationKey(vk) ? "" : $"the key left of 1 is vk 0x{vk:X2}, not a punctuation key";
        return why.Length == 0 ? vk : 0;
    }

    /// VK_OEM_1 (0xBA) … VK_OEM_102 (0xE2): the layout-dependent punctuation keys, which ` (VK_OEM_3)
    /// and its counterparts are. Not the IME keys (0x15-0x19, 0xF3/0xF4) or letters.
    public static bool IsPunctuationKey(uint vk) => vk is >= 0xBA and <= 0xE2;

    /// A hotkey was pressed: look at the window in front again (CheckLayout). False: the press does nothing, as
    /// an app whose keys Focus leaves alone is in front (an app went full screen with no foreground change, or the
    /// press was queued before the keys were given up), or it was the cycle key and the key left of 1 changed with
    /// a layout change nothing told Focus about (re-registered here: that press was another key).
    bool StillWanted(int id)
    {
        var vk = _cycleVk;
        CheckLayout(Native.GetForegroundWindow());
        if (_quiet) { Store.Log($"hotkey {id} ignored: a Hands off, unknown or full-screen app is in front"); return false; }
        if (id is not (CycleNext or CyclePrev) || vk != 0 && vk == _cycleVk) return true;
        Store.Log($"hotkey Alt+` ignored: the key left of 1 changed with the keyboard layout (now vk 0x{_cycleVk:X2}, layout {_cycleLayout ?? IntPtr.Zero:X})");
        return false;
    }

    /// Each "not registered" line once per session: the foreground changes all the time.
    void LogOnce(string line)
    {
        if (_logged.Add(line)) Store.Log(line);
    }

    /// What key vk, pressed with Alt held, types in this thread's layout without Alt (Shift and Caps Lock as
    /// they were when it was pressed), or null (SearchKeys.Typed). Flag 4 leaves the keyboard state alone,
    /// so no dead key is kept or lost.
    public static string? TypedWithAlt(uint vk)
    {
        const int VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LMENU = 0xA4, VK_RMENU = 0xA5, VK_LWIN = 0x5B, VK_RWIN = 0x5C;
        var state = new byte[256];
        if (vk == 0 || !GetKeyboardState(state)) return null;
        state[VK_MENU] = state[VK_LMENU] = state[VK_RMENU] = 0;
        var hkl = GetKeyboardLayout(0);
        var buf = new System.Text.StringBuilder(8);
        var n = ToUnicodeEx(vk, MapVirtualKeyEx(vk, 0 /* VK to scan code */, hkl), state, buf, buf.Capacity, 4, hkl);
        bool Down(int key) => (state[key] & 0x80) != 0;
        return SearchKeys.Typed(vk == CycleKey(hkl, out _), Down(VK_CONTROL), Down(VK_LWIN) || Down(VK_RWIN), n, buf.ToString());
    }

    [DllImport("user32.dll")] static extern bool GetKeyboardState(byte[] state);

    /// Every keyboard layout in the user's input list, and the thread's current one if the list is empty.
    static IntPtr[] InstalledLayouts()
    {
        var n = GetKeyboardLayoutList(0, null);
        var list = new IntPtr[Math.Max(n, 0)];
        if (n > 0) n = GetKeyboardLayoutList(n, list);
        return n > 0 ? list[..n] : [GetKeyboardLayout(0)];
    }

    [DllImport("user32.dll")] static extern int GetMessageTime();
    [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(uint thread);
    [DllImport("user32.dll")] static extern int GetKeyboardLayoutList(int count, IntPtr[]? list);
    [DllImport("user32.dll")] static extern uint MapVirtualKeyEx(uint code, uint mapType, IntPtr hkl);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int ToUnicodeEx(uint vk, uint scan, byte[] keyState, System.Text.StringBuilder buf, int size, uint flags, IntPtr hkl);

    /// What Ctrl+Alt (= AltGr) + vk types in layout hkl, or null if it types nothing printable. A dead key
    /// (e.g. AltGr+2 on Polish programmer's variants) counts too. Flag 4 leaves the keyboard state alone,
    /// so asking never disturbs typing.
    public static string? AltGrTypes(uint vk, IntPtr hkl)
    {
        const int VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LCONTROL = 0xA2, VK_RMENU = 0xA5;
        var state = new byte[256];
        state[VK_CONTROL] = state[VK_MENU] = state[VK_LCONTROL] = state[VK_RMENU] = 0x80;
        var buf = new System.Text.StringBuilder(8);
        var n = ToUnicodeEx(vk, MapVirtualKeyEx(vk, 0 /* VK to scan code */, hkl), state, buf, buf.Capacity, 4, hkl);
        if (n < 0) return buf.Length > 0 ? buf.ToString(0, 1) : "dead key";
        if (n == 0) return null;
        var text = buf.ToString(0, Math.Min(n, buf.Length));
        return text.Any(c => !char.IsControl(c)) ? text : null; // Ctrl+2 and the like give control codes
    }

    bool Register(int id, uint vk, string name) => Register(id, vk, MOD_CONTROL | MOD_ALT, name);

    bool Register(int id, uint vk, uint mods, string name)
    {
        if (RegisterHotKey(_window.Handle, id, mods | MOD_NOREPEAT, vk)) { _registered[id] = (vk, mods, name); return true; }
        LogOnce($"hotkey {name} (vk 0x{vk:X2}) not registered (error {Marshal.GetLastWin32Error()}): another app has it; trying again later");
        if (id != CycleNext && !_missing.Any(m => m.Id == id))
        {
            _missing.Add((id, vk, mods, name));
            _retryAt = Environment.TickCount64 + RetryMs;
        }
        return false;
    }

    /// Try the hotkeys another app had again (CheckLayout calls it when due).
    void RetryMissing()
    {
        if (_missing.Count == 0) return;
        foreach (var m in _missing.ToList())
        {
            if (!RegisterHotKey(_window.Handle, m.Id, m.Mods | MOD_NOREPEAT, m.Vk)) continue;
            _registered[m.Id] = (m.Vk, m.Mods, m.Name);
            _missing.Remove(m);
            Store.Log($"hotkey {m.Name} (vk 0x{m.Vk:X2}) registered on a retry");
        }
        _retryAt = Environment.TickCount64 + RetryMs;
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_INPUTLANGCHANGE || (msg == _shellMsg && _shellMsg != 0 && (wParam.ToInt32() & 0x7FFF) == HSHELL_LANGUAGE))
        {
            CheckDigits(); // a layout installed since may type a character with AltGr+digit
            CheckLayout(Native.GetForegroundWindow());
        }
        if (msg != WM_HOTKEY) return IntPtr.Zero;
        handled = true;
        var at = unchecked((uint)GetMessageTime());
        var id = wParam.ToInt32();
        if (!StillWanted(id)) return IntPtr.Zero;
        try { Pressed?.Invoke(id, at); }
        catch (Exception ex) { Store.Log($"hotkey {id} failed: {ex}"); }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_window.IsDisposed) return;
        _again.Stop();
        DeregisterShellHookWindow(_window.Handle);
        foreach (var id in _registered.Keys) UnregisterHotKey(_window.Handle, id);
        _registered.Clear();
        _missing.Clear();
        _quieted.Clear();
        _window.Dispose();
    }
}
