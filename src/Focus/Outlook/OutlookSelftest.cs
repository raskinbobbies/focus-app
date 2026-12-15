using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace FocusApp.Outlook;

/// `Focus.exe --outlook-selftest`: attaches to Outlook, ensures "Focus: Selftest" and, for a view named ";"
/// (a name that used to break connecting), "Focus: Untitled view 68e8938d"; lists the Selftest items, opens the newest one
/// with Display(false), and logs every service event for 60 s to %LOCALAPPDATA%\Focus\debug.log, then exits.
/// Each NewInspector line is preceded by "[outlook] NewInspector 0x… raised by Activate" or "… by 500 ms poll".
/// Side effects: an Outlook window opens on the newest Selftest email (which may mark it read), and the two
/// master categories stay in Outlook until deleted. Otherwise no email changes (auto-tagging only applies to
/// replies in a "Focus: Selftest" conversation). Start it with Outlook closed and open Outlook within 60 s to
/// test the categories in Connect.
static class OutlookSelftest
{
    const string ViewId = "selftest", BadViewId = "selftest-bad";

    public static void Run(Application app)
    {
        static void Log(string s) => Store.Log("[selftest] " + s);
        Log("start; waiting up to 60 s for Outlook");
        // The gate as the app sets it (off on every start): set before the first EnsureCategoryAsync.
        var svc = new OutlookService(SynchronizationContext.Current!) { CategoryWrites = Settings.Current.ChangeOutlookCategories };
        if (!svc.CategoryWrites) Log("category writes off: selftest only reads");
        // Registered at once: when Outlook isn't running yet, Connect creates them later (issue #11 item 1).
        _ = svc.EnsureCategoryAsync(ViewId, "Selftest", Colors.Teal);
        _ = svc.EnsureCategoryAsync(BadViewId, ";", Colors.Orange);
        bool opened = false;

        svc.ConnectionChanged += async (_, connected) =>
        {
            Log(connected ? "connected" : "disconnected");
            if (!connected) return;
            try
            {
                await svc.EnsureCategoryAsync(ViewId, "Selftest", Colors.Teal);
                await svc.EnsureCategoryAsync(BadViewId, ";", Colors.Orange);
                Log("categories \"Focus: Selftest\" and \"Focus: Untitled view 68e8938d\" ensured");
                var items = await svc.ListAsync(ViewId);
                Log($"{items.Count} item(s) in \"Focus: Selftest\"");
                foreach (var m in items)
                    Log($"  {m.Received:yyyy-MM-dd HH:mm} {(m.Unread ? "*" : " ")} {(m.Sender == "" ? "(SenderName not read)" : m.Sender)} | {m.Subject} | conv {Short(m.ConversationId)} | id {Short(m.EntryId)}");
                // SenderName may be on the object-model guard list: an empty value means the read was
                // blocked (or a security prompt was declined).
                if (items.Count > 0)
                    Log($"SenderName read on {items.Count(m => m.Sender != "")} of {items.Count} item(s)");
                if (items.Count > 0 && !opened)
                {
                    opened = true;
                    var hwnd = await svc.OpenAsync(items[0].EntryId, items[0].StoreId);
                    Log($"opened newest with Display(false): hwnd 0x{hwnd:X}; expect a NewInspector Opened line within ~1 s (raised by Activate or the 500 ms poll)");
                }
            }
            catch (Exception ex) { Log($"failed: {ex.GetType().Name}: {ex.Message}"); }
        };
        svc.NewInspector += (_, e) =>
            Log($"NewInspector {e.Kind} hwnd 0x{e.Hwnd:X} \"{e.Subject}\" source 0x{e.SourceHwnd:X} id {Short(e.SourceEntryId)} view {e.SourceViewId ?? "-"}");
        svc.TaggedReplyArrived += (_, e) =>
            Log($"TaggedReplyArrived view {e.ViewId}: {e.Mail.Sender} | {e.Mail.Subject}");

        var stop = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        stop.Tick += (_, _) =>
        {
            stop.Stop();
            svc.Dispose();
            Log("done");
            app.Shutdown();
        };
        stop.Start();
    }

    static string Short(string? id) => string.IsNullOrEmpty(id) ? "-" : id.Length <= 12 ? id : "…" + id[^12..];
}
