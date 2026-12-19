using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Fractal PR 9a: Alt+Q on and off, the Hands off guard, the keys in the overview, where a click lands, and when
/// last-seen pictures are taken. ViewManager.Overview.cs and Hotkeys.cs (Win32) are pinned by source text.
public class OverviewKeysTests
{
    [Theory]
    [InlineData(true, false, false, ZSeen.Fine, true)]
    [InlineData(false, false, false, ZSeen.Fine, false)] // setting off: never registered
    [InlineData(false, true, true, ZSeen.Fine, false)]
    [InlineData(true, false, false, ZSeen.Listed, false)] // a Hands off app in front keeps its Alt+Q
    [InlineData(true, false, false, ZSeen.Unknown, false)] // so does one whose name can't be read
    [InlineData(true, false, false, ZSeen.HeldUnknown, true)]
    [InlineData(true, false, true, ZSeen.Fine, true)] // Focus's own window (the open overview: Alt+Q closes it)
    [InlineData(true, true, false, ZSeen.Fine, true)] // nothing in front
    [InlineData(true, false, false, null, false)] // gone
    public void HotkeyFollowsSettingAndFront(bool on, bool noWindow, bool own, ZSeen? seen, bool want)
    {
        Assert.Equal(want, OverviewKeys.WantHotkey(on, noWindow, own, seen));
        // A full-screen Hands off (or unknown) game in front: the buttons and Ctrl+wheel don't open it either.
        Assert.Equal(want || !on, OverviewKeys.MayOpen(noWindow, own, seen));
    }

    [Fact]
    public void OnByDefaultAndNoBackgroundCapturesWhenOff()
    {
        Assert.True(new Settings().OverviewShortcut);
        Assert.False(OverviewKeys.BackgroundCaptures(false, true)); // never with the setting off
        Assert.False(OverviewKeys.BackgroundCaptures(true, false)); // nor before the overview has been opened this run
        Assert.True(OverviewKeys.BackgroundCaptures(true, true));
        Assert.True(OverviewKeys.BackgroundCaptures(false, false, hasTaskbarTabs: true)); // multi-view taskbar previews stay fresh
        Assert.True(OverviewKeys.BackgroundCaptures(true, false, hasTaskbarTabs: true));
    }

    // 5 tiles, 3 to a row: 0 1 2 / 3 4.
    [Theory]
    [InlineData(OvKey.Right, 0, 1)]
    [InlineData(OvKey.Right, 4, 4)]
    [InlineData(OvKey.Left, 3, 2)]
    [InlineData(OvKey.Down, 1, 4)]
    [InlineData(OvKey.Down, 2, 2)] // nothing under it
    [InlineData(OvKey.Up, 4, 1)]
    public void ArrowsMoveInTheGrid(OvKey key, int from, int to) =>
        Assert.Equal((OvAct.Stay, to, ""), OverviewKeys.Press(key, null, from, "", 5, 3));

    [Fact]
    public void EnterPicksEscClearsThenCloses()
    {
        Assert.Equal((OvAct.Pick, 2, ""), OverviewKeys.Press(OvKey.Enter, null, 2, "", 5, 3));
        Assert.Equal(OvAct.Stay, OverviewKeys.Press(OvKey.Enter, null, 0, "zz", 0, 1).Act); // no match: nothing to pick
        Assert.Equal((OvAct.Stay, 0, ""), OverviewKeys.Press(OvKey.Escape, null, 1, "wo", 2, 2));
        Assert.Equal(OvAct.Close, OverviewKeys.Press(OvKey.Escape, null, 1, "", 2, 2).Act);
        Assert.Equal((OvAct.Pick, 4, ""), OverviewKeys.Press(OvKey.Enter, null, 9, "", 5, 3)); // clamped
    }

    [Fact]
    public void TypingFilters()
    {
        Assert.Equal((OvAct.Stay, 0, "wo"), OverviewKeys.Press(OvKey.None, "o", 3, "w", 5, 3));
        Assert.Equal((OvAct.Stay, 0, "w"), OverviewKeys.Press(OvKey.Back, null, 1, "wo", 2, 2));
        Assert.Equal((OvAct.Stay, 2, ""), OverviewKeys.Press(OvKey.None, "\b", 2, "", 5, 3)); // control text isn't typed
        Assert.Equal([0, 2], OverviewKeys.Matching(["Work", "Home", "homework"], "WORK"));
        Assert.Equal([0, 1, 2], OverviewKeys.Matching(["Work", "Home", "homework"], ""));
    }

    /// A click on a pane or a tile picks that view (9a: as it was); empty space picks none (back to where it opened).
    [Fact]
    public void ClickLandsOnItsView()
    {
        var tiles = new[]
        {
            new OvTile("a", new(0, 0, 100, 20), new(0, 20, 100, 60), [("p1", new(0, 20, 50, 60)), ("p2", new(50, 20, 50, 60))]),
            new OvTile("b", new(120, 0, 100, 20), new(120, 20, 100, 60), [("p3", new(120, 20, 100, 60))]),
        };
        Assert.Equal("a", OverviewKeys.PickedView(OverviewRules.Land(70, 40, OvCamera.Identity, tiles)));
        Assert.Equal("b", OverviewKeys.PickedView(OverviewRules.Land(130, 10, OvCamera.Identity, tiles))); // its name
        Assert.Null(OverviewKeys.PickedView(OverviewRules.Land(110, 40, OvCamera.Identity, tiles))); // the gap
    }

    /// Review-243c N1: a second capture of the same window waits for the running one, which then stores its picture.
    [Fact]
    public void OverlappingCaptureDoesNotMakeTheFirstLate()
    {
        var s = new LastSeenStore<int, string>();
        var a = s.Begin(1);
        Assert.True(s.Capturing(1)); // LastSeen.Capture returns before Begin for the overview's capture
        Assert.True(s.PutIf(1, a, "a", 10) && !s.Capturing(1));
        s.End(1, s.Begin(1)); // a capture that threw ends too
        Assert.False(s.Capturing(1));
    }

    static string Src([CallerFilePath] string me = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Focus"));
    static string Read(string file) => Regex.Replace(File.ReadAllText(Path.Combine(Src(), file)).ReplaceLineEndings("\n"), "//.*", "");

    static string Body(string src, string signature)
    {
        var body = src[src.IndexOf(signature, StringComparison.Ordinal)..];
        return body[(body.IndexOf('{') + 1)..].TrimStart();
    }

    /// The background refresh runs only while overview background captures or multi-view taskbar tabs are active.
    [Fact]
    public void RefreshOnlyWhileTheSettingIsOn()
    {
        var src = Read("ViewManager.Overview.cs");
        Assert.StartsWith("if (!OverviewKeys.BackgroundCaptures(Settings.Current.OverviewShortcut, _overviewOpened, _main?.HasTaskbarTabs == true) || Quitting) { _lastSeenTimer.Stop(); return; }",
            Body(src, "void RefreshLastSeen()"));
        Assert.Single(Regex.Matches(src, @"LastSeen\.Refresh\("));
        Assert.Single(Regex.Matches(src, @"_lastSeenTimer\.(IsEnabled =|Start\()"));
        Assert.Contains("_lastSeenTimer.IsEnabled = OverviewKeys.BackgroundCaptures(on, _overviewOpened, _main?.HasTaskbarTabs == true) && !Quitting;", src);
        // The capture skips a window already being captured, before Begin.
        var capture = Read("LastSeen.cs");
        Assert.True(capture.IndexOf("if (_pictures.Capturing(hwnd)) return", StringComparison.Ordinal) is var skip and > 0
            && skip < capture.IndexOf("var version = _pictures.Begin(hwnd);", StringComparison.Ordinal));
    }

    /// Opening checks the Hands off guard before anything else is done; Alt+Q follows WantHotkey on every foreground
    /// change, before the retry of missing keys, through Register (log once, retry).
    [Fact]
    public void GuardAndHotkeyArePinned()
    {
        var open = Body(Read("ViewManager.Overview.cs"), "public void ToggleOverview(string how)");
        int guard = open.IndexOf("if (!OverviewKeys.MayOpen(", StringComparison.Ordinal);
        Assert.True(guard > 0 && guard < open.IndexOf("LastSeen.OverviewOpening(", StringComparison.Ordinal)
            && guard < open.IndexOf("OverviewWindow.Open(", StringComparison.Ordinal));
        var keys = Read("Hotkeys.cs");
        var check = Body(keys, "public void CheckLayout(IntPtr fg)");
        int set = check.IndexOf("SetOverviewKey(!quiet && OverviewKeys.WantHotkey(_overviewOn, fg == IntPtr.Zero, own, seen));", StringComparison.Ordinal);
        Assert.True(set > 0 && set < check.IndexOf("if (due) RetryMissing();", StringComparison.Ordinal)
            && set < check.IndexOf("if (own && Cycling()", StringComparison.Ordinal));
        Assert.Contains("Register(Overview, VK_Q, MOD_ALT, \"Alt+Q\")", keys);
        Assert.Contains("const uint VK_Q = 0x51;", keys);
        Assert.Contains("else if (id == Hotkeys.Overview) ToggleOverview(\"Alt+Q\");", Read("ViewManager.GettingAround.cs"));
        // Giving Alt+Q up unregisters it and drops its retry, as KeyPlan says (review-251 B2b, B2c).
        Assert.StartsWith("""
            var (register, unregister, dropRetry) = OverviewKeys.KeyPlan(want, _registered.ContainsKey(Overview), _missing.Any(m => m.Id == Overview));
                    if (register) Register(Overview, VK_Q, MOD_ALT, "Alt+Q");
                    if (unregister && _registered.Remove(Overview)) UnregisterHotKey(_window.Handle, Overview);
                    if (dropRetry) _missing.RemoveAll(m => m.Id == Overview);
                }
            """.ReplaceLineEndings("\n"), Body(keys, "void SetOverviewKey(bool want)"));
        // The guard reads the window in front's pid and exe name only, and nothing else of it (review-251 B1).
        Assert.Equal([
            "var fg = Native.GetForegroundWindow();",
            "var pid = fg == IntPtr.Zero ? 0u : Native.GetPid(fg);",
            "var seen = fg == IntPtr.Zero || own ? (ZSeen?)ZSeen.Fine : HandsOff.LookPid(pid, HeldPids().GetValueOrDefault(fg));",
            "if (!OverviewKeys.MayOpen(fg == IntPtr.Zero, own, seen))"],
            open.Split('\n').Select(l => l.Trim()).Where(l => Regex.IsMatch(l, @"\bfg\b")));
    }

    [Theory]
    [InlineData(true, false, false, true, false, false)]
    [InlineData(true, true, false, false, false, false)]
    [InlineData(true, false, true, false, false, false)] // waiting on a retry: not registered twice
    [InlineData(false, true, false, false, true, false)]
    [InlineData(false, false, true, false, false, true)] // a pending retry is dropped, or it takes the key back
    [InlineData(false, false, false, false, false, false)]
    public void KeyPlanGivesUpRetryIncluded(bool want, bool registered, bool missing, bool reg, bool unreg, bool drop) =>
        Assert.Equal((reg, unreg, drop), OverviewKeys.KeyPlan(want, registered, missing));

    /// Review-251 B5-B7, B9 and M2: each of these lines is what makes its rule hold.
    [Fact]
    public void LeavingSettingAndPicturesArePinned()
    {
        var vm = Read("ViewManager.Overview.cs");
        Assert.StartsWith("Settings.Current.OverviewShortcut = on;\n        ApplyOverviewSetting();\n        return Settings.Current.Save();",
            Body(vm, "public bool SetOverviewShortcut(bool on)"));
        Assert.Contains("foreach (var h in hwnds) if (FindWindowTab(h) == null) LastSeen.Forget(h);", vm);
        Assert.Contains("if (e.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace)\n            ForgetSoon(", vm);
        var open = Body(vm, "public void ToggleOverview(string how)");
        Assert.Contains("_overviewOpened = true;\n        ApplyOverviewSetting();", open);
        Assert.Single(Regex.Matches(vm, @"_overviewOpened = true"));
        Assert.Contains("Deactivated += (_, _) => { if (!_closed && !_leaving && !_closingView) { _landed = null; Close(); } };", Read("OverviewWindow.cs"));
        // A capture that throws ends its version, on the UI thread (the catch may run on a pool thread).
        var capture = Read("LastSeen.cs");
        var failed = capture[capture.LastIndexOf("catch (Exception ex)", StringComparison.Ordinal)..];
        Assert.Contains("_ = ui.BeginInvoke(() => _pictures.End(hwnd, version));", failed[..failed.IndexOf("return", StringComparison.Ordinal)]);
        // Review-251b L1: Close is never called again while closing. L2: "opened" (background pictures) only past the guard.
        Assert.Contains("Closing += (_, _) => _leaving = true;", Read("OverviewWindow.cs"));
        Assert.True(open.IndexOf("_overviewOpened = true;", StringComparison.Ordinal)
            > open.IndexOf("if (!OverviewKeys.MayOpen(fg == IntPtr.Zero, own, seen))", StringComparison.Ordinal) + 1);
    }

    /// 9a-2: Ctrl+wheel over a tab bar only ever opens the overview (the rest of a touchpad burst never closes it or
    /// switches), and the pill's section toggles it like the chrome button.
    [Fact]
    public void CtrlWheelOnlyOpensAndPillToggles()
    {
        Assert.StartsWith("""
            if ((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == 0) return;
                        e.Handled = true;
                        OverviewAsked?.Invoke();
                    };
            """.ReplaceLineEndings("\n"), Body(Read("TabBar.xaml.cs"), "        PreviewMouseWheel += (_, e) =>"));
        var view = Read("ViewWindow.xaml.cs");
        Assert.Contains("bar.OverviewAsked += () => { if (OverviewWindow.Current == null) _views.ToggleOverview(\"Ctrl+wheel\"); };", view);
        Assert.Single(Regex.Matches(view, "OverviewAsked")); // its one subscriber, the guarded one above
        var pill = Read("ViewOverlay.xaml.cs");
        Assert.Contains("else if (_downPart == Part.Overview) { CloseList(); _views.ToggleOverview(\"pill\"); }", pill);
        Assert.Contains("_downPart = e.GetPosition(OverviewHalf).X >= 0 ? Part.Overview :", pill);
        // Review-253 M1: a button to UI Automation (SearchSection's peer reads the name), invoked through the same route.
        var xaml = Read("ViewOverlay.xaml");
        var section = xaml[xaml.IndexOf("<local:SearchSection x:Name=\"OverviewHalf\"", StringComparison.Ordinal)..];
        Assert.Contains("AutomationProperties.Name=\"Overview\"", section[..section.IndexOf('>')]);
        Assert.Contains("OverviewHalf.Invoked += () => { if (_closed || _pressed) return; CloseList(); _views.ToggleOverview(\"pill\"); };", pill);
        // L1: the wheel over it is swallowed; L2: Alt+Q in the tooltip only with the setting on.
        Assert.Contains(": Within(SearchHalf, screen) ? Part.Search : Within(OverviewHalf, screen) ? Part.Overview : Part.None;", pill);
        Assert.Contains("OverviewHalf.ToolTip = OverviewKeys.Tip(Settings.Current.OverviewShortcut);", pill);
    }
}
