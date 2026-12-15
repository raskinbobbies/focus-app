namespace FocusApp.Outlook;

/// An email's Outlook ids, exactly as Outlook returned them.
public readonly record struct MailIds(string? EntryId, string? StoreId);

/// The one Outlook item Park asks about. It has no way to get another item from the email's window, so the
/// ids and the state always come from the same one.
public interface IMailItem
{
    string? EntryId { get; }
    string? StoreId { get; }
    /// Null: the item has no Sent.
    bool? Sent { get; }
    bool Saved { get; }
}

/// Whether Park may use Outlook's answer about an email (pure, unit-tested). Outlook can reuse a window's
/// handle for another email, so the handle alone doesn't show that it's the tab's email. Null (not known)
/// always keeps the email open.
public static class MailIdRule
{
    /// Both ids are known on both sides and match exactly. An entry id can change when its email moves: that's
    /// no match, so the email stays open.
    public static bool Same(MailIds expected, MailIds now) =>
        Matches(expected.EntryId, now.EntryId) && Matches(expected.StoreId, now.StoreId);

    static bool Matches(string? expected, string? now) =>
        !string.IsNullOrEmpty(expected) && string.Equals(expected, now, StringComparison.Ordinal);

    /// True: it's the expected email, sent or received, with no unsaved changes. False: it's that email, but it
    /// is unsent (or has no Sent) or has unsaved changes. Null: not known. Its state is never read unless both
    /// ids match. isDead: Outlook has gone, which goes on to the caller so that it disconnects.
    public static bool? Saved(MailIds expected, IMailItem item, Func<Exception, bool> isDead)
    {
        try
        {
            if (!Same(expected, new MailIds(item.EntryId, item.StoreId))) return null;
            return item.Sent == true && item.Saved;
        }
        catch (Exception ex) when (!isDead(ex)) { return null; }
    }

    /// The answer, once Park has waited for it: not known if the tab's ids aren't the ones it asked with.
    public static bool? AfterWait(MailIds asked, MailIds now, bool? answer) => Same(asked, now) ? answer : null;
}
