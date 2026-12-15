using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FocusApp.Outlook;
using Xunit;

namespace Focus.Tests;

/// The notes that say what doesn't work while "Let Focus change Outlook categories" is off: the email panel's
/// line, its disabled Remove from view, and the "Paused" note on mail rules. Their look isn't tested.
public class CategoryNotesTests
{
    [Fact]
    public void NotesSayWhatIsOffInPlainWords()
    {
        Assert.Contains("Settings", CategoryWriteRule.PanelOff);
        Assert.Contains("off each time Focus starts", CategoryWriteRule.PanelOff); // the switch is never saved
        Assert.Contains("Settings", CategoryWriteRule.RemoveOffHelp);
        Assert.StartsWith("Paused: ", CategoryWriteRule.RulePaused);
        string[] all = [CategoryWriteRule.PanelOff, CategoryWriteRule.RulePaused, CategoryWriteRule.RemoveOffHelp];
        Assert.All(all, m => Assert.Contains("Focus isn't changing Outlook categories", m));
        var closing = new Regex(@"\b(close|fix|resolve)[sd]?\b\W*#?\d", RegexOptions.IgnoreCase);
        Assert.All(all, m => Assert.DoesNotMatch(closing, m));
    }

    static string Src([CallerFilePath] string me = "") => Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Focus");
    static string Read(string file) => File.ReadAllText(Path.Combine(Src(), file)).ReplaceLineEndings("\n");

    static string Body(string code, string start)
    {
        int at = code.IndexOf(start, StringComparison.Ordinal);
        Assert.True(at >= 0, "not found: " + start);
        int open = code.IndexOf('{', at), depth = 0;
        for (int i = open; i < code.Length; i++)
        {
            if (code[i] == '{') depth++;
            else if (code[i] == '}' && --depth == 0) return code[at..(i + 1)];
        }
        throw new InvalidOperationException("unbalanced: " + start);
    }

    [Fact]
    public void PanelLineShowsOnlyWhileOffAndFollowsTheSwitch()
    {
        var panel = Read("EmailPanel.xaml.cs");
        Assert.Contains("CategoryNote.Text = CategoryWriteRule.PanelOff;", panel);
        // Its "Settings" link, and the off toasts', open the page that has the switch.
        Assert.Contains("link.Click += (_, _) => SettingsAsked?.Invoke();", panel);
        var index = Read("SettingsIndex.cs");
        Assert.Contains("public const int EmailPage = 5;", index);
        Assert.Contains("new(\"OutlookCategories\", 5,", index);
        Assert.Contains("CategoryNote.Visibility = ViewManager.CategoryWritesOn ? Visibility.Collapsed : Visibility.Visible;", panel);
        Assert.Contains("Visibility=\"Collapsed\"", Read("EmailPanel.xaml")[Read("EmailPanel.xaml").IndexOf("x:Name=\"CategoryNote\"", StringComparison.Ordinal)..]);
        // Every view window's panel hears the change, and lets go of it when the window closes.
        var view = Read("ViewWindow.xaml.cs");
        Assert.Contains("_views.CategoryWritesChanged += Emails.ShowCategoryNote;", view);
        Assert.Contains("_views.CategoryWritesChanged -= Emails.ShowCategoryNote;", view);
        // Raised after the setting and the service's gate have changed.
        var set = Body(Read("ViewManager.Outlook.cs"), "public void SetCategoryWrites(bool on)");
        int assign = set.IndexOf("ChangeOutlookCategories = on;", StringComparison.Ordinal),
            apply = set.IndexOf("ApplyCategoryWrites();", StringComparison.Ordinal),
            raise = set.IndexOf("CategoryWritesChanged?.Invoke();", StringComparison.Ordinal);
        Assert.True(assign >= 0 && apply > assign && raise > apply, set);
    }

    [Fact]
    public void RemoveFromViewIsDisabledWhileOff()
    {
        var menu = Body(Read("EmailPanel.xaml.cs"), "void ShowMailMenu(");
        Assert.Contains("var on = ViewManager.CategoryWritesOn;", menu);
        Assert.Contains("new MenuItem { Header = \"Remove from view\", IsEnabled = on }", menu);
        Assert.Contains(": CategoryWriteRule.RemoveOffHelp;", menu);
        Assert.Contains("ToolTipService.SetShowOnDisabled(remove, true)", menu);
    }

    [Fact]
    public void MailRulesSayPausedWhileOffAndWindowRulesDont()
    {
        var note = Body(Read("ViewWindow.xaml.cs"), "internal static FrameworkElement WithPausedNote(");
        Assert.Contains("if (ViewManager.CategoryWritesOn) return line;", note);
        Assert.Contains("CategoryWriteRule.RulePaused", note);
        // The email panel's Always put … here stays offered, with the note.
        var items = Body(Read("ViewWindow.xaml.cs"), "async Task<IReadOnlyList<MenuItem>> MailRuleItems(");
        Assert.Contains("Header = WithPausedNote($\"Always put {text} here\")", items);
        // The rules page: only mail rules get it, and the rows are rebuilt when the switch changes.
        var row = Body(Read("SettingsWindow.Rules.cs"), "FrameworkElement RuleRow(");
        Assert.Contains("SortRules.IsMailRule(rule)\n            ? ViewWindow.WithPausedNote(", row);
        var click = Body(Read("SettingsWindow.xaml.cs"), "void OutlookCategories_Click(");
        Assert.True(click.IndexOf("SetCategoryWrites(", StringComparison.Ordinal) is var s && s >= 0
            && click.IndexOf("ShowRules();", StringComparison.Ordinal) > s, click);
    }
}
