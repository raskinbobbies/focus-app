using FocusApp.Outlook;

namespace FocusApp.Tasks;

/// TabBase and OutlookMail overloads for TaskCreateRules (app only: TabBase needs WPF).
public static partial class TaskCreateRules
{
    /// Builds a privacy-safe task draft from any single Focus tab (never reads WebTab.Url or ClosedTab.Path).
    public static TaskCreateDraft FromTab(TabBase tab) => tab switch
    {
        WindowTab w => w.IsEmail ? FromEmail(w.Title, w.MailEntryId) : FromApp(w.Title),
        WebTab web => FromWeb(web.Title),
        ClosedTab c => c.IsEmail ? FromEmail(c.Title, c.EntryId) : FromApp(c.Title),
        _ => FromApp(tab.Title),
    };

    /// Builds a privacy-safe task draft from a tagged Outlook email in the Email panel.
    public static TaskCreateDraft FromMail(OutlookMail mail) =>
        FromEmail(mail.Subject, mail.EntryId);
}
