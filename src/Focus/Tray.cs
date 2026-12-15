using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace FocusApp;

/// The notification-area icon (Decisions 5 and 8, build plan item 3). Its menu lists every view (dot,
/// name, tab count, a check on those showing), New view, Show all windows, Settings…, Start with Windows and Quit;
/// a left click shows the last-used view (after a --startup launch, the windows a normal start opens). WinForms' NotifyIcon re-adds the icon itself when Explorer
/// restarts (it handles the "TaskbarCreated" message). The menu is a WPF ContextMenu, so it has the
/// app's shared menu style (Theme/Menus.xaml) and follows the theme.
public sealed class Tray : IBalloons, IDisposable
{
    readonly ViewManager _views;
    readonly Forms.NotifyIcon _icon;
    readonly ContextMenu _menu = new() { Placement = PlacementMode.MousePoint };
    readonly Drawing.Icon _appIcon = LoadAppIcon();
    bool _disposed;

    public Tray(ViewManager views)
    {
        _views = views;
        _icon = new Forms.NotifyIcon
        {
            Icon = _appIcon,
            Text = "Focus",
            Visible = true,
        };
        _icon.BalloonTipClicked += (_, _) =>
        {
            var act = _balloonAction;
            _balloonAction = null;
            _balloonPrompts = false;
            if (act != null && Environment.TickCount64 <= _balloonUntil) Later(act);
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) Later(_views.ShowLast);
        };
        // The same message the old ContextMenuStrip opened on: WinForms shows its strip and raises
        // MouseUp(Right) only for WM_RBUTTONUP (not WM_CONTEXTMENU or NIN_KEYSELECT; checked by sending
        // each one), so whatever the keyboard did before (Shift+F10, the Menu key), it still does.
        _icon.MouseUp += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Right) ShowMenu();
        };
        // Again once shown, in case the popup had no window yet when ShowMenu asked.
        _menu.Opened += (_, _) => ForegroundMenu();
    }

    /// Opens the menu at the mouse.
    void ShowMenu()
    {
        if (_disposed) return;
        Rebuild();
        _menu.IsOpen = true;
        ForegroundMenu();
    }

    /// A popup of a background app doesn't get the keyboard or close on a click elsewhere, so the
    /// menu's own popup window is made the foreground window (the shell lets the icon's owner do that
    /// after a click). It needs no Focus window, so this works with every view window closed.
    void ForegroundMenu()
    {
        if (!_menu.IsOpen || System.Windows.PresentationSource.FromVisual(_menu) is not HwndSource src) return;
        if (Native.GetForegroundWindow() != src.Handle) Native.SetForegroundWindow(src.Handle);
        _menu.Focus();
    }

    /// Show the one-time hint that ✕ doesn't quit.
    public void Hint(string text)
    {
        _balloonAction = null;
        _balloonPrompts = false;
        if (!_disposed) _icon.ShowBalloonTip(5000, "Focus", text, Forms.ToolTipIcon.Info);
    }

    /// A plain balloon, only while no other balloon's click is pending (a prompting one's may go: it is in
    /// Settings too): a click on this one would run that one's action (Windows doesn't say which balloon was
    /// clicked). False: not shown.
    public bool HintIfFree(string text)
    {
        if (_disposed || (Pending && !_balloonPrompts)) return false;
        Hint(text);
        return true;
    }

    // What clicking the current balloon does, until when (Environment.TickCount64). Windows may keep
    // a balloon in the notification centre long after, so a late click does nothing.
    // Windows doesn't say which balloon a click was on, so there is one action at a time (see Notify).
    Action? _balloonAction;
    bool _balloonPrompts;
    long _balloonUntil;

    bool Pending => _balloonAction != null && Environment.TickCount64 <= _balloonUntil;

    /// A plain message while a click may be pending: a pending plain action (Undo) keeps its click, so a click
    /// on this one may run it, never a prompt; a pending prompting one loses its click (it is in Settings too).
    public void Plain(string text)
    {
        if (_disposed) return;
        if (Pending && !_balloonPrompts) _icon.ShowBalloonTip(5000, "Focus", text, Forms.ToolTipIcon.Info);
        else Hint(text);
    }

    /// A balloon that runs onClick if it's clicked within the given time (e.g. Undo with no view window open);
    /// its text ends "Click {clickTo}." Windows doesn't say which balloon a click was on, so there is one click
    /// at a time, and a click on an older balloon's entry runs the current one's action. So that this never
    /// opens a prompt the user didn't pick:
    /// prompts: the action leads to a UAC prompt (Install, Start, Restart helper, Show hidden admin windows), else
    /// plain (Undo). A pending balloon hands its click only to a plain action, and only if it prompts (Undo keeps
    /// its click). Any other overlap collides: a prompting arrival, or a plain one on a plain one. Then this one
    /// shows as withoutClick (default: its text without "Click …"; null: not at all), with no click of its own;
    /// a pending prompting one loses its click too, a pending plain one (Undo) keeps it.
    /// True: this balloon has its click.
    public bool Notify(string text, string clickTo, Action onClick, TimeSpan within, bool prompts = false,
        string? withoutClick = "")
    {
        if (_disposed) return false;
        if (Pending)
        {
            if (prompts || !_balloonPrompts)
            {
                var plain = withoutClick == "" ? text : withoutClick;
                Store.Log($"tray: balloon {(plain != null ? "shown without its click" : "not shown")}: another balloon's click was pending"
                    + (_balloonPrompts ? " (a prompt's: it loses its click too)" : prompts ? " (a plain one's: it keeps its click)" : " (both lose their click)"));
                if (_balloonPrompts || !prompts) { _balloonAction = null; _balloonPrompts = false; }
                if (plain != null) _icon.ShowBalloonTip(5000, "Focus", plain, Forms.ToolTipIcon.Info);
                return false;
            }
            Store.Log("tray: a plain balloon took a pending prompt's click (it is in Settings too)");
        }
        _balloonAction = onClick;
        _balloonPrompts = prompts;
        _balloonUntil = Environment.TickCount64 + (long)within.TotalMilliseconds;
        _icon.ShowBalloonTip((int)within.TotalMilliseconds, "Focus", $"{text} Click {clickTo}.", Forms.ToolTipIcon.Info);
        return true;
    }

    /// Built on every open, so names and colours are always current.
    void Rebuild()
    {
        _menu.Items.Clear();
        if (_views.Views.Count == 0) _menu.Items.Add(new MenuItem { Header = "No views", IsEnabled = false });
        foreach (var ws in _views.Views)
        {
            var view = ws;
            // Checked: views on screen (the main window's, and popped-out ones whose window is open).
            // Clicking a view switches the main window to it, or brings its own window forward.
            var name = string.IsNullOrWhiteSpace(ws.Name) ? "(unnamed)" : ws.Name;
            var item = new MenuItem
            {
                Header = ViewWindow.Dot(ws.Colour, name),
                IsChecked = _views.IsShowing(ws),
                InputGestureText = (ws.Parked ? "Parked · " : "") + (ws.TabCount == 1 ? "1 tab" : $"{ws.TabCount} tabs"),
            };
            AutomationProperties.SetName(item, name);
            AutomationProperties.SetHelpText(item, item.InputGestureText + (item.IsChecked ? ", showing" : ""));
            item.Click += (_, _) => Later(() => _views.Open(view));
            _menu.Items.Add(item);
        }
        var add = NewViewItem.Make();
        add.Click += (_, _) => Later(_views.NewView);
        _menu.Items.Add(add);
        if (_views.Views.Count > 0)
        {
            var all = new MenuItem { Header = "Show all windows", InputGestureText = ViewMenuRules.ShowAllHint(_views.HotkeyRegistered(Hotkeys.DigitBase)), IsChecked = _views.ShowingAll };
            all.Click += (_, _) => Later(_views.ShowAll);
            _menu.Items.Add(all);
        }
        _menu.Items.Add(new Separator());
        // Admin windows an earlier session left hidden (WindowGuard.RestoreOrphans): the offer again, until shown.
        if (!Native.SelfElevated && WindowGuard.HiddenAdminOrphanCount is var hidden and > 0)
        {
            var show = new MenuItem { Header = "Show hidden admin windows…", InputGestureText = hidden.ToString() };
            AutomationProperties.SetHelpText(show, hidden == 1 ? "1 hidden admin window" : $"{hidden} hidden admin windows");
            show.Click += (_, _) => Later(() => _views.OfferHiddenAdminOrphans(asked: true));
            _menu.Items.Add(show);
        }
        var settings = new MenuItem { Header = "Settings…" };
        settings.Click += (_, _) => Later(() => SettingsWindow.Open(_views.FrontWindow, _views));
        _menu.Items.Add(settings);
        // Read on every open, so a value changed elsewhere (Task Manager, a moved exe) shows as it is.
        var startup = new MenuItem { Header = "Start with Windows", IsCheckable = true, IsChecked = StartWithWindows.IsOn() };
        startup.Click += (_, _) =>
        {
            var on = startup.IsChecked; // already toggled by the click
            Later(() => { if (!StartWithWindows.Set(on)) Hint("Couldn't change Start with Windows."); });
        };
        _menu.Items.Add(startup);
        var overlay = new MenuItem { Header = "Show floating view switcher", IsCheckable = true, IsChecked = Settings.Current.ShowViewOverlay };
        overlay.Click += (_, _) =>
        {
            var on = overlay.IsChecked; // already toggled by the click
            Later(() => { if (!ViewOverlay.SetShown(on)) Hint("Couldn't save settings. This change lasts until Focus quits."); });
        };
        _menu.Items.Add(overlay);
        // The last layout events into a file next to debug.log (Glitch.WriteReport): no screenshots.
        var glitch = new MenuItem { Header = "Report a glitch" };
        // Plain, not Hint: a pending Undo balloon keeps its click.
        glitch.Click += (_, _) => Later(() => Plain(GlitchRules.SavedMessage(Glitch.WriteReport(), Glitch.LastCount)));
        _menu.Items.Add(glitch);
        _menu.Items.Add(new Separator());
        var quit = new MenuItem { Header = "Quit" };
        quit.Click += (_, _) => Later(_views.Quit);
        _menu.Items.Add(quit);
    }

    // After the menu has closed: Quit disposes this icon, and a window activates better then.
    static void Later(Action a) => System.Windows.Application.Current?.Dispatcher.BeginInvoke(a);

    /// Focus.ico's frame for the notification area's size (16 px at 100%, 20 at 125%, 24 at 150%,
    /// 32 at 200%), so Windows doesn't shrink a big frame into a blurry one.
    static Drawing.Icon LoadAppIcon()
    {
        using var s = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/Focus.ico")).Stream;
        return new Drawing.Icon(s, Forms.SystemInformation.SmallIconSize);
    }

    /// Removes the icon now, so it doesn't linger in the notification area.
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _icon.Visible = false;
        _icon.Dispose();
        _appIcon.Dispose();
        _menu.IsOpen = false;
    }
}
