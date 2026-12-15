using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace FocusApp;

/// The content area for a closed tab: "isn't open" with Open and Remove from view, "Opening…" while the app opens
/// it, and "Couldn't find it" (Remove only) when the file or email is gone.
/// A closed app window: "isn't open" with Start (the app; a safe exe only) and Remove from view.
public partial class ClosedTabPane : UserControl
{
    public event Action<ClosedTab>? OpenRequested;
    public event Action<ClosedTab>? RemoveRequested;

    ClosedTab? _tab;

    public ClosedTabPane() => InitializeComponent();

    /// Show tab's pane (null hides it).
    public void Show(ClosedTab? tab)
    {
        if (_tab != null) _tab.PropertyChanged -= Changed;
        _tab = tab;
        Visibility = tab == null ? Visibility.Collapsed : Visibility.Visible;
        if (tab == null) return;
        tab.PropertyChanged += Changed;
        Update();
    }

    void Changed(object? sender, PropertyChangedEventArgs e) => Update();

    void Update()
    {
        if (_tab is not { } t) return;
        Icon.Source = t.Icon;
        Glyph.Text = t.Icon == null ? t.FallbackGlyph : "";
        Title.Text = t.Title;
        var what = t.IsEmail ? "email" : OfficeDocs.IsWord(t.App) ? "document" : "workbook";
        Line.Text = t.IsApp ? t.State == ClosedState.Opening ? $"Starting {t.AppName}… Its window joins this tab when it opens."
            : $"This {t.AppName} window isn't open. It was in this view when Focus last closed."
            : t.State switch
        {
            ClosedState.Opening => $"Opening in {t.AppName}…",
            ClosedState.Missing => "Couldn't find it." + (t.IsEmail
                ? " It may have been deleted or moved to a folder Outlook can't reach."
                : " It may have been moved, renamed or deleted."),
            ClosedState.NoOutlook => "Outlook isn't running. Start Outlook, then open the email again.",
            _ => $"This {what} isn't open. It was in this view when Focus last closed.",
        };
        Where.Text = t.Path ?? "";
        Where.Visibility = t.Path == null ? Visibility.Collapsed : Visibility.Visible;
        OpenButton.Content = t.IsApp ? $"Start {t.AppName}" : t.State == ClosedState.NoOutlook ? "Try again" : $"Open in {t.AppName}";
        // An app is only started from a safe exe (ClosedTab.StartPath); otherwise Remove from view is all there is.
        OpenButton.Visibility = t.State == ClosedState.Missing || t.IsApp && t.StartPath == null ? Visibility.Collapsed : Visibility.Visible;
        OpenButton.IsEnabled = t.State != ClosedState.Opening;
        RemoveButton.IsDefault = OpenButton.Visibility != Visibility.Visible;
        AutomationProperties.SetName(this, $"{t.Title}. {Line.Text}");
    }

    void Open_Click(object sender, RoutedEventArgs e) { if (_tab != null) OpenRequested?.Invoke(_tab); }
    void Remove_Click(object sender, RoutedEventArgs e) { if (_tab != null) RemoveRequested?.Invoke(_tab); }
}
