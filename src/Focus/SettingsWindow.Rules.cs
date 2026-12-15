using System.Collections.Specialized;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace FocusApp;

/// Settings → Rules (Decision 20, PR 2): every auto-sort rule as "<what it takes> → <view>", with a view picker,
/// an on/off switch and delete. A rule whose view was deleted says "(view deleted)" and can be pointed at another.
/// Changes go through Settings.SetSortRules and Save, so a late read of settings.json still merges by Id.
public partial class SettingsWindow
{
    IReadOnlyList<SortRule>? _shownRules;
    string _shownViews = "";

    void ViewsChanged(object? sender, NotifyCollectionChangedEventArgs e) => ShowRules(onlyIfChanged: true);

    /// The views as the rows show them: a rename or recolour shows on the next activation.
    string ViewsKey() => string.Join("|", _views.Views.Select(v => $"{v.Id}:{v.Name}:{v.Colour}"));

    void ShowRules(bool onlyIfChanged = false)
    {
        var rules = Settings.Current.SortRules;
        var key = ViewsKey();
        if (onlyIfChanged && ReferenceEquals(rules, _shownRules) && key == _shownViews) return;
        _shownRules = rules;
        _shownViews = key;
        RuleRows.Children.Clear();
        foreach (var r in rules) RuleRows.Children.Add(RuleRow(r));
        NoRules.Visibility = rules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    FrameworkElement RuleRow(SortRule rule)
    {
        var text = Describe(rule);
        var view = _views.Views.FirstOrDefault(v => v.Id == rule.ViewId);
        var viewName = view?.Name ?? "(view deleted)";
        Border row = null!;
        int At() => RuleRows.Children.IndexOf(row);

        var delete = new Button
        {
            Style = (Style)FindResource("TabCloseBtn"), Width = 24, Height = 24, Focusable = true,
            FocusVisualStyle = (Style)FindResource("FocusRing"), ToolTip = "Delete rule", Margin = new Thickness(4, 0, 0, 0),
        };
        AutomationProperties.SetName(delete, $"Delete the rule for {text}");
        delete.Click += (_, _) => ChangeRules(rules => rules.Where(r => r.Id != rule.Id), (At(), 0));

        var on = new CheckBox { Style = (Style)FindResource("Switch"), IsChecked = rule.Enabled, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(on, $"{text} on");
        on.Click += (_, _) => ChangeRules(rules => rules.Select(r => r.Id == rule.Id ? r with { Enabled = on.IsChecked == true } : r), (At(), 1));

        var gone = new TextBlock { Text = viewName };
        gone.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); // follows a theme or high-contrast change
        var picker = new Button
        {
            Style = (Style)FindResource("Btn"), Margin = new Thickness(8, 0, 0, 0), MaxWidth = 150,
            Content = view != null ? ViewWindow.Dot(view.Colour, view.Name) : gone,
        };
        AutomationProperties.SetName(picker, $"View: {viewName}");
        AutomationProperties.SetHelpText(picker, "Pick the view this rule puts things in.");
        picker.Click += (_, _) => PickView(picker, rule, At());

        // A mail rule needs Focus to change Outlook categories; while that is off it says it's paused.
        // Window rules don't.
        var label = SortRules.IsMailRule(rule)
            ? ViewWindow.WithPausedNote($"{text} →", TextTrimming.CharacterEllipsis)
            : new TextBlock { Text = $"{text} →", TextTrimming = TextTrimming.CharacterEllipsis };
        label.VerticalAlignment = VerticalAlignment.Center;
        label.ToolTip = text;
        var dock = new DockPanel();
        foreach (var right in new FrameworkElement[] { delete, on, picker }) { DockPanel.SetDock(right, Dock.Right); dock.Children.Add(right); }
        dock.Children.Add(label);
        row = new Border
        {
            CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 2, 6, 2), Margin = new Thickness(0, 0, 0, 4), Child = dock,
            Opacity = view == null || !rule.Enabled ? 0.75 : 1,
        };
        row.SetResourceReference(Border.BackgroundProperty, "Subtle");
        return row;
    }

    /// The view picker's menu: every view, the rule's own checked.
    void PickView(Button picker, SortRule rule, int at)
    {
        var menu = new ContextMenu { PlacementTarget = picker, Placement = PlacementMode.Bottom };
        foreach (var v in _views.Views)
        {
            var item = new MenuItem { Header = ViewWindow.Dot(v.Colour, v.Name), IsChecked = v.Id == rule.ViewId };
            AutomationProperties.SetName(item, v.Name);
            var id = v.Id;
            item.Click += (_, _) => ChangeRules(rules => rules.Select(r => r.Id == rule.Id ? r with { ViewId = id } : r), (at, 2));
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    /// The rule as its row says it: "Microsoft Excel windows", "Mail from @acme.com".
    string Describe(SortRule r)
    {
        if (SortRules.IsMailRule(r)) return SortRules.Describe(r, "");
        var tab = string.IsNullOrWhiteSpace(r.Process) ? null
            : _views.Views.SelectMany(v => v.Tabs).OfType<WindowTab>().FirstOrDefault(t => SortRules.SameApp(t.Process, r.Process!));
        return SortRules.Describe(r, tab != null ? ViewWindow.AppLabel(tab) : r.Process ?? "");
    }

    /// Applies a change to the rules, saves, and shows them again. focus: the row and control (0 delete, 1 the
    /// switch, 2 the view picker) that had the keyboard; it keeps it in the rebuilt rows (a deleted row's next).
    void ChangeRules(Func<IReadOnlyList<SortRule>, IEnumerable<SortRule>> change, (int Row, int Control) focus)
    {
        Settings.Current.SetSortRules(change(Settings.Current.SortRules));
        Say(null);
        Persist();
        Store.Log($"sort rules changed in Settings ({Settings.Current.SortRules.Count} now)");
        ShowRules();
        var n = RuleRows.Children.Count;
        if (n > 0 && RuleRows.Children[Math.Clamp(focus.Row, 0, n - 1)] is Border { Child: DockPanel d } && d.Children[focus.Control] is Control c)
            Dispatcher.BeginInvoke(() => c.Focus());
    }
}
