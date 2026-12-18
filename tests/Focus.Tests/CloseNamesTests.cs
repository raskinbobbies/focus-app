using System.Text.RegularExpressions;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Controls batch A (owner, 2026-12-04): on an app tab "close" only means closing its window; giving it back is
/// "Give back to desktop". Hands off sits below a separator and shows an Undo toast.
public class CloseNamesTests
{
    static string Me([System.Runtime.CompilerServices.CallerFilePath] string me = "") => me;

    [Fact]
    public void OneTabNamesWhatItsDeleteDoes()
    {
        Assert.Equal("Give back to desktop", CloseNames.DeleteItem(1, 1));
        Assert.Equal("Close tab", CloseNames.DeleteItem(1, 0));
        Assert.Equal(CloseNames.RemoveFromView, CloseNames.DeleteItem(1, 0, closed: 1));
        Assert.Equal("Remove from view", CloseNames.DeleteItem(1, 0, 1));
    }

    [Fact]
    public void SeveralTabsNameTheMix()
    {
        Assert.Equal("Give back 3 tabs to desktop", CloseNames.DeleteItem(3, 3));
        Assert.Equal("Close 2 tabs", CloseNames.DeleteItem(2, 0));
        Assert.Equal("Give back or close 4 tabs", CloseNames.DeleteItem(4, 1));
    }

    [Fact]
    public void NoNameCallsGivingBackClosing()
    {
        Assert.DoesNotContain("close", CloseNames.GiveBack, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("close", CloseNames.DeleteItem(2, 2), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("close", CloseNames.RemoveFromView, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Close window", CloseNames.CloseWindow);
    }

    [Fact]
    public void TabsAndPaneUseTheNames()
    {
        var models = SourceText.Read("Models.cs");
        Assert.Contains("RemoveTip => CloseNames.GiveBack + \" (the window stays open)\";", models);
        Assert.Contains("RemoveTip => CloseNames.CloseTab;", models);
        Assert.Contains("RemoveTip => CloseNames.RemoveFromView;", SourceText.Read("ClosedTab.cs"));
        Assert.Contains("Content=\"Remove from view\"", File.ReadAllText(Path.Combine(Path.GetDirectoryName(Me())!, "..", "..", "src", "Focus", "ClosedTabPane.xaml")));
        Assert.DoesNotContain("Remove tab", models);
    }

    [Fact]
    public void TheTabMenuHasGiveBackAndCloseWindowThenMoreWithHandsOff()
    {
        var menu = SourceText.Read("ViewWindow.xaml.cs");
        var at = menu.IndexOf("void TabMenu(", StringComparison.Ordinal);
        var body = menu[at..menu.IndexOf("void HandsOffApp(", at, StringComparison.Ordinal)];
        RestoreListedTests.InOrder(body, "CloseNames.DeleteItem(tabs.Count, tabs.Count(t => t.CanCloseWindow), tabs.Count(t => t.IsClosed))", "InputGestureText = \"Delete\"", "CloseNames.CloseWindow",
            "CloseWindow(closable)", "Header = \"More\"", "Hands off {exe}", "HandsOffApp(exe)", "menu.Items.Add(new Separator());", "menu.Items.Add(more);");
        Assert.Single(Regex.Matches(body, @"CloseWindow\(closable\)"));
    }

    [Fact]
    public void HandsOffAppliesAtOnceAndOffersUndoThatOnlyRemovesIt()
    {
        var menu = SourceText.Read("ViewWindow.xaml.cs");
        var at = menu.IndexOf("void HandsOffApp(", StringComparison.Ordinal);
        var body = menu[at..menu.IndexOf("void SortRuleItems(", at, StringComparison.Ordinal)];
        RestoreListedTests.InOrder(body, "if (!list.Add(exe)) return;", "var version = list.Version;", "Settings.Current.Save();",
            "list.RemoveIfUnchanged(exe, version)", "list.Changed += stale;", "ShowToast(CloseNames.HandsOffToast(exe), \"Undo\", undo)");
        Assert.DoesNotContain("HandsOffApps.Remove(exe)", body);
        Assert.Contains("HideToast(undo)", body);
        Assert.Contains("list.Changed -= stale;", body);
        Assert.Contains("ToastBar.Changed -= onToastChanged;", body);
        Assert.Contains("ToastBar.Changed += onToastChanged;", body);
        Assert.Contains("DetachHandsOffToast();", SourceText.Body(menu, "protected override void OnClosed("));
        Assert.Equal("Notepad.exe is now Hands off, so Focus never touches it.", CloseNames.HandsOffToast("Notepad.exe"));
    }

    [Fact]
    public void UndoRemovesTheEntryItAddedWhenNothingChangedSince()
    {
        var list = new HandsOffList([]);
        Assert.True(list.Add("Game.exe"));
        var v = list.Version;
        Assert.True(list.RemoveIfUnchanged("Game.exe", v));
        Assert.DoesNotContain("Game.exe", list.Entries);
    }

    [Fact]
    public void UndoIsAFailedNoOpAfterTheListChangedMeanwhile()
    {
        // Settings removed it and added it again: the user's entry stays.
        var list = new HandsOffList([]);
        list.Add("Game.exe");
        var v = list.Version;
        list.Remove("Game.exe");
        list.Add("Game.exe");
        Assert.False(list.RemoveIfUnchanged("Game.exe", v));
        Assert.Contains("Game.exe", list.Entries);
        // Another entry added meanwhile also makes it stale.
        var other = new HandsOffList([]);
        other.Add("Game.exe");
        var v2 = other.Version;
        other.Add("Other.exe");
        Assert.False(other.RemoveIfUnchanged("Game.exe", v2));
        Assert.Contains("Game.exe", other.Entries);
    }

    [Fact]
    public void OnlyRealChangesBumpTheVersion()
    {
        var list = new HandsOffList(["A.exe"]);
        var v = list.Version;
        Assert.False(list.Add("a.exe"));      // already there
        Assert.False(list.Remove("B.exe"));   // not there
        Assert.Equal(v, list.Version);
        Assert.Equal(1, list.Merge(["A.exe", "C.exe"]) );
        Assert.NotEqual(v, list.Version);
        var w = list.Version;
        Assert.Equal(0, list.Merge(["A.exe", "C.exe"]));
        Assert.Equal(w, list.Version);
    }

    [Fact]
    public void SettingsFollowsTheListWhileOpen()
    {
        var s = SourceText.Read("SettingsWindow.xaml.cs");
        Assert.Contains("Settings.Current.HandsOffApps.Changed += HandsOffChanged;", s);
        Assert.Contains("Settings.Current.HandsOffApps.Changed -= HandsOffChanged;", s);
        Assert.Contains("_handsOff.Select(a => a.Name).SequenceEqual(now)", s);
    }
}
