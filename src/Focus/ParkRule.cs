namespace FocusApp;

/// What Park does with one tab, decided before the app is asked whether it's saved (Decision 17).
public enum ParkTabKind { Web, OfficeFile, Email, Compose, Other }

public enum ParkStep
{
    /// Stays held (hidden and throttled like any background tab).
    Keep,
    /// A built-in web page: kept as it is (forms, history, scroll) and suspended with a low memory target.
    SuspendPage,
    /// A workbook, document or email: close it if the app says it's saved, else keep it.
    CloseIfSaved,
}

/// What Park does with a window once its app has answered whether it's saved.
public enum ParkNext { Skip, Unsaved, Failed, Close }

/// Decision 17's pure rules (unit-tested): what may be closed, the toast, and the order tabs reopen in.
public static class ParkRule
{
    /// elevated: the window outranks Focus or is held through the admin helper (never closed).
    /// restorable: Focus can reopen exactly this (an Office file path it may open, an email Outlook knows by
    /// id). Web pages are never closed: a page can't be rebuilt exactly (a half-filled form, its history). sharedPath: another held tab shows the same file (closing one closes both).
    public static ParkStep StepFor(ParkTabKind kind, bool elevated, bool restorable, bool sharedPath = false) => kind switch
    {
        ParkTabKind.Web => ParkStep.SuspendPage,
        ParkTabKind.OfficeFile or ParkTabKind.Email when !elevated && restorable && !sharedPath => ParkStep.CloseIfSaved,
        _ => ParkStep.Keep,
    };

    /// A refused window counts with those Park couldn't close. Not if its tab has left the view, or its handle has no
    /// pid: it has probably gone, so nothing says that it's still open. That isn't proof, so its tab stays until a
    /// destroy event.
    public static bool StaysOpen(CloseEnd refused) => refused is not (CloseEnd.NotInView or CloseEnd.NoPid);

    /// check: made after the answer. Unless it's Ready, the answer doesn't count, as it may be about another window.
    public static ParkNext AfterAnswer(CloseEnd check, bool? saved) =>
        check != CloseEnd.Ready ? StaysOpen(check) ? ParkNext.Failed : ParkNext.Skip
        : saved switch { true => ParkNext.Close, false => ParkNext.Unsaved, null => ParkNext.Failed };

    /// Saves the window's greyed tab (mark, then save), then asks it to close (ask: CloseRule.Run, with its own
    /// checks). undo takes back mark. End is null if the first save failed: it's never asked. After a refusal the
    /// undo is saved too. If that fails (UndoSaved false), its tab stays saved as parked until a later save works:
    /// after a restart, resuming the view would also open it. It's one saved tab either way, never two.
    public static (CloseEnd? End, bool UndoSaved) Close(Action mark, Func<bool> save, Func<CloseEnd> ask, Action undo)
    {
        mark();
        if (!save()) { undo(); return (null, true); }
        var end = ask();
        if (end == CloseEnd.Asked) return (end, true);
        undo();
        return (end, save());
    }

    /// The entry an undo puts back: the one Park replaced (was), but only if this tab was already closing. A reused
    /// handle can still have another tab's old entry.
    public static T? PutsBack<T>(T? was, bool wasClosing) where T : class => was != null && wasClosing ? was : null;

    /// The Undo toast: "Parked “Work”." plus what stayed open to keep work safe.
    public static string Toast(string view, int unsavedFiles, int unsentEmails, int failed)
    {
        var parts = new List<string>();
        if (unsavedFiles > 0) parts.Add(unsavedFiles == 1 ? "1 unsaved file" : $"{unsavedFiles} unsaved files");
        if (unsentEmails > 0) parts.Add(unsentEmails == 1 ? "1 unsent email" : $"{unsentEmails} unsent emails");
        var text = $"Parked “{view}”.";
        if (parts.Count > 0) text += $" Kept {string.Join(" and ", parts)} open.";
        if (failed > 0) text += failed == 1 ? " 1 tab couldn't be closed, so it stays open." : $" {failed} tabs couldn't be closed, so they stay open.";
        return text;
    }

    /// A window Park asked to close still there after the wait: the app asked something (Save changes?).
    public static string AskedText(string app, string title, string view) =>
        $"{app} asked about “{title}” before closing, so it's on the desktop to answer. Its tab in “{view}” brings it back.";

    /// Resume reopens the parked tabs in tab order, the view's active tab first so it is the one on screen
    /// soonest. Indexes into the view's tab list.
    public static List<int> ResumeOrder(IReadOnlyList<bool> parked, int activeIndex)
    {
        var order = Enumerable.Range(0, parked.Count).Where(i => parked[i]).ToList();
        if (order.Remove(activeIndex)) order.Insert(0, activeIndex);
        return order;
    }

    /// Park needs another view that isn't parked, for the window to switch to (and Alt+`, the tray and the
    /// start to land on).
    public static bool CanPark(bool parked, int otherUnparkedViews) => !parked && otherUnparkedViews > 0;

    /// The saved flag (views and closed tabs): written only when parked, so files stay as they were for
    /// everything else and older builds ignore it; missing or malformed (Lenient: null) reads as not parked.
    public static bool? SaveFlag(bool parked) => parked ? true : null;
    public static bool LoadFlag(bool? saved) => saved == true;

    /// A window Park gave back is still the one it gave: same process id and the same process start time
    /// (a pid can be reused by another process once the first quits). An unknown start time (0, the process
    /// couldn't be read) never matches, so a new copy is opened instead of taking a window that may not be it.
    public static bool SameGivenBack(uint pid, long start, uint pidNow, long startNow) =>
        pid != 0 && pid == pidNow && start != 0 && start == startNow;
}
