using FocusApp;
using Xunit;
using static FocusApp.StrayRule;

namespace Focus.Tests;

/// Owner report, fractal-f: the popped-out AI view's Claude window sat over the main window's Entertainment view
/// after a restart, and the wheel over the view pill to AI didn't bring AI's window forward.
public class StrayRuleTests
{
    static readonly IntPtr Main = 10, Ai = 20, Claude = 30, Game = 40;

    [Fact]
    public void AVisibleWindowOfAViewNotOnScreenIsHidden()
    {
        Assert.True(Hide(visible: true, hostShowsView: false, hostShown: true, showingAll: false, viaHelper: false));
        Assert.True(Hide(visible: true, hostShowsView: true, hostShown: false, showingAll: false, viaHelper: false));
        Assert.False(Hide(visible: true, hostShowsView: true, hostShown: true, showingAll: false, viaHelper: false));
        Assert.False(Hide(visible: false, hostShowsView: false, hostShown: true, showingAll: false, viaHelper: false));
        Assert.False(Hide(visible: true, hostShowsView: false, hostShown: true, showingAll: true, viaHelper: false));
        Assert.False(Hide(visible: true, hostShowsView: false, hostShown: true, showingAll: false, viaHelper: true));
    }

    [Fact]
    public void HiddenIsLoggedOnlyWhenTheHideTookEffect()
    {
        Assert.EndsWith("[claude] of a view not on screen was visible, hidden", HideLine("restore", "claude", true, "Hidden", false));
        Assert.EndsWith("not hidden (OtherPid)", HideLine("restore", "claude", false, "OtherPid", true));
        Assert.EndsWith("not hidden (shown again)", HideLine("view switch", "claude", true, "Hidden", true));
    }

    [Fact]
    public void TheFocusWindowInFrontOfAHostIsFoundInZOrder()
    {
        var others = new HashSet<IntPtr> { Main };
        Assert.Equal(Main, FrontOver([Game, Main, Claude, Ai], Ai, others)); // AI's window under the main one
        Assert.Equal(IntPtr.Zero, FrontOver([Claude, Ai, Main], Ai, others)); // AI in front
        Assert.Equal(IntPtr.Zero, FrontOver([Main], Ai, others));             // not in the list: nothing to say
    }

    [Fact]
    public void ARestoreBehindAnotherFocusWindowTakesNoKeyboard()
    {
        Assert.Equal("restore", RestoreCause(IntPtr.Zero));
        Assert.Equal(BehindCause, RestoreCause(Main));
    }

    // The owner's case and M1's: what happens to the restored app window when its view window is behind another.
    [Fact]
    public void WhereTheRestoredWindowGoesWhenItsViewWindowIsBehind()
    {
        // Another app (a game, a Hands off app) has the foreground: nothing moves, no Focus window is raised.
        Assert.Equal(Behind.Nothing, AfterBehindRestore(frontOver: true, foregroundWasRestored: false, foregroundWasFocus: false, restoredAboveFront: true));
        // The app came up in front with the keyboard: its own view window comes up under it; the main window is
        // never raised over the window that has the keyboard.
        Assert.Equal(Behind.LiftHost, AfterBehindRestore(true, foregroundWasRestored: true, foregroundWasFocus: false, restoredAboveFront: true));
        // Focus has the foreground and the app put its window over the main one: it goes under the main one.
        Assert.Equal(Behind.SinkUnderFront, AfterBehindRestore(true, false, foregroundWasFocus: true, restoredAboveFront: true));
        Assert.Equal(Behind.Nothing, AfterBehindRestore(true, false, foregroundWasFocus: true, restoredAboveFront: false));
        // The view window is in front: the restore works as before.
        Assert.Equal(Behind.Nothing, AfterBehindRestore(frontOver: false, true, true, true));
    }

    // Review-285 R1: Claude given back maximised, restored into popped-out AI behind the main window while the owner
    // is in the main window (Brave). The restore must not activate it, and its having the keyboard after the restore
    // must not lift AI over the main window.
    [Fact]
    public void AMaximisedRestoreBehindIsNotActivatedNorTakenForTheAppsOwnDoing()
    {
        Assert.False(RestoreActivates(noKeyboard: true));  // SW_SHOWNOACTIVATE, not SW_RESTORE
        Assert.True(RestoreActivates(noKeyboard: false));  // in front: as before
        // Foreground before the layout: Brave in the main window (Focus's, R2). Whatever it is after, no lift.
        Assert.Equal(Behind.SinkUnderFront, AfterBehindRestore(true, foregroundWasRestored: false, foregroundWasFocus: true, restoredAboveFront: true));
        Assert.NotEqual(Behind.LiftHost, AfterBehindRestore(true, foregroundWasRestored: false, foregroundWasFocus: true, restoredAboveFront: false));

        var restore = SourceText.Read("ViewManager.RestoreApps.cs");
        var body = restore[restore.IndexOf("void ShowRestored(", StringComparison.Ordinal)..];
        Assert.True(body.IndexOf("var fgBefore = Native.GetForegroundWindow();", StringComparison.Ordinal)
            < body.IndexOf("ShownRules.ShowWhereShown(", StringComparison.Ordinal)); // read before Focus touches it
        Assert.Contains("StrayRule.AfterBehindRestore(true, fgBefore == win.Hwnd, fgBefore != win.Hwnd && FocusHad(fgBefore, host.Handle, others),", body);
        Assert.Contains("v => ((IViewHost)v).IsShown && ((IViewHost)v).Handle != host.Handle", body); // N5
        // R2: a window held in a Focus view window counts, through the Hands off-checked owner chain.
        Assert.Contains("return FocusApp.OwnerChain.Owns(fg, h => h == host || views.Contains(h) || FindWindowTab(h) is { Tab.Released: false },\n"
            + "            Native.Owner, h => HandsOff.Look(h, Held(h))) == true;", restore);

        Assert.Contains("WindowOps.RestoreToRect(win.Saved, restoreRect, StrayRule.RestoreActivates(_noKeyboard));", SourceText.Read("ViewWindow.xaml.cs"));
        var ops = SourceText.Read("Helper/WindowOps.cs");
        Assert.Contains("wp.showCmd = Native.SW_SHOWNOACTIVATE;", ops);
        Assert.Contains("var cmd = activate ? Native.SW_RESTORE : Native.SW_SHOWNOACTIVATE;", ops);
        Assert.Contains("else if (Posting(w)) { Native.ShowWindowAsync(h, cmd); w.HidePosted = false; }", ops); // sweep-windows #1
        Assert.Contains("else { Native.ShowWindow(h, cmd); w.HidePosted = false; }", ops);
    }

    [Fact]
    public void AWheelStepRaisesTheViewWindowEvenWhenItsAppHasTheForeground()
    {
        Assert.True(PillWheel.RaiseWhenOwned(windowIsForeground: false, onScreen: true)); // its app window in front
        Assert.False(PillWheel.RaiseWhenOwned(windowIsForeground: true, onScreen: true));
        Assert.False(PillWheel.RaiseWhenOwned(windowIsForeground: false, onScreen: false));
    }

    [Fact]
    public void TheRulesAreWiredIn()
    {
        var window = SourceText.Read("ViewWindow.xaml.cs");
        Assert.Contains("_noKeyboard = cause == StrayRule.BehindCause;", window);
        Assert.Contains("if (_noKeyboard) activate = false;", window);
        Assert.Contains("if (PillWheel.RaiseWhenOwned(fg == _hwnd, ((IViewHost)this).IsShown)) RaiseNoActivate();", window);
        Assert.DoesNotContain("RaiseOverRestored", window);

        var views = SourceText.Read("ViewManager.cs");
        Assert.Contains("HideStrays(\"view switch\");\n        return w;", views);
        Assert.Contains("if (t.Released || !_attached.Contains(t.Hwnd) || HandsOff.Look(t.Hwnd, t.Saved.Pid) != ZSeen.Fine) continue;\n"
            + "                if (!StrayRule.Hide(Native.IsWindowVisible(t.Hwnd)", views); // Hands off is passed by before any call
        Assert.Contains("var end = HideWindow(t);", views);
        Assert.Contains("if (onScreen) ShowRestored(host, target, tab, cause);", views); // AddWindow's quiet path (N3)

        var apps = SourceText.Read("ViewManager.RestoreApps.cs");
        Assert.Contains("if (adopted > 0) { Save(); HideStrays(\"restore\"); }", apps);
        Assert.Contains("if (onScreen) ShowRestored(host, ws, fresh, \"restore\");", apps);
        Assert.Contains("ShownRules.ShowWhereShown(host, ws, tab, front == IntPtr.Zero ? cause : StrayRule.RestoreCause(front));", apps);
        Assert.Contains("|| HandsOff.Look(win.Hwnd, win.Saved.Pid) != ZSeen.Fine) return;", apps);
        Assert.DoesNotContain("KeepFrontOver", apps);

        var restore = SourceText.Read("ViewManager.Restore.cs");
        Assert.Contains("if (hostShows) ShowRestored(host!, ws, f.Tab, \"restore\");", restore);
        Assert.Contains("if (quiet) HideStrays(\"restore\");", restore);

        // The wheel's switch stays the click's: ViewManager.Open, then the raise.
        var wheel = SourceText.Read("ViewWheel.cs");
        Assert.Contains("if (_views.Open(to) == null)", wheel);
        Assert.Contains("else _views.WheelFront(to, _log);", wheel);
    }
}
