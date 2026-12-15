using System.Text.Json;
using System.Text.Json.Nodes;

namespace FocusApp;

/// Decision 20 (owner, 2026-11-28): an auto-sort rule, "windows like this go to view X". Every condition given
/// must match (case-insensitive); a rule with none never matches. Saved in settings.json (Settings.SortRules).
/// A window rule has window conditions (Process, Folder, TitleContains); an email rule has email ones (Sender,
/// SubjectContains) and no window ones. A rule with both kinds never matches either: windows and mail never mix.
public sealed record SortRule
{
    public Guid Id { get; init; } = Guid.NewGuid();
    /// The view's Workspace.Id: a renamed view keeps its rules. A rule whose view was deleted is kept, unused.
    public Guid ViewId { get; init; }
    /// The app's exe name without ".exe" ("EXCEL"), as Native.GetProcessName gives it.
    public string? Process { get; init; }
    /// A folder the window's file is in (or below): Excel and Word windows, whose path Focus can ask (OfficeDocs).
    public string? Folder { get; init; }
    public string? TitleContains { get; init; }
    /// Email: the sender's address ("bob@acme.com") or a domain ("@acme.com"). New Inbox mail only.
    public string? Sender { get; init; }
    public string? SubjectContains { get; init; }
    public bool Enabled { get; init; } = true;
}

/// What a rule is checked against: a newly shown window, or a tab (for its menu). FilePath: null when unknown.
public readonly record struct SortSubject(string Process, string? FilePath, string Title);

/// A new email an email rule is checked against. SenderAddress: the SMTP address, null when unknown.
public readonly record struct MailSubject(string? SenderAddress, string Subject);

/// Pure: which rule sends a window where (tests/Focus.Tests). ViewManager.NewWindows acts on it.
public static class SortRules
{
    /// The first enabled rule that matches and whose view still exists: the specific ones (with a folder or title
    /// text) first, so "Excel files from C:\Work → B" wins over an earlier "Excel windows → A"; then list order.
    public static SortRule? Match(IEnumerable<SortRule> rules, SortSubject s, IReadOnlySet<Guid> liveViews)
    {
        var list = rules as IReadOnlyList<SortRule> ?? rules.ToList();
        foreach (var specific in new[] { true, false })
            foreach (var r in list)
                if (IsSpecific(r) == specific && r.Enabled && liveViews.Contains(r.ViewId) && Matches(r, s)) return r;
        return null;
    }

    static bool IsSpecific(SortRule r) => !string.IsNullOrWhiteSpace(r.Folder) || !string.IsNullOrEmpty(r.TitleContains);

    /// Email rules (Decision 20, PR 2): the first enabled one that matches new mail and whose view still exists.
    /// Specific first (a full address or subject text), so "mail from bob@acme.com → B" wins over an earlier
    /// "mail from @acme.com → A"; then list order.
    public static SortRule? MatchMail(IEnumerable<SortRule> rules, MailSubject m, IReadOnlySet<Guid> liveViews)
    {
        var list = rules as IReadOnlyList<SortRule> ?? rules.ToList();
        foreach (var specific in new[] { true, false })
            foreach (var r in list)
                if (IsMailSpecific(r) == specific && r.Enabled && liveViews.Contains(r.ViewId) && MatchesMail(r, m)) return r;
        return null;
    }

    static bool IsMailSpecific(SortRule r) =>
        !string.IsNullOrEmpty(r.SubjectContains) || (!string.IsNullOrWhiteSpace(r.Sender) && !IsDomain(r.Sender));

    static bool HasWindowCondition(SortRule r) =>
        !string.IsNullOrWhiteSpace(r.Process) || !string.IsNullOrWhiteSpace(r.Folder) || !string.IsNullOrEmpty(r.TitleContains);

    static bool HasMailCondition(SortRule r) => !string.IsNullOrWhiteSpace(r.Sender) || !string.IsNullOrEmpty(r.SubjectContains);

    /// A rule for app windows: window conditions and no email ones.
    public static bool IsWindowRule(SortRule r) => HasWindowCondition(r) && !HasMailCondition(r);

    /// A rule for new mail: email conditions and no window ones.
    public static bool IsMailRule(SortRule r) => HasMailCondition(r) && !HasWindowCondition(r);

    /// "@acme.com" is a domain; "bob@acme.com" an address.
    public static bool IsDomain(string sender) => sender.Trim().StartsWith('@');

    public static bool MatchesMail(SortRule r, MailSubject m)
    {
        if (!IsMailRule(r)) return false;
        if (!string.IsNullOrWhiteSpace(r.Sender))
        {
            if (m.SenderAddress is not { Length: > 0 } a) return false;
            var want = r.Sender.Trim();
            a = a.Trim();
            if (IsDomain(want) ? !InDomain(a, want[1..]) : !string.Equals(a, want, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        if (!string.IsNullOrEmpty(r.SubjectContains) && !m.Subject.Contains(r.SubjectContains, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// address is at domain or a subdomain of it: "bob@mail.acme.com" is at "acme.com", "bob@notacme.com" isn't.
    static bool InDomain(string address, string domain)
    {
        var at = address.LastIndexOf('@');
        if (at < 0 || domain.Length == 0) return false;
        var host = address[(at + 1)..];
        return string.Equals(host, domain, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
    }

    /// A free-mail provider ("@gmail.com", "@yahoo.co.uk"): the email panel offers no domain rule for it, which
    /// would take mail from strangers.
    public static bool IsFreeMail(string domain)
    {
        var d = domain.Trim().TrimStart('@').ToLowerInvariant();
        return FreeMail.Contains(d) || d.StartsWith("yahoo.") || d.StartsWith("gmx.") || d.StartsWith("yandex.");
    }

    static readonly HashSet<string> FreeMail = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "googlemail.com", "outlook.com", "hotmail.com", "live.com", "msn.com",
        "icloud.com", "me.com", "aol.com", "proton.me", "protonmail.com", "mail.ru", "qq.com", "163.com", "126.com",
        "web.de", "comcast.net", "att.net", "verizon.net", "zoho.com", "fastmail.com",
    };

    /// Whether deciding new mail needs its sender's address (read only then: Outlook may guard it).
    public static bool WantsSender(IEnumerable<SortRule> rules) =>
        rules.Any(r => r.Enabled && IsMailRule(r) && !string.IsNullOrWhiteSpace(r.Sender));

    /// The domain a rule offers for an address: "@acme.com" for "bob@mail.acme.com" (the last two labels, or three
    /// under a short second level like "acme.co.uk"); null for something that isn't an address.
    public static string? DomainOf(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        var a = address.Trim();
        var at = a.LastIndexOf('@');
        if (at <= 0 || at >= a.Length - 1) return null;
        var labels = a[(at + 1)..].ToLowerInvariant().Split('.');
        var keep = labels.Length > 2 && labels[^1].Length == 2 && ShortSecondLevels.Contains(labels[^2]) ? 3 : 2;
        return "@" + string.Join('.', labels[^Math.Min(keep, labels.Length)..]);
    }

    static readonly HashSet<string> ShortSecondLevels = ["co", "com", "org", "net", "ac", "gov", "edu"];

    /// The email rules for view that match m (Stop putting … here in the email panel), enabled or not.
    public static List<SortRule> ForViewMail(IEnumerable<SortRule> rules, Guid view, MailSubject m) =>
        rules.Where(r => r.ViewId == view && MatchesMail(r, m)).ToList();

    /// An app a rule may be made for and act on: not one whose name Focus couldn't read ("?"), nor a host that
    /// runs many apps' windows (Store apps' ApplicationFrameHost, Java's javaw).
    public static bool CanRule(string? process) =>
        !string.IsNullOrWhiteSpace(process) && process != "?" && !SharedHosts.Contains(AppKey(process));

    static readonly HashSet<string> SharedHosts = new(StringComparer.OrdinalIgnoreCase)
        { "ApplicationFrameHost", "javaw", "java", "dllhost", "rundll32" };

    public static bool HasCondition(SortRule r) => HasWindowCondition(r) || HasMailCondition(r);

    public static bool Matches(SortRule r, SortSubject s)
    {
        if (!IsWindowRule(r)) return false;
        if (!string.IsNullOrWhiteSpace(r.Process) && !SameApp(r.Process, s.Process)) return false;
        if (!string.IsNullOrWhiteSpace(r.Folder) && (s.FilePath is not { Length: > 0 } p || !InFolder(p, r.Folder))) return false;
        if (!string.IsNullOrEmpty(r.TitleContains) && !s.Title.Contains(r.TitleContains, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// Whether deciding a window of process needs its file path: an enabled rule for it (or for any app) has a folder.
    public static bool WantsPath(IEnumerable<SortRule> rules, string process) =>
        rules.Any(r => r.Enabled && IsWindowRule(r) && !string.IsNullOrWhiteSpace(r.Folder)
            && (string.IsNullOrWhiteSpace(r.Process) || SameApp(r.Process, process)));

    /// "EXCEL", "excel.exe" and a path to it are one app.
    public static bool SameApp(string a, string b) => string.Equals(AppKey(a), AppKey(b), StringComparison.OrdinalIgnoreCase);

    static string AppKey(string name)
    {
        var n = name.Trim().Trim('"').Trim();
        n = n[(n.LastIndexOfAny(['\\', '/']) + 1)..];
        return n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n;
    }

    /// path is in folder or below it: "C:\Work\a.xlsx" is in "C:\Work" and "c:\work\", not in "C:\Wor".
    /// A OneDrive/SharePoint URL works the same way with '/'.
    public static bool InFolder(string path, string folder)
    {
        var f = Norm(folder).TrimEnd('\\');
        var p = Norm(path);
        if (f.Length == 0) return false;
        return p.Length > f.Length && p.StartsWith(f, StringComparison.OrdinalIgnoreCase) && p[f.Length] == '\\';
    }

    static string Norm(string s) => s.Trim().Replace('/', '\\');

    /// The folder a file is in, as a rule keeps it ("C:\Work" or "https://x.sharepoint.com/Docs"); null without one.
    public static string? FolderOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var p = path.Trim();
        var cut = p.LastIndexOfAny(['\\', '/']);
        if (cut <= 0) return null;
        var f = p[..cut];
        if (f.EndsWith(':') || f.EndsWith("//")) return null; // a drive or a URL's host, not a folder: "C:" alone or "https:/"
        return f;
    }

    /// The same conditions (whatever the view): Always put … here on another view moves the rule, not adds one.
    public static bool SameConditions(SortRule a, SortRule b) =>
        Eq(a.Process is { } ap ? AppKey(ap) : null, b.Process is { } bp ? AppKey(bp) : null)
        && Eq(a.Folder is { } af ? Norm(af).TrimEnd('\\') : null, b.Folder is { } bf ? Norm(bf).TrimEnd('\\') : null)
        && string.Equals(a.TitleContains ?? "", b.TitleContains ?? "", StringComparison.OrdinalIgnoreCase)
        && Eq(a.Sender, b.Sender)
        && string.Equals(a.SubjectContains ?? "", b.SubjectContains ?? "", StringComparison.OrdinalIgnoreCase);

    static bool Eq(string? a, string? b) =>
        string.Equals(string.IsNullOrWhiteSpace(a) ? "" : a.Trim(), string.IsNullOrWhiteSpace(b) ? "" : b.Trim(), StringComparison.OrdinalIgnoreCase);

    /// Adds rule (Always put … here). A rule with the same conditions is replaced in its place: Moved is the
    /// view it was for when that was another view (told "Rule moved"), null when it is new or was for this view.
    public static (List<SortRule> Rules, Guid? MovedFrom) Put(IReadOnlyList<SortRule> rules, SortRule rule)
    {
        var list = rules.ToList();
        var i = list.FindIndex(r => SameConditions(r, rule));
        if (i < 0) { list.Add(rule); return (list, null); }
        var old = list[i];
        list[i] = rule with { Id = old.Id };
        return (list, old.ViewId != rule.ViewId ? old.ViewId : null);
    }

    /// How the tab menu names a rule: "Microsoft Excel windows", "Microsoft Excel files from C:\Work",
    /// "… titled “Budget”". app: the rule's app as shown (or "Windows" for a rule of any app).
    public static string Describe(SortRule r, string app)
    {
        if (HasMailCondition(r))
        {
            var m = !string.IsNullOrWhiteSpace(r.Sender) ? $"Mail from {r.Sender.Trim()}" : "Mail";
            return string.IsNullOrEmpty(r.SubjectContains) ? m : $"{m} about “{r.SubjectContains}”";
        }
        var any = string.IsNullOrWhiteSpace(r.Process);
        var s = !string.IsNullOrWhiteSpace(r.Folder) ? $"{(any ? "Files" : app + " files")} from {r.Folder}" : any ? "Windows" : $"{app} windows";
        return string.IsNullOrEmpty(r.TitleContains) ? s : $"{s} titled “{r.TitleContains}”";
    }

    /// A settings.json read late (it couldn't be read at start): this run's rules, then each of the file's that this
    /// run has neither by Id nor by its conditions, in the file's order. Returns how many were taken.
    public static (List<SortRule> Rules, int Taken) Merge(IReadOnlyList<SortRule> thisRun, IEnumerable<SortRule> file)
    {
        var list = thisRun.ToList();
        var n = 0;
        foreach (var r in file)
        {
            if (list.Any(m => m.Id == r.Id || SameConditions(m, r))) continue;
            list.Add(r);
            n++;
        }
        return (list, n);
    }

    /// The rules for view that match s (Stop putting … here), enabled or not.
    public static List<SortRule> ForView(IEnumerable<SortRule> rules, Guid view, SortSubject s) =>
        rules.Where(r => r.ViewId == view && Matches(r, s)).ToList();

    /// settings.json's SortRules array. An entry this build can't read (no view, no condition, a wrong type) is
    /// skipped, not a reason to throw the whole file away.
    public static List<SortRule> Parse(JsonArray? array)
    {
        var list = new List<SortRule>();
        foreach (var node in array ?? new JsonArray())
        {
            if (node is not JsonObject o) continue;
            try
            {
                if (o.Deserialize<SortRule>() is { } r && r.ViewId != Guid.Empty && HasCondition(r))
                    list.Add(r.Id == Guid.Empty ? r with { Id = Guid.NewGuid() } : r);
            }
            catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException) { }
        }
        return list;
    }
}
