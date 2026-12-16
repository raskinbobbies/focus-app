namespace FocusApp;

/// True :focus-visible rules for the view-name pill: the focus ring shows only on explicit keyboard navigation
/// (Tab / Shift+Tab) or an F2-started rename, never on mouse click, context menu close, or window activation.
/// Pure, so the tests can check it.
public static class PillFocusRule
{
    /// The pill gets focus back only if focus was in the rename box (a click elsewhere already moved it).
    public static bool HandBackToPill(bool focusWasInRenameBox) => focusWasInRenameBox;

    /// The ring shows after a rename only if the rename was started from the keyboard (F2): that user is navigating
    /// by keys and needs to see where focus is. Mouse, menu, + New view, tray: no ring.
    public static bool ShowRing(bool startedByKeyboard) => startedByKeyboard;

    /// Only bare Tab or Shift+Tab navigates keyboard focus onto the pill (Ctrl+Tab switches tabs; Alt+Tab switches
    /// windows; other keys do not arm the pill's focus ring).
    public static bool IsTabNavigation(bool isTabKey, bool ctrl, bool alt) => isTabKey && !ctrl && !alt;

    /// When the pill receives keyboard focus, the ring draws only if focus arrived via keyboard Tab navigation or F2.
    public static bool ShowRingOnFocus(bool keyboardNav) => keyboardNav;
}
