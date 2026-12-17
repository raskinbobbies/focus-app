using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// Streamlined tab right-click context menu (ViewWindow.TabMenu, AddSplitWithItems, PaneMoveItems, SortRuleItems).
public class TabMenuTests
{
    [Fact]
    public void TabMenuTopLevelOrderIsStreamlinedAndClear()
    {
        var body = Body(Read("ViewWindow.xaml.cs"), "void TabMenu(");
        RestoreListedTests.InOrder(body,
            "Header = \"Move to view\"",
            "Header = \"Split\"",
            "AddSplitWithItems(split, ws, tab, tabs);",
            "PaneMoveItems(split, ws, tabs)",
            "Header = \"Tab bar\"",
            "Header = IsPopupVisible(app) ? \"Hide popup\" : \"Show popup\"",
            "Header = app.PoppedOut ? \"Dock in view\" : \"Float as popup\"",
            "Header = \"Make this a task\"",
            "menu.Items.Add(new Separator());",
            "CloseNames.DeleteItem(",
            "CloseNames.CloseWindow",
            "Header = \"More\"",
            "SortRuleItems(more, ws, sorted);",
            "Hands off {exe}",
            "if (more.Items.Count > 0)");

        // Old colliding or ambiguous labels are gone from TabMenu.
        Assert.DoesNotContain("Header = \"Move to\"", body);
        Assert.DoesNotContain("\"Pop out\"", body);
        Assert.DoesNotContain("\"Pop back in\"", body);
        Assert.DoesNotContain("SortRuleItems(menu,", body);
    }

    [Fact]
    public void TabBar_is_top_level_sibling_to_Split_in_single_pane_views_and_omitted_for_emails()
    {
        var tabMenu = Body(Read("ViewWindow.xaml.cs"), "void TabMenu(");
        Assert.Contains("var split = new MenuItem { Header = \"Split\" };", tabMenu);
        Assert.Contains("if (!PaneMoveItems(split, ws, tabs))", tabMenu);
        Assert.Contains("if (!tabs.Any(t => t.IsEmail))", tabMenu);
        Assert.Contains("if (split.Items.Count > 0) menu.Items.Add(split);", tabMenu);
        Assert.Contains("if (bar != null) menu.Items.Add(bar);", tabMenu);
        Assert.DoesNotContain("split.Items.Add(bar);", tabMenu);
        Assert.Contains("CloseNames.DeleteItem(tabs.Count, tabs.Count(t => t.CanCloseWindow), tabs.Count(t => t.IsClosed))", tabMenu);

        var splitItems = Body(Read("ViewWindow.PaneStrips.cs"), "void AddSplitWithItems(");
        Assert.Contains("(\"Split right\", SplitDir.Horizontal, right)", splitItems);
        Assert.Contains("(\"Split down\", SplitDir.Vertical, down)", splitItems);
        Assert.Contains("MenuRow(name, ok,", splitItems);
        Assert.DoesNotContain("with {what}", splitItems);
        Assert.Contains("Another tab has to stay in this pane", splitItems);
        Assert.Contains("There isn't room to split this pane", splitItems);
        Assert.Contains("ToolTipService.SetShowOnDisabled(item, true);", splitItems);

        var paneMove = Body(Read("ViewWindow.PaneDrag.cs"), "bool PaneMoveItems(");
        Assert.Contains("if (target.Items.Count > 0) target.Items.Add(new Separator());", paneMove);
        Assert.Contains("target.Items.Add(MenuRow($\"Pane {++n}{(all ? \" (here)\" : \"\")}\", !all,", paneMove);
        Assert.DoesNotContain("Header = \"Move to pane\"", paneMove);
    }

    [Fact]
    public void MoreSubmenuHoldsSortRulesAndHandsOff_AndOnlyAppearsWhenNonEmpty()
    {
        var tabMenu = Body(Read("ViewWindow.xaml.cs"), "void TabMenu(");
        Assert.Contains("var more = new MenuItem { Header = \"More\" };", tabMenu);
        Assert.Contains("SortRuleItems(more, ws, sorted);", tabMenu);
        Assert.Contains("if (more.Items.Count > 0) more.Items.Add(new Separator());", tabMenu);
        Assert.Contains("more.Items.Add(off);", tabMenu);
        Assert.Contains("if (more.Items.Count > 0)\n        {\n            menu.Items.Add(new Separator());\n            menu.Items.Add(more);\n        }", tabMenu);

        var sortRules = Body(Read("ViewWindow.xaml.cs"), "void SortRuleItems(");
        Assert.Contains("void SortRuleItems(ItemsControl menu,", sortRules);
        Assert.Contains("Header = \"Always put … here\"", sortRules);
    }
}
