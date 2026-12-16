using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// The view-name pill uses true :focus-visible rules: its focus ring shows only for explicit keyboard navigation
/// (Tab / Shift+Tab) or an F2-started rename, never on mouse click, mouse rename, context menu close, or window
/// activation/reactivation.
public class PillFocusRingTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Ring_ShowsOnlyAfterAKeyboardStartedRename(bool byKeyboard, bool ring) =>
        Assert.Equal(ring, PillFocusRule.ShowRing(byKeyboard));

    [Fact]
    public void FocusGoesBackToThePill_OnlyIfItWasInTheRenameBox()
    {
        Assert.True(PillFocusRule.HandBackToPill(true));
        Assert.False(PillFocusRule.HandBackToPill(false)); // a click elsewhere already moved it
    }

    [Theory]
    [InlineData(true, false, false, true)]   // Tab or Shift+Tab
    [InlineData(true, true, false, false)]   // Ctrl+Tab switches tabs
    [InlineData(true, false, true, false)]   // Alt+Tab switches windows
    [InlineData(true, true, true, false)]    // Ctrl+Alt+Tab
    [InlineData(false, false, false, false)] // any other key
    public void TabNavigation_OnlyBareTabAndShiftTabArmTheRing(bool isTab, bool ctrl, bool alt, bool expected) =>
        Assert.Equal(expected, PillFocusRule.IsTabNavigation(isTab, ctrl, alt));

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void RingOnFocus_ShowsOnlyWhenArrivingByKeyboardNav(bool keyboardNav, bool show) =>
        Assert.Equal(show, PillFocusRule.ShowRingOnFocus(keyboardNav));

    [Fact]
    public void EndRename_AndPillFocusVisible_AreWiredInViewWindow()
    {
        var src = Read("ViewWindow.xaml.cs");
        var xaml = Read("ViewWindow.xaml");
        var controls = Read(Path.Combine("Theme", "Controls.xaml"));

        var end = Body(src, "void EndRename(bool commit)");
        Assert.Contains("FocusPillQuietly(PillFocusRule.ShowRing(_renameByKeyboard))", end);
        Assert.DoesNotContain("Pill.Focus()", end);

        // The one Pill.Focus() lives in FocusPillQuietly, applying the pill ring only when showRing is true.
        var quiet = Body(src, "void FocusPillQuietly(bool showRing)");
        Assert.Contains("_pillKeyboardNav = showRing;", quiet);
        Assert.Contains("Pill.FocusVisualStyle = showRing ? PillFocusRing() : null;", quiet);
        Assert.DoesNotContain("finally", quiet);
        Assert.DoesNotContain("InvokeAsync", quiet);
        Assert.Equal(1, Count(src, "Pill.Focus()"));

        // F2 is the only keyboard start; menu, double-click, + New view and the tray use BeginRename().
        Assert.Equal(1, Count(src, "BeginRename(true)"));
        Assert.Contains("public void BeginRename() => BeginRename(false);", src);

        // Pill defaults to no focus ring in XAML, and uses FocusRingPill (-2 margin, radius 16) when shown.
        Assert.Contains("FocusVisualStyle=\"{x:Null}\"", xaml);
        Assert.Contains("PreviewGotKeyboardFocus=\"Pill_PreviewGotKeyboardFocus\"", xaml);
        Assert.Contains("LostKeyboardFocus=\"Pill_LostKeyboardFocus\"", xaml);
        Assert.Contains("<ContextMenu Closed=\"PillContextMenu_Closed\"/>", xaml);
        Assert.Contains("x:Key=\"FocusRingPill\"", controls);
        Assert.Contains("Margin=\"-2\" BorderThickness=\"2\" CornerRadius=\"16\"", controls);

        // Keyboard Tab arms the ring; mouse, focus loss, menu close, and window activation/deactivation clear it.
        var keyDown = Body(src, "protected override void OnPreviewKeyDown(KeyEventArgs e)");
        Assert.Contains("_pillKeyboardNav = PillFocusRule.IsTabNavigation(e.Key == Key.Tab, ctrl, alt);", keyDown);
        Assert.Contains("PreviewMouseDown += (_, _) => ClearPillFocusRing();", src);
        Assert.Contains("Deactivated += (_, _) => ClearPillFocusRing();", src);
        Assert.Contains("ClearPillFocusRing();", Body(src, "Activated += (_, _) =>"));
        Assert.Contains("menu.Closed += (_, _) => ClearPillFocusRing();", Body(src, "void Pill_Click("));
        Assert.Contains("void Pill_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => ClearPillFocusRing();", src);
        Assert.Contains("void PillContextMenu_Closed(object sender, RoutedEventArgs e) => ClearPillFocusRing();", src);
        var gotFocus = Body(src, "void Pill_PreviewGotKeyboardFocus(");
        Assert.Contains("PillFocusRule.ShowRingOnFocus(_pillKeyboardNav)", gotFocus);
        Assert.Contains("_pillKeyboardNav = false;", gotFocus);
    }

    static int Count(string s, string needle)
    {
        int n = 0, i = 0;
        while ((i = s.IndexOf(needle, i, StringComparison.Ordinal)) >= 0) { n++; i += needle.Length; }
        return n;
    }
}
