namespace FocusApp.Outlook;

/// An email's categories as SetCategory sees them: the COM item in the app (OutlookService.ComItem), a fake in
/// the tests.
public interface ICategoryItem
{
    string? Categories { get; set; }
    /// Read only after Categories was set, as main reads Class and Sent: a sent or received item (or a non-mail
    /// item) is saved; an unsent email keeps the change in memory and it goes out with the message.
    bool SavesOnChange { get; }
    void Save();
}

/// "Let Focus change Outlook categories" (Settings.ChangeOutlookCategories, off by default and on every start):
/// the pure parts of the gate and the list arithmetic main's SetCategory does.
public static class CategoryWriteRule
{
    public const string OffNote = "Focus isn't changing Outlook categories.";

    /// Outlook's category list split as main's OutlookCom.SplitCategories did.
    public static List<string> Split(string? s) =>
        (s ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    /// The new list after adding or removing `cat` (optionally replacing it with `replacement`), or null when
    /// nothing changes. Main's SetCategory rules, unchanged.
    public static string? Edit(string? current, string cat, bool add, string? replacement = null)
    {
        var list = Split(current);
        bool has = list.RemoveAll(c => string.Equals(c, cat, StringComparison.OrdinalIgnoreCase)) > 0;
        if (add && has) return null; // already tagged: don't save an unchanged item
        if (add) list.Add(cat);
        else if (has && replacement != null) list.Add(replacement);
        else if (!has) return null;
        return string.Join(", ", list.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    /// The toast when emails dragged from Outlook's list weren't added because the switch is off; `tagged` were
    /// added before it went off.
    public static string DropOff(int tagged) => tagged == 0
        ? "Focus isn't changing Outlook categories, so emails can't be added to this panel. You can turn this on in Settings. You can still drag an open email's window onto the tabs."
        : $"Stopped after {tagged} {(tagged == 1 ? "email" : "emails")}: Focus stopped changing Outlook categories. You can turn this on in Settings.";

    /// A rename's retag loop: checks the switch before each item and stops when it is off, so no write
    /// starts after a switch-off. True when every item was reached; false leaves the rest for a later run.
    public static bool RetagWhileOn<T>(IEnumerable<T> items, Func<bool> writesOn, Action<T> retag)
    {
        foreach (var m in items)
        {
            if (!writesOn()) return false;
            retag(m);
        }
        return true;
    }

    /// The retag still owed after a stopped loop: the category the view's emails are moving from, or null when
    /// none is owed (none recorded, or the view is back on that same category).
    public static string? PendingRetag(string? from, string current) =>
        from == null || string.Equals(from, current, StringComparison.OrdinalIgnoreCase) ? null : from;

    /// The writes that move an email from the old view's category `from` (null: none) to `to`. Tag first, then
    /// untag, so a switch-off between the two leaves it in both views instead of neither. With both writes made,
    /// the final list and the number of saves are the same as main's untag-then-tag. The same category (ignoring
    /// case), or a name that isn't one clean list entry, keeps main's order, where the two orders would differ.
    public static (string Cat, bool Add)[] MoveSteps(string? from, string to) =>
        from == null ? [(to, true)]
        : string.Equals(from, to, StringComparison.OrdinalIgnoreCase) || !OneEntry(from) || !OneEntry(to) ? [(from, false), (to, true)]
        : [(to, true), (from, false)];

    /// A name that splits back into itself: only then does tag-first end as main's untag-then-tag.
    static bool OneEntry(string cat) => Split(cat) is [var only] && only == cat;

    public const string RemoveOff =
        "Focus isn't changing Outlook categories, so it can't remove this email from the view. You can turn this on in Settings.";

    // The notes shown while the switch is off (gone as soon as it is on).

    /// The email panel's line at the top of its list.
    public const string PanelOff =
        "Focus isn't changing Outlook categories, so this list shows only emails added before. Turn it on in Settings. It's off each time Focus starts.";

    /// Under each mail rule on the rules page, and under the email panel's "Always put … here" items.
    public const string RulePaused = "Paused: Focus isn't changing Outlook categories.";

    /// The help text of the email panel's "Remove from view", which is disabled.
    public const string RemoveOffHelp = "Off in Settings: Focus isn't changing Outlook categories.";
}

/// The one place an email's categories are written. Off: nothing is read or written and nothing is saved.
public static class CategoryWriter
{
    /// True when the item's categories were changed.
    public static bool Apply(bool writesOn, ICategoryItem item, string cat, bool add, string? replacement = null, bool saveUnsent = false)
    {
        if (!writesOn) return false;
        if (CategoryWriteRule.Edit(item.Categories, cat, add, replacement) is not { } next) return false;
        item.Categories = next;
        if (saveUnsent || item.SavesOnChange) item.Save();
        return true;
    }
}

/// A category write was asked for while the switch is off. Thrown before any Outlook call, so a caller that
/// clears its own state only after success keeps it.
public sealed class CategoryWritesOff() : InvalidOperationException(CategoryWriteRule.OffNote);
