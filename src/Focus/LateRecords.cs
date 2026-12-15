namespace FocusApp;

/// Pure rule for attached-windows.json once the start has dealt with the last run's records
/// (WindowGuard.RestoreFromFile), after the ones kept for another try went back in (KeepForRetry).
public static class StartRecords
{
    /// Delete: nothing to keep. Keep: rewritten with just this run's records. KeepStale: that rewrite failed, so
    /// the file is left as it was. The trade-off: it still holds the kept records (they came from it), so a kill
    /// can't orphan their windows, as deleting it would; but it also holds the records dealt with now, which a
    /// kill before the next save would have the next start go over again (re-showing an app hidden to the tray
    /// since). So the rewrite is tried again soon (WindowGuard.RewriteSoon). KeepForHiddenAdmin: the hidden admin
    /// windows' own file couldn't be written, so this one holds them (CarryHidden).
    public enum FileStep { Delete, Keep, KeepStale, KeepForHiddenAdmin }

    /// hiddenAdminSaved: their own file was written, or there are none. kept: records in memory now.
    /// persist: rewrites the file with them; only called when there's something to keep.
    public static FileStep AfterRestore(bool hiddenAdminSaved, int kept, Func<bool> persist)
    {
        if (!hiddenAdminSaved) return FileStep.KeepForHiddenAdmin;
        if (kept == 0) return FileStep.Delete;
        return persist() ? FileStep.Keep : FileStep.KeepStale; // never deleted: the kept records would be only in memory
    }
}

/// Pure rule for saving that a window was given back while its record is kept for clean-up
/// (WindowGuard.SaveGivenBack). That save writes every record, so it looks at every window.
public static class GivenRecords
{
    /// False if the save could lose a window Focus may still own: the next start doesn't show one saved as given
    /// back, or one with no record.
    /// - Every record marked given has finished its give-back (settled), and its window isn't owned by Focus: the
    ///   owner change may have failed.
    /// - Every window Focus still owns has a record in this save. One may have been dropped in memory but still be
    ///   in the file, if that save failed.
    /// saved: what would be written. everOwned: every window Focus has owned this run.
    public static bool MaySave(IReadOnlyList<(long Hwnd, bool Given, bool Settled)> saved, IEnumerable<long> everOwned,
        Func<long, bool> ownedByFocus) =>
        saved.All(r => !r.Given || r.Settled && !ownedByFocus(r.Hwnd))
        && everOwned.All(h => saved.Any(r => r.Hwnd == h) || !ownedByFocus(h));
}

/// Pure rules for the last run's crash records when attached-windows.json is read late (it couldn't be read at
/// start, WindowGuard.TryReadLate). Keyed by HWND only, so the tests can use any record type.
public static class LateRecords
{
    /// Inherit: this run holds a record of the window now, so that record takes over the old one's crop and frame
    /// (WindowGuard.InheritLate) and the window isn't touched. Finish: this run held it and gave it back already,
    /// so only the old crop and frame are undone (the record is marked given). GiveBack: what the start does with
    /// any record (WindowGuard.GiveBackRecords).
    public enum Fate { Inherit, Finish, GiveBack }

    public static Fate FateOf(long hwnd, ISet<long> heldNow, ISet<long> everOwned) =>
        heldNow.Contains(hwnd) ? Fate.Inherit : everOwned.Contains(hwnd) ? Fate.Finish : Fate.GiveBack;

    /// WindowGuard.Add: a new attach (mustSave) goes into the records only once the late read is settled (none
    /// to come or running). Published earlier, the read would count its window as held and not give it back.
    public static bool MayPublish(bool mustSave, bool lateSettled) => !mustSave || lateSettled;

    /// WindowGuard.Publish: a record captured before the late read finished is captured again when that read
    /// dealt with its window (touched: null until the read is done).
    public static bool CaptureAgain(bool capturedBeforeLateRead, IReadOnlySet<long>? touched, long hwnd) =>
        capturedBeforeLateRead && touched != null && touched.Contains(hwnd);

    /// WindowGuard.TryReadLate: how long a caller waits for a late read another thread is running (its give-back
    /// can hang on a hung app). A background thread waits WaitMs. The UI thread waits UiWaitMs once per attach
    /// (WindowTab, then Add's two tries): having given up less than UiGaveUpMs ago, it doesn't wait again, so the
    /// attach is refused (still unsettled, it isn't published) after UiWaitMs at most.
    public const int WaitMs = 3000, UiWaitMs = 250, UiGaveUpMs = 2000;
    public static int WaitFor(bool uiThread, long msSinceUiGaveUp) =>
        !uiThread ? WaitMs : msSinceUiGaveUp < UiGaveUpMs ? 0 : UiWaitMs;

    /// What WindowGuard.Persist writes: this run's records, then the carried and late ones of windows this run
    /// holds no record of, one per window (carried first).
    public static T[] ToSave<T>(T[] snapshot, IEnumerable<T> carried, IEnumerable<T> late, Func<T, long> hwnd)
    {
        var mine = snapshot.Select(hwnd).ToHashSet();
        var extra = carried.Concat(late).Where(c => !mine.Contains(hwnd(c))).DistinctBy(hwnd).ToArray();
        return extra.Length == 0 ? snapshot : [.. snapshot, .. extra];
    }
}
