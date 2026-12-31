using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FocusApp;

public enum ClosedState { Ready, Opening, Missing, NoOutlook }

/// Build plan 5: a workbook, document or email that was a tab at quit, back after a restart without being
/// opened (greyed, name and icon). Opening it (a click, or Open in its pane) asks Excel, Word or Outlook to
/// open it again, and the new window takes this tab's place. Nothing opens at start.
/// Changed 2026-11-26 (owner report): other app windows come back too (IsApp). One still open (Quit gives
/// windows back, so they usually are) is re-attached at start; otherwise the tab waits here, greyed, for a
/// matching window to show, or for Start (ViewManager.Restore.cs).
public sealed class ClosedTab : TabBase
{
    /// "EXCEL" or "WINWORD" for a file; "OUTLOOK" for an email; the process name for an app window.
    public string App { get; }
    /// An app window's saved entry (kind "app"): exe, class, last title and the still-open hint. Null for
    /// files and emails.
    public SavedTab? Window { get; }
    public bool IsApp => Window != null;
    public string? Path { get; }
    public string? EntryId { get; }
    public string? StoreId { get; }
    ClosedState _state;
    public ClosedState State { get => _state; set { if (_state == value) return; _state = value; OnChanged(); } }
    /// A closed email moved views while Outlook wasn't connected: the view (key) whose category it still
    /// has, taken off when it is opened. Saved.
    public string? UntagViewId { get; set; }
    /// A file's window was popped out (Decision 19, PopOutRule.ToSaved): it pops out again when it reopens. Saved.
    public int[]? Pop { get; set; }
    /// Closed by Park (Decision 17): Resume reopens it. Saved, so a restart while parked keeps it.
    public bool Parked { get; set; }
    /// Park gave its window back to the desktop to answer a question (Save changes?): reopening takes that
    /// window first while it is still open. Start: its process's start time, so a reused pid isn't taken
    /// for it. In memory.
    public (IntPtr Hwnd, uint Pid, long Start)? GivenBack { get; set; }
    /// The given-back window, while it is still open in the same process (ParkRule.SameGivenBack) and no
    /// tab holds it. The start time is read with limited query rights (Native.GetProcessStartTime), as when
    /// the window was first held; Toolhelp32 has no start times.
    public IntPtr? LiveGivenBack(Func<IntPtr, bool> held) =>
        GivenBack is var (h, pid, start) && Native.IsWindow(h) && Native.GetPid(h) is var now
        && ParkRule.SameGivenBack(pid, start, now, Native.GetProcessStartTime(now)) && !held(h) ? h : null;

    public override bool IsEmail => EntryId != null;
    public override bool IsClosed => true;
    public override TabGroup Group => IsApp ? TabNative.GroupFor(App) : TabGroup.Files;
    public override string FallbackGlyph => IsApp ? "\uE737" : IsEmail ? "\uE715" : "\uE8A5"; // app (Multitask) / mail / document
    public override string RemoveTip => CloseNames.RemoveFromView;
    /// "Excel", "Word" or "Outlook", for the pane's text and button; an app's own name (its exe's
    /// description, else its process name).
    public string AppName => IsApp ? _appName ??= NameOfApp() : IsEmail ? "Outlook" : OfficeDocs.IsWord(App) ? "Word" : "Excel";
    string? _appName;

    ClosedTab(string app, string title, string? path, string? entryId, string? storeId, SavedTab? window = null)
    {
        (App, Path, EntryId, StoreId, Window) = (app, path, entryId, storeId, window);
        Title = title;
        Icon = path != null ? FileIcon(path) : KnownExe is { } exe ? TabNative.ExeIcon(exe) : null;
    }

    public static ClosedTab File(string app, string path, int[]? pop = null) => new(app, OfficeDocs.NameOf(path), path, null, null) { Pop = pop };
    public static ClosedTab AppWindow(SavedTab w) =>
        new(w.App!, string.IsNullOrEmpty(w.Title) ? w.App! : w.Title, null, null, null, w);

    /// The saved exe if it is one Focus may run (SafeExe), for the icon and Start. Checked once.
    string? KnownExe
    {
        get
        {
            if (Window is not { } w) return null;
            _exe ??= SafeExe(w.Exe) ?? "";
            return _exe.Length > 0 ? _exe : null;
        }
    }
    string? _exe;

    /// The exe that Start runs. Null (no Start button): not a safe exe; a Store app (its frame window, whose
    /// exe can't be started directly); or Focus runs as administrator, which would start the app elevated.
    public string? StartPath => Window?.Class == "ApplicationFrameWindow" || Native.SelfElevated ? null : KnownExe;

    /// A .exe with no quote in it, not on a share, that exists under Program Files, Program Files (x86) or
    /// LocalAppData\Programs, or directly in the Windows folder, System32 or SysWOW64 (not their subfolders).
    static string? SafeExe(string? exe)
    {
        if (string.IsNullOrEmpty(exe) || exe.Contains('"') || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || !System.IO.Path.IsPathFullyQualified(exe) || exe.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        string full;
        try { full = System.IO.Path.GetFullPath(exe); } catch (Exception) { return null; }
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            local.Length > 0 ? System.IO.Path.Combine(local, "Programs") : "",
        ];
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string[] folders = win.Length > 0 ? [win, System.IO.Path.Combine(win, "System32"), System.IO.Path.Combine(win, "SysWOW64")] : [];
        var dir = System.IO.Path.GetDirectoryName(full)?.TrimEnd('\\') ?? "";
        if (!roots.Any(r => r.Length > 0 && full.StartsWith(r.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            && !folders.Any(f => string.Equals(dir, f.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))) return null;
        return System.IO.File.Exists(full) ? full : null;
    }

    string NameOfApp()
    {
        try
        {
            if (KnownExe is { } exe && System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).FileDescription is { Length: > 0 } d)
                return d.Trim();
        }
        catch (Exception) { }
        return App.Length > 0 ? char.ToUpperInvariant(App[0]) + App[1..] : "the app";
    }
    public static ClosedTab Email(string title, string entryId, string storeId, string? untag = null) =>
        new("OUTLOOK", title.Length > 0 ? title : "(no subject)", null, entryId, storeId) { UntagViewId = untag };

    // The file type's icon from its extension only (SHGFI_USEFILEATTRIBUTES): no disk access, so a missing
    // file or an offline share never stalls the start.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEINFO
    {
        public IntPtr hIcon; public int iIcon; public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SHGetFileInfo(string path, uint attrs, ref SHFILEINFO info, uint size, uint flags);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    const uint SHGFI_ICON = 0x100, SHGFI_USEFILEATTRIBUTES = 0x10, FILE_ATTRIBUTE_NORMAL = 0x80;

    static ImageSource? FileIcon(string path)
    {
        var ext = System.IO.Path.GetExtension(OfficeDocs.NameOf(path));
        if (ext.Length == 0) return null;
        var info = new SHFILEINFO();
        if (SHGetFileInfo("x" + ext, FILE_ATTRIBUTE_NORMAL, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(),
                SHGFI_ICON | SHGFI_USEFILEATTRIBUTES) == IntPtr.Zero || info.hIcon == IntPtr.Zero) return null;
        try
        {
            var src = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch (Exception) { return null; }
        finally { DestroyIcon(info.hIcon); }
    }
}

/// One saved tab, in order. Kind is "web", "file", "email" or "app"; the other fields are what that kind
/// needs. Saved next to the old Urls list, which older builds still read (they skip kinds they don't know).
/// An app window ("app", 2026-11-26): App is its process name, Exe its full path, Class its window class,
/// Title its last title; Hwnd, Pid and Start (process start time) say whether the very same window is
/// still open.
public sealed record SavedTab(string Kind, string? Title = null, string? Url = null, string? App = null,
    string? Path = null, string? EntryId = null, string? StoreId = null, string? Untag = null,
    string? Exe = null, string? Class = null, long? Hwnd = null, uint? Pid = null, long? Start = null,
    [property: JsonConverter(typeof(Store.Lenient<string?>))] string? Area = null,
    [property: JsonConverter(typeof(Store.Lenient<bool?>))] bool? Parked = null,
    [property: JsonConverter(typeof(PopOutRule.SavedJson))] int[]? Pop = null,
    [property: JsonConverter(typeof(SplitSave.IdJson)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? Pane = null,
    [property: JsonConverter(typeof(Store.Lenient<bool?>)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? GlobalPin = null)
{
    /// With the tab's area ("Top", "Left", "Bottom"; 2026-11-27). Older files have none: the tab goes where
    /// new tabs go, which an older settings file set from its tab layout (Settings.Parse).
    /// With its pane too (fractal), for the in-memory Undo records; a save writes the pane only for a split view
    /// (Store.ToSaved), so a one-pane view's file is unchanged.
    public static SavedTab? From(TabBase t) =>
        ForTab(t) is { } s ? s with { Area = t.Area.ToString(), Pane = t.PaneId == Guid.Empty ? null : t.PaneId, GlobalPin = GlobalPinRules.SaveFlag(t.GlobalPin) } : null;

    public TabBase? ToTab()
    {
        var tab = Make();
        if (tab is ClosedTab { IsApp: false } c) c.Parked = ParkRule.LoadFlag(Parked);
        if (tab != null && Enum.TryParse<TabArea>(Area, ignoreCase: true, out var a) && Enum.IsDefined(a) && !int.TryParse(Area, out _)) tab.Area = a;
        if (tab != null && Pane is { } p) tab.PaneId = p; // a pane the view no longer has means its first (ShownRules.PaneOf)
        if (tab != null && GlobalPinRules.LoadFlag(GlobalPin)) tab.GlobalPin = true;
        return tab;
    }

    /// What can come back after a restart: web pages, saved workbooks and documents, emails Outlook knows,
    /// and other app windows (re-attached or matched at start). Unsent emails are dropped, as before.
    static SavedTab? ForTab(TabBase t) => t switch
    {
        WebTab w => new("web", Url: w.View?.Source?.ToString() ?? w.Url),
        WindowTab { IsEmail: true, ParkClosing: true, ParkMail: { } c } => ForTab(c),
        WindowTab { IsEmail: true, MailEntryId: { } id, MailStoreId: { } store } m => new("email", m.Title, EntryId: id, StoreId: store,
            Parked: ParkRule.SaveFlag(m.ParkClosing)),
        WindowTab { IsEmail: false, FilePath: { } path } f when OfficeDocs.Handles(f.Process) && OfficeDocs.CanOpen(path, f.Process)
            => new("file", App: f.Process, Path: path, Parked: ParkRule.SaveFlag(f.ParkClosing), Pop: PopOf(f)),
        // Never Excel or Word (a workbook without a usable path is dropped, as before) or Outlook.
        WindowTab { IsEmail: false } a when !OfficeDocs.Handles(a.Process) && !a.Process.Equals("OUTLOOK", StringComparison.OrdinalIgnoreCase)
            => new("app", a.Title, App: a.Process, Exe: a.ExePath, Class: a.WindowClass,
            Hwnd: a.Hwnd.ToInt64(), Pid: a.Saved.Pid, Start: a.Saved.ProcessStart,
            Pop: PopOf(a)),
        ClosedTab { IsApp: true } c => c.Window,
        ClosedTab { IsEmail: true } c => new("email", c.Title, EntryId: c.EntryId, StoreId: c.StoreId, Untag: c.UntagViewId,
            Parked: ParkRule.SaveFlag(c.Parked)),
        ClosedTab c when c.Path != null && OfficeDocs.CanOpen(c.Path, c.App) => new("file", App: c.App, Path: c.Path, Parked: ParkRule.SaveFlag(c.Parked), Pop: c.Pop),
        _ => null,
    };

    /// Decision 19: popped out, and where (read now if it shows).
    public static int[]? PopOf(WindowTab w) =>
        PopOutRule.ToSaved(w.PoppedOut, w.RememberPop() is { } r ? (r.X, r.Y, r.Width, r.Height) : null);

    TabBase? Make() => Kind switch
    {
        // Only an http(s) page (or a blank new tab) comes back: never javascript:, file: or a custom protocol.
        "web" when SafeLinks.IsRestorableWebUrl(Url) => new WebTab(Url!),
        "file" when !string.IsNullOrEmpty(Path) => ClosedTab.File(App ?? "EXCEL", Path, Pop),
        "email" when !string.IsNullOrEmpty(EntryId) && !string.IsNullOrEmpty(StoreId) => ClosedTab.Email(Title ?? "", EntryId, StoreId, Untag),
        "app" when !string.IsNullOrEmpty(App) && !string.IsNullOrEmpty(Class) => ClosedTab.AppWindow(this),
        _ => null,
    };
}

/// Reads a saved Tabs list one entry at a time: a malformed entry is skipped instead of losing every file and
/// email tab (which the next save would then write). Not an array at all: null, so Urls is used.
public sealed class SavedTabsConverter : JsonConverter<List<SavedTab>?>
{
    public override List<SavedTab>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader); // consumes the whole value either way
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
        var list = new List<SavedTab>();
        var count = 0;
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            count++;
            try { if (e.ValueKind == JsonValueKind.Object && e.Deserialize<SavedTab>() is { Kind: not null } t) list.Add(t); }
            catch (JsonException) { }
        }
        return count > 0 && list.Count == 0 ? null : list; // nothing readable: fall back to Urls, keeping the pages
    }

    public override void Write(Utf8JsonWriter writer, List<SavedTab>? value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value);
}
