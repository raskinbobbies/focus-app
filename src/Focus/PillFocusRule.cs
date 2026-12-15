namespace FocusApp;

/// Where keyboard focus goes when the view-name rename box closes, and whether WPF may draw the pill's focus ring
/// there. The ring is for Tab navigation. Enter or Esc in the rename box is a key press too, so handing focus back
/// to the pill would draw the ring after every rename (and after the rename that follows + New view), even for one
/// started with the mouse. Pure, so the tests can check it.
public static class PillFocusRule
{
    /// The pill gets focus back only if focus was in the rename box (a click elsewhere already moved it).
    public static bool HandBackToPill(bool focusWasInRenameBox) => focusWasInRenameBox;

    /// The ring shows after a rename only if the rename was started from the keyboard (F2): that user is navigating
    /// by keys and needs to see where focus is. Mouse, menu, + New view, tray: no ring.
    public static bool ShowRing(bool startedByKeyboard) => startedByKeyboard;
}
