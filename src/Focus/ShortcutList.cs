namespace FocusApp;

/// One line of the Keyboard & mouse list: the key or gesture, and what it does.
public sealed record ShortcutRow(string Keys, string Does);

/// A titled group of lines.
public sealed record ShortcutGroup(string Name, IReadOnlyList<ShortcutRow> Rows);

/// What Settings → General's read-only Keyboard & mouse section lists (controls review, batch E). Pure, so it's tested
/// without WPF. The global keys are only those Focus has registered (registered(id) for a Hotkeys id): a key another app
/// holds, or a Ctrl+Alt digit given up because AltGr types with it, is not listed. Alt+Q follows its setting.
public static class ShortcutList
{
    /// The groups, in the order shown. A group with no lines is left out.
    public static IReadOnlyList<ShortcutGroup> Build(
        Func<int, bool> registered,
        bool overviewShortcut,
        SwitcherShortcut switcherShortcut = SwitcherShortcut.CtrlAltSpace,
        bool switcherConflict = false)
    {
        var global = new List<ShortcutRow>();
        if (registered(HotkeyIds.CycleNext)) global.Add(new("Alt+`", "Switch to the view you used last. Keep Alt down and press ` again to go further; Alt+Shift+` goes back."));
        if (SwitcherShortcutRule.Key(switcherShortcut).Label is { } switcherLabel)
        {
            if (registered(HotkeyIds.Switcher))
                global.Add(new(switcherLabel, "Search every view and tab."));
            else if (switcherConflict)
                global.Add(new(switcherLabel, $"{switcherLabel} is in use by another app — pick another shortcut above."));
        }
        var digits = Enumerable.Range(1, 9).Where(d => registered(HotkeyIds.DigitBase + d)).ToList();
        if (digits.Count > 0) global.Add(new(Digits(digits), "Go to that view."));
        if (registered(HotkeyIds.DigitBase)) global.Add(new("Ctrl+Alt+0", "Show all windows."));
        if (overviewShortcut) global.Add(new("Alt+Q", "Show all views at once (the overview)."));
        if (registered(HotkeyIds.Glitch)) global.Add(new("Ctrl+Alt+G", "Save a glitch report of this moment."));

        var window = new List<ShortcutRow>
        {
            new("Ctrl+T", "New web tab."),
            new("Ctrl+W", "Give the tab's window back to the desktop. A web tab closes."),
            new("Ctrl+L", "Go to the address bar (web tab)."),
            new("Ctrl+Tab, Ctrl+Shift+Tab", "Next tab, previous tab."),
            new("F2", "Rename the view."),
            new("F6", "Move between the view and its side panels."),
            new("Delete", "On a tab: give its window back to the desktop. In the view menu: close the highlighted view."),
            new("Shift+F10 or the Menu key", "Open the menu of the tab or button that has the keyboard."),
            new("Ctrl+Space", "Add the tab to the selection or take it out."),
            new("Esc", "Clear the selection, hide the email panel, close a menu."),
        };

        var mouse = new List<ShortcutRow>
        {
            new("Click the view name", "The view menu."),
            new("Right-click the view name", "This view's options: rename, colour, title bars, split, close."),
            new("Double-click the view name", "Rename the view."),
            new("Mouse wheel over the view name", "Switch views."),
            new("Right-click a tab", "The tab menu."),
            new("Middle-click a tab", "Give its window back to the desktop. A web tab closes."),
            new("Ctrl-click or Shift-click tabs", "Select several tabs."),
            new("Drag a tab", "Reorder it, move it to another area, pane or view. Drop it outside Focus to give it back."),
            new("Ctrl+wheel over a tab bar", "Open the overview."),
            new("Drag a divider", "Resize the panes. Arrow keys resize too, and a double-click makes them equal."),
        };

        return new[] { new ShortcutGroup("Anywhere", global), new ShortcutGroup("In a view", window), new ShortcutGroup("Mouse", mouse) }
            .Where(g => g.Rows.Count > 0).ToList();
    }

    /// "Ctrl+Alt+1–9" when all nine are there, else the digits named: "Ctrl+Alt+1, 2, 5".
    public static string Digits(IReadOnlyList<int> digits) =>
        digits.Count == 9 ? "Ctrl+Alt+1–9" : "Ctrl+Alt+" + string.Join(", ", digits);
}
