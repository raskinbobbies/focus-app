using System.Collections.Specialized;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using FocusApp.Outlook;

namespace FocusApp;

/// One view's right-hand email panel. Outlook email windows are listed here and never take
/// a tab slot; below them, every email with the view's Outlook category (build plan 4a).
/// Whether the panel is shown is remembered per view.
public partial class EmailPanel : TabListBase
{
    /// A tagged email was clicked (or Enter on it): open it as a tab.
    public event Action<OutlookMail>? MailOpenRequested;
    /// Right-click → Remove from view on a tagged email.
    public event Action<OutlookMail>? MailRemoveRequested;
    /// Right-click → Make this a task on a tagged email (Step 2c).
    public event Action<OutlookMail>? MailMakeTaskRequested;

    /// The "Settings" link on the categories-off note was clicked.
    public event Action? SettingsAsked;

    public EmailPanel()
    {
        InitializeComponent();
        CategoryNote.Text = CategoryWriteRule.PanelOff;
        var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("Settings"));
        link.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Fg");
        link.Click += (_, _) => SettingsAsked?.Invoke();
        CategoryNote.Inlines.Add(" ");
        CategoryNote.Inlines.Add(link);
        ShowCategoryNote();
        Wire(Emails);
        ((INotifyCollectionChanged)Emails.Items).CollectionChanged += (_, _) => ShowMail();
        // A click or Enter opens; arrowing through the list only selects. A click is a press and release on
        // the same row: dragging off one row and letting go over another opens neither.
        MailRow? pressed = null;
        Tagged.PreviewMouseLeftButtonDown += (_, e) => pressed = Ancestor<ListBoxItem>(e.OriginalSource)?.DataContext as MailRow;
        Tagged.MouseLeftButtonUp += (_, e) =>
        {
            var down = pressed;
            pressed = null;
            if (down != null && Ancestor<ListBoxItem>(e.OriginalSource)?.DataContext is MailRow up && up.Mail.EntryId == down.Mail.EntryId) MailOpenRequested?.Invoke(down.Mail);
        };
        Tagged.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (Ancestor<ListBoxItem>(e.OriginalSource) != null) e.Handled = true; // menu without selecting
        };
        Tagged.MouseRightButtonUp += (_, e) =>
        {
            if (Ancestor<ListBoxItem>(e.OriginalSource) is not { DataContext: MailRow r }) return;
            e.Handled = true;
            ShowMailMenu(r, Tagged, atMouse: true);
        };
        Tagged.PreviewKeyDown += (_, e) =>
        {
            if (Ancestor<ListBoxItem>(e.OriginalSource) is not { DataContext: MailRow r } item) return;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Enter) { e.Handled = true; MailOpenRequested?.Invoke(r.Mail); }
            else if (key == Key.Apps || key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift)
            {
                e.Handled = true;
                ShowMailMenu(r, item, atMouse: false);
            }
        };
    }

    protected override ListBox List => Emails;
    protected override bool Accepts(TabBase tab) => tab.IsEmail;
    protected override bool DeferClickOnly(TabBase tab) => tab is WindowTab { PoppedOut: true };

    protected override void OnWorkspaceChanged()
    {
        Emails.ItemsSource = View;
        _mail = [];
        _fresh = [];
        Tagged.ItemsSource = null;
        Visibility = Workspace != null && Settings.Current.EmailPanel.GetValueOrDefault(Workspace.Id)
            ? Visibility.Visible : Visibility.Collapsed;
        UpdateHint();
    }

    /// The view's tagged emails, newest first (empty when Outlook isn't connected), and the EntryIds of
    /// the ones that are new since you last looked (4b).
    public void SetMail(IReadOnlyList<OutlookMail> mail, IReadOnlyCollection<string> fresh)
    {
        _mail = mail;
        _fresh = fresh.ToHashSet();
        ShowMail();
    }

    IReadOnlyList<OutlookMail> _mail = [];
    HashSet<string> _fresh = [];

    /// An email open as a tab here is listed once, with the open ones, not again under "In Outlook".
    void ShowMail()
    {
        var open = Emails.Items.OfType<TabBase>().Select(t => (t as WindowTab)?.MailEntryId ?? (t as ClosedTab)?.EntryId)
            .OfType<string>().ToHashSet(); // a closed email tab (build plan 5) is listed once too
        var rows = _mail.Where(m => !open.Contains(m.EntryId)).Select(m => new MailRow(m, _fresh.Contains(m.EntryId))).ToList();
        Tagged.ItemsSource = rows.Count == 0 ? null : rows;
        UpdateHint();
    }

    void ShowMailMenu(MailRow r, FrameworkElement target, bool atMouse)
    {
        // Off: removing would change a category, so the item is disabled and says why.
        var on = ViewManager.CategoryWritesOn;
        var help = on ? "Removes the view's category. The email stays in Outlook." : CategoryWriteRule.RemoveOffHelp;
        var remove = new MenuItem { Header = "Remove from view", IsEnabled = on };
        AutomationProperties.SetHelpText(remove, help);
        if (!on) { remove.ToolTip = help; ToolTipService.SetShowOnDisabled(remove, true); }
        remove.Click += (_, _) => MailRemoveRequested?.Invoke(r.Mail);
        var menu = new ContextMenu
        {
            PlacementTarget = target,
            Placement = atMouse ? System.Windows.Controls.Primitives.PlacementMode.MousePoint
                : System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        if (Settings.Current.AllowTaskOpenViews)
        {
            var ws = Workspace;
            var makeTask = new MenuItem { Header = "Make this a task" };
            makeTask.Click += (_, _) => { if (Workspace == ws) MailMakeTaskRequested?.Invoke(r.Mail); };
            menu.Items.Add(makeTask);
            menu.Items.Add(new Separator());
        }
        menu.Items.Add(remove);
        menu.IsOpen = true;
        if (MailRuleItems is { } more) AddRuleItems(menu, more(r.Mail));
    }

    /// Decision 20: Always put mail from … here / Stop putting … here (ViewWindow.MailRuleItems). They need the
    /// sender's address from Outlook, so they are added under Remove from view once it is known.
    public Func<OutlookMail, Task<IReadOnlyList<MenuItem>>>? MailRuleItems { get; set; }

    static async void AddRuleItems(ContextMenu menu, Task<IReadOnlyList<MenuItem>> items)
    {
        try
        {
            var list = await items;
            if (!menu.IsOpen || list.Count == 0) return;
            menu.Items.Add(new Separator());
            foreach (var item in list) menu.Items.Add(item);
        }
        catch (Exception ex) { Store.Log($"email panel rule items: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// The line at the top while "Let Focus change Outlook categories" is off; called again when it changes
    /// (ViewManager.CategoryWritesChanged).
    public void ShowCategoryNote() =>
        CategoryNote.Visibility = ViewManager.CategoryWritesOn ? Visibility.Collapsed : Visibility.Visible;

    /// Shown or hidden (Visibility): its overlay window follows (ViewWindow.MailPanel.cs).
    public event Action? ShownChanged;

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == VisibilityProperty) ShownChanged?.Invoke();
    }

    /// Shown or hidden by the user: remembered for this view.
    public bool Shown
    {
        get => Visibility == Visibility.Visible;
        set
        {
            Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            if (Workspace == null || Settings.Current.EmailPanel.GetValueOrDefault(Workspace.Id) == value) return;
            Settings.Current.EmailPanel[Workspace.Id] = value;
            Settings.Current.Save();
        }
    }

    /// Show the panel for now (an email was selected for you) without changing the saved state.
    public void Reveal() => Visibility = Visibility.Visible;

    void UpdateHint()
    {
        var tagged = (Tagged.ItemsSource as List<MailRow>) ?? [];
        var n = tagged.Count + Emails.Items.Count;
        Hint.Visibility = n > 0 ? Visibility.Collapsed : Visibility.Visible;
        TaggedHeader.Visibility = tagged.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Count.Text = n > 0 ? n.ToString() : "";
        // Only the new ones still listed: one opened as a tab or removed meanwhile isn't counted.
        var fresh = _mail.Count(m => _fresh.Contains(m.EntryId));
        NewBadge.Visibility = fresh > 0 ? Visibility.Visible : Visibility.Collapsed;
        NewText.Text = $"{fresh} new";
        AutomationProperties.SetName(NewBadge, NewText.Text);
    }

    /// The header's ✕: the same as the email button in the window's top row.
    void Close_Click(object sender, RoutedEventArgs e) => Shown = false;
}

/// A tagged email as the panel shows it.
public sealed class MailRow(OutlookMail mail, bool isNew = false)
{
    public OutlookMail Mail { get; } = mail;
    public bool IsNew { get; } = isNew;
    public Visibility NewVisibility => IsNew ? Visibility.Visible : Visibility.Collapsed;
    public string Sender => Mail.Sender == "" ? "(unknown sender)" : Mail.Sender;
    public string Subject => Mail.Subject == "" ? "(no subject)" : Mail.Subject;
    /// For screen readers (the row style binds Title).
    public string Title => (IsNew ? "New. " : "") + (Mail.Unread ? "Unread. " : "") + $"{Sender}: {Subject}, {When}";
    public FontWeight Weight => Mail.Unread ? FontWeights.SemiBold : FontWeights.Normal;
    public Visibility DotVisibility => Mail.Unread ? Visibility.Visible : Visibility.Hidden;

    /// Time today, weekday this week, else the date.
    public string When
    {
        get
        {
            var d = Mail.Received;
            if (d == DateTime.MinValue) return "";
            var today = DateTime.Today;
            if (d.Date == today) return d.ToString("t");
            if (d.Date > today.AddDays(-7)) return d.ToString("ddd");
            return d.ToString(d.Year == today.Year ? "d MMM" : "d MMM yyyy");
        }
    }
}
