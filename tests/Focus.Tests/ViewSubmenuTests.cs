using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// View switcher menu (Pill_Click), pill right-click menu (Pill_ContextMenuOpening), and minimal tray menu (Tray.Rebuild).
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
    public void ViewMenuIsStrictlySwitchingAndCreatingViews()
    {
        var click = Body(Read("ViewWindow.xaml.cs"), "void Pill_Click(");
        RestoreListedTests.InOrder(click, "foreach (var v in _workspaces)", "new Separator()",
            "NewViewItem.Make()", "Header = \"Show all windows\"", "Header = \"Settings…\"");
        // No nested "This view" submenu or split rows in the left-click switcher menu.
        Assert.DoesNotContain("Header = \"This view\"", click);
        Assert.DoesNotContain("AddViewOptions", click);
        Assert.DoesNotContain("AddViewSplitRows", click);
    }

    [Fact]
    public void PillRightClickKeepsAllPerViewOptions()
    {
        var code = Read("ViewWindow.xaml.cs");
        Assert.Contains("AddViewOptions(menu, ws, withPark: true);", Body(code, "void Pill_ContextMenuOpening("));
        var options = Body(code, "void AddViewOptions(");
        RestoreListedTests.InOrder(options, "Header = \"Rename\", InputGestureText = \"F2\"", "Header = \"Colour\"",
            "AddViewSplitRows(menu, ws);", "if (withPark)", "Header = \"Park view\"", "Header = \"Close view\"");
        Assert.DoesNotContain("Show app title bars", options);
        var park = options.IndexOf("Header = \"Park view\"", StringComparison.Ordinal);
        Assert.True(options.IndexOf("if (withPark)", StringComparison.Ordinal) < park && park < options.IndexOf("Header = \"Close view\"", StringComparison.Ordinal));
        Assert.Equal(1, options.Split("Park view").Length - 1);
    }

    [Fact]
    public void TrayMenuIsMinimal()
    {
        var rebuild = Body(Read("Tray.cs"), "void Rebuild()");
        RestoreListedTests.InOrder(rebuild,
            "Header = \"Open Focus\"",
            "Later(_views.ShowLast)",
            "if (_views.Views.Count > 0)",
            "Header = \"Show all windows\"",
            "IsChecked = _views.ShowingAll",
            "if (!Native.SelfElevated && WindowGuard.HiddenAdminOrphanCount is var hidden and > 0)",
            "Header = $\"Show hidden admin windows ({hidden})…\"",
            "new Separator()",
            "Header = \"Settings…\"",
            "Header = \"Quit\"");
        Assert.DoesNotContain("InputGestureText = hidden.ToString()", rebuild);
        foreach (var removed in new[] { "No views", "NewViewItem", "Start with Windows", "Show floating view switcher", "Report a glitch", "foreach (var ws in _views.Views)" })
            Assert.DoesNotContain(removed, rebuild);
    }
}
