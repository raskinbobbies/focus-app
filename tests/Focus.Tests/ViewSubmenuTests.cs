using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// Controls batch C (owner Q3, 2026-12-04): the view menu (left-click on the view's name) has a "This view" submenu
/// with the view's options, and a "Show all windows" row whose key hint is shown only where the key is registered.
public class ViewSubmenuTests
{
    [Fact]
    public void ShowAllNamesItsKeyOnlyWhenRegistered()
    {
        Assert.Equal("Ctrl+Alt+0", ViewMenuRules.ShowAllHint(true));
        Assert.Equal("", ViewMenuRules.ShowAllHint(false));
    }

    [Fact]
    public void TrayAndViewMenuUseTheSameCheck()
    {
        const string hint = "InputGestureText = ViewMenuRules.ShowAllHint(_views.HotkeyRegistered(Hotkeys.DigitBase))";
        Assert.Contains(hint, Read("Tray.cs"));
        Assert.DoesNotContain("\"Ctrl+Alt+0\"", Read("Tray.cs"));
        Assert.Contains(hint, Body(Read("ViewWindow.xaml.cs"), "void Pill_Click("));
        Assert.Contains("public bool HotkeyRegistered(int id) => _hotkeys?.IsRegistered(id) == true;", Read("ViewManager.GettingAround.cs"));
    }

    [Fact]
    public void ViewMenuHasThisViewSubmenuBeforeNewView()
    {
        var click = Body(Read("ViewWindow.xaml.cs"), "void Pill_Click(");
        RestoreListedTests.InOrder(click, "new MenuItem { Header = \"This view\" }", "AddViewOptions(thisView, _ws, withPark: false);",
            "menu.Items.Add(thisView);", "NewViewItem.Make()","Header = \"Show all windows\"", "Header = \"Settings…\"");
        // The split rows are in the submenu now, not loose in the menu.
        Assert.DoesNotContain("AddViewSplitRows", click);
    }

    [Fact]
    public void TheOptionsAreOneBuilderForBothMenus()
    {
        var code = Read("ViewWindow.xaml.cs");
        Assert.Contains("AddViewOptions(menu, ws, withPark: true);", Body(code, "void Pill_ContextMenuOpening("));
        var options = Body(code, "void AddViewOptions(");
        RestoreListedTests.InOrder(options, "Header = \"Rename\", InputGestureText = \"F2\"", "Header = \"Colour\"", "Header = \"Show app title bars\"",
            "AddViewSplitRows(menu, ws);", "if (withPark)", "Header = \"Park view\"", "Header = \"Close view\"");
        // Park view stays in the right-click menu only: it sits inside the withPark block.
        var park = options.IndexOf("Header = \"Park view\"", StringComparison.Ordinal);
        Assert.True(options.IndexOf("if (withPark)", StringComparison.Ordinal) < park && park < options.IndexOf("Header = \"Close view\"", StringComparison.Ordinal));
        Assert.Equal(1, options.Split("Park view").Length - 1);
    }
}
