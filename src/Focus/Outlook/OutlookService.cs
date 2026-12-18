using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Threading;

namespace FocusApp.Outlook;

public sealed record OutlookMail(string EntryId, string StoreId, string Subject, string Sender,
    DateTime Received, bool Unread, string ConversationId);

public enum InspectorKind { Opened, Reply, ReplyAll, Forward, NewFromInspector, New }

/// A new Outlook inspector window. For Reply/ReplyAll/Forward/NewFromInspector, Source* describe the
/// email whose inspector started it, so the caller can keep the new window in that email's view.
/// For Opened (an existing email), Source* describe that email itself and SourceHwnd is zero.
public sealed record InspectorOpened(IntPtr Hwnd, InspectorKind Kind, string Subject,
    IntPtr SourceHwnd, string? SourceEntryId, string? SourceStoreId, string? SourceViewId);

public sealed record TaggedReply(string ViewId, OutlookMail Mail);

/// A drop of Outlook's selection: Tagged of Selected (at most MaxDrop are tagged). Mismatch: the
/// selection isn't what was dragged, so nothing was tagged. Off: category writes were off (or went off
/// partway), so it stopped after Tagged.
public sealed record DropResult(int Tagged, int Elsewhere, int Selected, bool Mismatch, bool Off = false);

/// Reply, Reply all or Forward was clicked in the email window SourceHwnd; its window comes soon.
public sealed record ResponseStarting(IntPtr SourceHwnd, string? SourceEntryId);

/// The item shown in an inspector window. EntryId/StoreId are null for an unsent compose window.
public sealed record InspectorItem(string? EntryId, string? StoreId);

/// Classic Outlook over late-bound COM. All COM calls run on one STA thread with its own dispatcher;
/// public methods are async and events are posted to the SynchronizationContext given at construction.
/// Attaches only to a running Outlook and reattaches when it comes back after quitting.
public sealed class OutlookService : IDisposable
{
    public const string Prefix = "Focus: ";
    const int OlMail = 43, OlFolderInbox = 6, OlFolderSent = 5, MaxResults = 200;
    public const int MaxDrop = 500;
    const int DropChunk = 25;
    // The connection poll's interval is OutlookPollRule's (slow, fast for a while after an Outlook event).
    static readonly TimeSpan ResponseWindow = TimeSpan.FromSeconds(10),
        ShownPoll = TimeSpan.FromMilliseconds(500), NeverShown = TimeSpan.FromSeconds(30),
        SweepDelay = TimeSpan.FromSeconds(2);

    readonly SynchronizationContext _ui;
    readonly Dispatcher _com;
    readonly Thread _thread;
    DispatcherTimer? _timer, _shownTimer;
    // COM thread only. Until when (Environment.TickCount64) the poll runs fast; whether the last attach was
    // refused (elevated Outlook), and by which process, whose new windows mustn't bring the fast poll back.
    long _hurryUntil;
    bool _denied;
    uint _deniedPid;
    // The Outlook process connected to (0 if not), and the starting one the poll last hurried for.
    uint _connectedPid, _hurriedPid;

    // COM thread only.
    dynamic? _app, _session, _inspectors, _explorers, _inboxItems;
    readonly List<IDisposable> _connections = [];
    readonly Dictionary<string, string> _viewCategory = [];      // viewId -> "Focus: name"
    readonly Dictionary<string, int> _viewColour = [];
    readonly Dictionary<string, string> _reserved = [];           // deleted views' categories, while Undo can bring them back
    readonly Dictionary<string, string> _retagFrom = [];          // viewId -> old category of a retag the switch stopped (this run only)
    readonly Dictionary<string, string> _conversationView = [];  // ConversationID -> viewId
    readonly HashSet<string> _taggedThisSession = [];              // conversations a Tag call set; a sweep keeps them
    readonly HashSet<string> _learned = [];                       // views whose conversations were swept
    int _sweepGen;                                                // bumped on Disconnect to cancel a sweep
    bool _sweeping;
    readonly List<Tracked> _tracked = [];                         // open inspectors, until their Close
    readonly List<object> _dropping = [];                         // a drop's explorer and selection, until it ends
    readonly List<Watched> _watched = [];                         // open main windows (inline replies), until their Close
    (InspectorKind Kind, Source Source, DateTime At)? _pendingResponse;

    /// An open inspector, until its Close (or until it is dropped for never being shown).
    /// Item/EntryId/StoreId are set for existing emails (Kind Opened) only. Inspector and Item are
    /// null once released, so releasing twice is harmless.
    sealed class Tracked(object inspector)
    {
        public object? Inspector = inspector, Item; public string Subject = ""; public string? EntryId, StoreId;
        public InspectorKind Kind; public Source? Source; public IntPtr Hwnd; public bool Raised;
        public readonly DateTime Created = DateTime.UtcNow; public readonly List<IDisposable> Connections = [];
    }

    /// An Outlook main window (explorer), watched for inline replies in its reading pane until its Close.
    sealed class Watched(object explorer)
    {
        public object? Explorer = explorer; public readonly List<IDisposable> Connections = [];
    }

    /// The email a new inspector came from, captured when the inspector is classified: the original's
    /// inspector may be closed and released before the new window shows ("close original on reply").
    sealed record Source(IntPtr Hwnd, string? EntryId, string? StoreId, string? ViewId);

    volatile bool _disposed;
    public bool IsConnected { get; private set; }
    volatile IntPtr _mainExplorer;
    /// Outlook's main window (the first explorer in Application.Explorers, the oldest open; build plan 2i),
    /// or zero when not connected or not known. Read from any thread.
    public IntPtr MainExplorer => _mainExplorer;
    /// Decision 3: replies in a tagged conversation join its view. On by default.
    public bool AutoTagReplies { get; set; } = true;
    /// "Let Focus change Outlook categories": set on the UI thread, read on the COM thread right before each
    /// category write. Starts false, so a service nobody configured (the selftest) changes no category.
    volatile bool _categoryWrites;
    public bool CategoryWrites { get => _categoryWrites; set => _categoryWrites = value; }
    /// Decision 20: the auto-sort rules (email rules act on new Inbox mail). Read on the COM thread: the
    /// settings list is replaced on change, never changed in place.
    public Func<IReadOnlyList<SortRule>> Rules { get; set; } = () => [];
    /// A rule tagged new mail: (rule id, view id). Logged by the caller with the view's name; never the mail.
    public event EventHandler<(Guid Rule, string ViewId)>? RuleTagged;
    /// Outlook refused or prompted for a sender's address: sender lookups are off until Focus restarts.
    public event EventHandler<EventArgs>? SenderBlocked;

    public event EventHandler<bool>? ConnectionChanged;
    public event EventHandler<InspectorOpened>? NewInspector;
    public event EventHandler<TaggedReply>? TaggedReplyArrived;
    /// Raised at the Reply/ReplyAll/Forward click, before Outlook may close the original (an option).
    public event EventHandler<ResponseStarting>? ResponseStarted;

    public OutlookService(SynchronizationContext ui)
    {
        _ui = ui;
        Dispatcher? d = null;
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            OutlookCom.RegisterMessageFilter();
            d = Dispatcher.CurrentDispatcher;
            // Last line of defence: nothing thrown on the COM thread may take Focus down.
            d.UnhandledException += (_, e) => { Store.Log($"[outlook] unhandled: {e.Exception}"); e.Handled = true; };
            ready.Set();
            Dispatcher.Run();
        })
        { IsBackground = true, Name = "Focus Outlook COM" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Wait();
        _com = d!;
        _com.BeginInvoke(() =>
        {
            _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(OutlookPollRule.SlowMs), DispatcherPriority.Background, (_, _) => Tick(), _com);
            _shownTimer = new DispatcherTimer(ShownPoll, DispatcherPriority.Background, (_, _) => Guard(PollShown), _com);
            _shownTimer.Stop();
            Tick();
        });
    }

    Task<T> Run<T>(Func<T> f)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _com.BeginInvoke(() =>
        {
            try { tcs.SetResult(f()); }
            catch (Exception ex)
            {
                if (OutlookCom.IsDead(ex)) SafeDisconnect();
                tcs.SetException(ex);
            }
        });
        return tcs.Task;
    }

    Task Run(Action a) => Run(() => { a(); return true; });

    void Raise<T>(EventHandler<T>? h, T arg) { if (h != null) _ui.Post(_ => h(this, arg), null); }

    dynamic Session => _session ?? throw new InvalidOperationException("Outlook is not running.");

    // ---- connection ----

    void Tick()
    {
        try
        {
            if (IsConnected)
            {
                if (Alive()) { NoteMainExplorer(); return; }
                // Gone without a Quit (crashed, killed): it may be starting again already, so look now and
                // fast for a while.
                Disconnect();
                _hurryUntil = Math.Max(_hurryUntil, Environment.TickCount64 + OutlookPollRule.AttachHurryMs);
            }
            var app = OutlookCom.TryAttach(out _denied, out var pid, out var starting, _deniedPid);
            _deniedPid = _denied ? (uint)pid : 0;
            // Running but not ready yet (Outlook started with Focus, its window maybe before our hooks):
            // fast for a while, once per process, so an Outlook that never gets ready isn't polled fast forever.
            if (OutlookPollRule.HurryWhileStarting(starting, (uint)pid, _hurriedPid))
            {
                _hurriedPid = (uint)pid;
                _hurryUntil = Math.Max(_hurryUntil, Environment.TickCount64 + OutlookPollRule.AttachHurryMs);
            }
            if (app == null) return;
            _connectedPid = (uint)pid;
            try
            {
                Connect(app);
                // Connected: the attach hurry is over; only a new explorer's window may still lag a little.
                _hurryUntil = Math.Min(_hurryUntil, Environment.TickCount64 + OutlookPollRule.ExplorerHurryMs);
            }
            catch (Exception ex)
            {
                Store.Log($"[outlook] connect failed: {ex.GetType().Name}: {ex.Message}");
                Disconnect();
            }
        }
        catch (Exception ex) { Store.Log($"[outlook] tick: {ex.GetType().Name}: {ex.Message}"); }
        finally { SetPoll(); }
    }

    void SetPoll()
    {
        var every = TimeSpan.FromMilliseconds(OutlookPollRule.IntervalMs(IsConnected, _denied, Environment.TickCount64, _hurryUntil));
        if (_timer != null && _timer.Interval != every) _timer.Interval = every; // restarts it only on a change
    }

    /// Poll fast for forMs from now (COM thread).
    void Hurry(long forMs)
    {
        _hurryUntil = Math.Max(_hurryUntil, Environment.TickCount64 + forMs);
        SetPoll();
    }

    /// Tries to attach to a running Outlook immediately on the COM thread and returns whether Outlook is
    /// connected. Safe when disposed (returns false).
    public async Task<bool> EnsureConnectedAsync()
    {
        if (_disposed || _com.HasShutdownStarted || _com.HasShutdownFinished) return false;
        try
        {
            return await _com.InvokeAsync(() =>
            {
                if (_disposed) return false;
                if (!IsConnected) Tick();
                return IsConnected;
            }).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex)
        {
            Store.Log($"[outlook] ensure connected: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// An Outlook window (class rctrl_renwnd32) was created by process pid; any thread. While not
    /// connected: try to attach now, and fast for a while, as a starting Outlook takes a moment to accept
    /// us. The Outlook that refused us (elevated) stays on the slow poll. While connected, a window of
    /// another Outlook process means ours went away without a Quit (crash, kill): check now (Tick
    /// disconnects and attaches to the new one).
    public void OutlookWindowCreated(uint pid) => _com.BeginInvoke(() =>
    {
        if (!OutlookPollRule.AttachOnWindow(IsConnected, pid, _connectedPid, _deniedPid)) return;
        if (!IsConnected)
        {
            _denied = false;
            _hurryUntil = Math.Max(_hurryUntil, Environment.TickCount64 + OutlookPollRule.AttachHurryMs);
        }
        Tick();
    });

    /// False only when Outlook is really gone; a busy or rejecting Outlook still counts as alive.
    bool Alive()
    {
        if (_app == null) return false;
        try { _ = _app.Version; return true; }
        catch (Exception ex) { return !OutlookCom.IsDead(ex); }
    }

    void Connect(object app)
    {
        _app = app;
        _session = _app.Session;
        AddConnection(app, typeof(IApplicationEvents).GUID, new ApplicationSink(() => _com.BeginInvoke(SafeDisconnect)));
        _inspectors = _app.Inspectors;
        AddConnection(_inspectors, typeof(IInspectorsEvents).GUID, new InspectorsSink(OnNewInspector));
        // Email windows open before Focus connected (tabs among them): track them too, so a Reply or New
        // from one knows where it came from (Decision 4). They're not new, so they're never raised.
        int open = _inspectors.Count;
        for (int i = 1; i <= open; i++)
        {
            int at = i;
            Guard(() =>
            {
                int before = _tracked.Count;
                OnNewInspector(_inspectors!.Item(at));
                if (_tracked.Count > before) { var t = _tracked[^1]; t.Raised = true; t.Hwnd = OutlookCom.WindowOf(t.Inspector!); }
            });
        }
        _explorers = _app.Explorers;
        AddConnection(_explorers, typeof(IExplorersEvents).GUID, new ExplorersSink(e => Guard(() =>
        {
            Watch(e);
            NoteMainExplorer();
            Hurry(OutlookPollRule.ExplorerHurryMs); // its window may come after the event
        })));
        int explorers = _explorers.Count;
        for (int i = 1; i <= explorers; i++) { int at = i; Guard(() => Watch(_explorers!.Item(at))); }
        NoteMainExplorer();
        dynamic inbox = _session.GetDefaultFolder(OlFolderInbox);
        try { _inboxItems = inbox.Items; } finally { OutlookCom.Release(inbox); }
        AddConnection(_inboxItems, typeof(IItemsEvents).GUID, new ItemsSink(OnInboxItemAdd));
        // One bad category must not stop Focus from ever connecting: guard each view on its own.
        foreach (var (viewId, cat) in _viewCategory.ToList())
            Guard(() => EnsureMaster(cat, _viewColour[viewId]));
        IsConnected = true;
        Store.Log($"[outlook] connected to Outlook {_app.Version}");
        Raise(ConnectionChanged, true);
        // After the UI's first lists (posted when it sees ConnectionChanged), so they aren't queued behind it.
        var gen = _sweepGen;
        var later = new DispatcherTimer(DispatcherPriority.Background, _com) { Interval = SweepDelay };
        later.Tick += (_, _) => { later.Stop(); if (gen == _sweepGen) StartSweep(); };
        later.Start();
    }

    void AddConnection(object source, Guid iid, object sink)
    {
        if (OutlookCom.Advise(source, iid, sink) is { } c) _connections.Add(c);
    }

    void SafeDisconnect() => Guard(Disconnect);

    void Disconnect()
    {
        bool was = IsConnected;
        IsConnected = false;
        _connectedPid = 0;
        _shownTimer?.Stop();
        foreach (var c in _connections) c.Dispose();
        _connections.Clear();
        foreach (var t in _tracked) ReleaseTracked(t);
        _tracked.Clear();
        foreach (var w in _watched) ReleaseWatched(w);
        _watched.Clear();
        _mainExplorer = IntPtr.Zero;
        foreach (var o in _dropping) OutlookCom.Release(o);
        _dropping.Clear();
        _pendingResponse = null;
        _sweepGen++; _sweeping = false; _learned.Clear();
        OutlookCom.FinalRelease(_inboxItems);
        OutlookCom.FinalRelease(_inspectors);
        OutlookCom.FinalRelease(_explorers);
        OutlookCom.FinalRelease(_session);
        OutlookCom.FinalRelease(_app);
        _inboxItems = _inspectors = _explorers = _session = _app = null;
        if (was) { Store.Log("[outlook] disconnected"); Raise(ConnectionChanged, false); }
    }

    // ---- categories ----

    /// Creates the master category "Focus: name" for a view if missing, and returns the category the view
    /// uses. `accepted` is the category Outlook last accepted for it (saved by the caller): a rename that
    /// never reached Outlook is then applied by the next RenameCategoryAsync instead of being lost.
    public Task<string> EnsureCategoryAsync(string viewId, string name, Color colour, string? accepted = null) => Run(() =>
    {
        var cat = accepted is { } a && a.StartsWith(Prefix, StringComparison.Ordinal) && !TakenByOther(a, viewId)
            ? a : UniqueCategory(name, viewId);
        _viewCategory[viewId] = cat;
        _reserved.Remove(viewId); // back from Undo
        _viewColour[viewId] = OutlookCom.NearestCategoryColor(colour);
        if (_session != null) { EnsureMaster(cat, _viewColour[viewId]); StartSweep(); } // a view new since Connect
        return cat;
    });

    bool TakenByOther(string cat, string viewId) =>
        _viewCategory.Concat(_reserved).Concat(_retagFrom).Any(kv => kv.Key != viewId && string.Equals(kv.Value, cat, StringComparison.OrdinalIgnoreCase));

    /// "Focus: name", or with the view id's hash when another view has that name: two views never share a
    /// category (their emails would merge).
    string UniqueCategory(string name, string viewId)
    {
        var cat = OutlookCom.CategoryName(name, viewId);
        return TakenByOther(cat, viewId) ? OutlookCom.Suffixed(cat, viewId) : cat;
    }

    void EnsureMaster(string cat, int colour)
    {
        if (!_categoryWrites) return; // off: Outlook's master list isn't touched
        dynamic cats = Session.Categories;
        dynamic? found = null;
        try
        {
            found = FindMaster(cats, cat);
            if (found == null) found = cats.Add(cat, colour);
            else if ((int)found.Color != colour) found.Color = colour;
        }
        finally { OutlookCom.Release(found); OutlookCom.Release(cats); }
    }

    static dynamic? FindMaster(dynamic cats, string name)
    {
        int n = cats.Count;
        for (int i = 1; i <= n; i++)
        {
            dynamic c = cats.Item(i);
            bool match = false;
            try { match = string.Equals((string)c.Name, name, StringComparison.OrdinalIgnoreCase); }
            finally { if (!match) OutlookCom.Release(c); }
            if (match) return c;
        }
        return null;
    }

    /// Renames the view's category in the master list and on every tagged item in Inbox and Sent Items.
    /// Returns the category the view now uses.
    public Task<string> RenameCategoryAsync(string viewId, string newName, Color colour) => Run(() =>
    {
        // Off: no Outlook read or write and the maps keep the old category, so the view still lists its emails;
        // the rename is applied when writes come back on, like one made while Outlook was closed.
        if (!_categoryWrites) return CategoryOf(viewId);
        // A retag the switch stopped earlier in this run is finished first, so no email stays under the old name.
        // Not connected: it stays owed until the reconnect's rename.
        if (_session is not null && _retagFrom.TryGetValue(viewId, out var from))
        {
            if (CategoryWriteRule.PendingRetag(from, CategoryOf(viewId)) != null && !Retag(viewId, from, CategoryOf(viewId)))
                return CategoryOf(viewId); // off again: still owed
            _retagFrom.Remove(viewId);
        }
        // The maps change only after Outlook accepted the rename, so a failed rename can be retried.
        var old = CategoryOf(viewId);
        var cat = UniqueCategory(newName, viewId);
        int ol = OutlookCom.NearestCategoryColor(colour);
        // Never move onto a category Outlook already has (a deleted view's emails, or the user's own): that
        // would merge its emails into this view. The suffixed name is derived from this view's id, so it's its own.
        if (!string.Equals(cat, old, StringComparison.OrdinalIgnoreCase) && _session != null
            && cat == OutlookCom.CategoryName(newName, viewId))
        {
            dynamic all = Session.Categories;
            dynamic? taken = null;
            try
            {
                taken = FindMaster(all, cat);
                if (taken != null) cat = OutlookCom.Suffixed(cat, viewId);
            }
            finally { OutlookCom.Release(taken); OutlookCom.Release(all); }
        }
        if (cat == old) { if (_session != null) EnsureMaster(cat, ol); } // colour only: no retag; Connect applies it later
        else
        {
            // Off since the top: the master list isn't renamed and the maps stay, so the next on-step reruns it.
            if (!_categoryWrites) throw new CategoryWritesOff();
            dynamic cats = Session.Categories;
            dynamic? master = null, existing = null;
            try
            {
                master = FindMaster(cats, old);
                existing = string.Equals(cat, old, StringComparison.OrdinalIgnoreCase) ? null : FindMaster(cats, cat);
                if (master != null && existing == null) { master!.Name = cat; master.Color = ol; }
                else EnsureMaster(cat, ol);
            }
            finally { OutlookCom.Release(master); OutlookCom.Release(existing); OutlookCom.Release(cats); }
            Retag(viewId, old, cat); // the master is renamed, so the view moves to `cat` even if this stops
        }
        _viewCategory[viewId] = cat;
        _viewColour[viewId] = ol;
        return cat;
    });

    /// Moves the emails tagged `from` in Inbox and Sent Items to `to`. Keeps going past an item that fails
    /// (deleted meanwhile, read-only store), so one bad item doesn't leave the view half-moved. Stops before the
    /// next item once the switch is off and records the retag as owed (keeping an older entry), so the next
    /// RenameCategoryAsync of this run finishes it. False when stopped.
    bool Retag(string viewId, string from, string to)
    {
        int failed = 0;
        bool done = CategoryWriteRule.RetagWhileOn(Query(from, int.MaxValue), () => _categoryWrites, m =>
        {
            try { WithItem(m.EntryId, m.StoreId, item => SetCategory(item, from, false, to)); }
            catch (Exception ex) when (!OutlookCom.IsDead(ex))
            {
                failed++;
                Store.Log($"[outlook] rename: item {m.EntryId}: {ex.GetType().Name}: {ex.Message}");
            }
        });
        if (failed > 0) Store.Log($"[outlook] rename \"{from}\" -> \"{to}\": {failed} item(s) not retagged");
        if (done) return true;
        _retagFrom.TryAdd(viewId, from);
        Store.Log($"[outlook] rename \"{from}\" -> \"{to}\" stopped: category writes off");
        return false;
    }

    string CategoryOf(string viewId) => _viewCategory.TryGetValue(viewId, out var c) ? c
        : throw new InvalidOperationException($"Call EnsureCategoryAsync for view {viewId} first.");

    /// Adds/removes `cat` (optionally replacing it with `replacement`). Saves only sent/received items;
    /// a compose window keeps the change in memory and it goes out with the message. `saveUnsent`: a
    /// draft that isn't open (dragged from the Drafts folder) is saved too, or the change would be lost.
    /// Off (checked here, on the COM thread): nothing is read, written or saved.
    void SetCategory(dynamic item, string cat, bool add, string? replacement = null, bool saveUnsent = false) =>
        CategoryWriter.Apply(_categoryWrites, new ComItem(item), cat, add, replacement, saveUnsent);

    /// The COM item behind CategoryWriter: the same reads, write and save main's SetCategory made, in its order.
    sealed class ComItem(dynamic item) : ICategoryItem
    {
        public string? Categories { get => (string)item.Categories; set => item.Categories = value; }
        public bool SavesOnChange => (int)item.Class != OlMail || (bool)item.Sent;
        public void Save() => item.Save();
    }

    // ---- tag / untag ----

    public Task TagAsync(string viewId, string entryId, string storeId) => Run(() =>
    {
        if (!_categoryWrites) throw new CategoryWritesOff();
        // Off mid-call: no Remember, so a later reply isn't tagged because of this call.
        WithItem(entryId, storeId, item => { SetCategory(item, CategoryOf(viewId), true); if (_categoryWrites) Remember(item, viewId); });
    });

    public Task UntagAsync(string viewId, string entryId, string storeId) => Run(() =>
    {
        if (!_categoryWrites) throw new CategoryWritesOff();
        WithItem(entryId, storeId, item => SetCategory(item, CategoryOf(viewId), false));
    });

    /// The ids of the item in inspector window `hwnd`, read only: what TagInspectorAsync returns, with no
    /// category change. Null when no inspector has that window.
    public Task<InspectorItem?> InspectorIdsAsync(IntPtr hwnd) => Run(() =>
    {
        dynamic? insp = FindInspector(hwnd);
        if (insp == null) return (InspectorItem?)null;
        dynamic? item = null;
        try
        {
            item = insp.CurrentItem;
            return (InspectorItem?)ReadIds(item);
        }
        finally { OutlookCom.Release(item); OutlookCom.Release(insp); }
    });

    /// (EntryID, its store's id), or (null, null) for an unsent compose window. Reads only.
    static InspectorItem ReadIds(dynamic item)
    {
        bool compose = TryGet(() => (int)item.Class) == OlMail && !(TryGet(() => (bool?)(bool)item.Sent) ?? true);
        if (compose) return new InspectorItem(null, null);
        dynamic parent = item.Parent;
        try { return new InspectorItem((string)item.EntryID, (string)parent.StoreID); }
        finally { OutlookCom.Release(parent); }
    }

    /// Tags the items selected in Outlook's active main window: the emails being dragged from its list
    /// onto a view (the drag data carries no ids). `expected`: how many emails the drag carries (0 when
    /// it doesn't say); a selection of another size isn't what was dragged, so nothing is tagged.
    /// Runs DropChunk items per COM-thread turn so other work (and a quit) isn't held up, and at most
    /// MaxDrop items. Elsewhere: tagged items outside Inbox and Sent Items, which the panel doesn't list.
    public Task<DropResult> TagSelectionAsync(string viewId, int expected)
    {
        var tcs = new TaskCompletionSource<DropResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _com.BeginInvoke(() =>
        {
            dynamic? explorer = null, sel = null;
            void Finish(DropResult? r, Exception? ex)
            {
                // Disconnect may have released them already (a quit mid-drop: Step never runs again).
                foreach (object? o in new[] { (object?)sel, explorer })
                    if (o != null && _dropping.Remove(o)) OutlookCom.Release(o);
                sel = explorer = null;
                if (ex != null) tcs.TrySetException(ex); else tcs.TrySetResult(r!);
            }
            void Fail(Exception ex)
            {
                if (OutlookCom.IsDead(ex)) SafeDisconnect();
                Finish(null, ex);
            }
            try
            {
                var cat = CategoryOf(viewId);
                if (!_categoryWrites) { Finish(new DropResult(0, 0, 0, false, Off: true), null); return; }
                explorer = (_app ?? throw new InvalidOperationException("Outlook is not running.")).ActiveExplorer();
                if (explorer != null) _dropping.Add((object)explorer);
                if (explorer == null) { Finish(new DropResult(0, 0, 0, false), null); return; }
                sel = explorer.Selection;
                _dropping.Add((object)sel);
                int n = sel.Count;
                if (expected > 0 && n != expected) { Finish(new DropResult(0, 0, n, true), null); return; }
                string? inbox = FolderId(OlFolderInbox), sent = FolderId(OlFolderSent);
                int total = Math.Min(n, MaxDrop), next = 1, tagged = 0, elsewhere = 0, gen = _sweepGen;
                void Step()
                {
                    try
                    {
                        if (gen != _sweepGen || !IsConnected) { Finish(null, new InvalidOperationException("Outlook went away.")); return; }
                        for (int k = 0; k < DropChunk && next <= total; k++, next++)
                        {
                            // Switched off mid-drag: stop before this item.
                            if (!_categoryWrites) { Finish(new DropResult(tagged, elsewhere, n, false, Off: true), null); return; }
                            dynamic it = sel!.Item(next);
                            try
                            {
                                SetCategory(it, cat, true, saveUnsent: true);
                                // Off during this item: not remembered or counted (the toast counts low, never high).
                                if (!_categoryWrites) { Finish(new DropResult(tagged, elsewhere, n, false, Off: true), null); return; }
                                Remember(it, viewId);
                                tagged++;
                                dynamic parent = it.Parent;
                                try { var f = TryGet(() => (string)parent.EntryID); if (f != inbox && f != sent) elsewhere++; }
                                finally { OutlookCom.Release(parent); }
                            }
                            catch (Exception ex) when (!OutlookCom.IsDead(ex))
                            {
                                Store.Log($"[outlook] tag selection: item {next}: {ex.GetType().Name}: {ex.Message}");
                            }
                            finally { OutlookCom.Release(it); } // not Final: an open inspector may share this RCW
                        }
                        if (next > total) Finish(new DropResult(tagged, elsewhere, n, false), null);
                        else _com.BeginInvoke(DispatcherPriority.Background, Step); // queued work and Dispose go first
                    }
                    catch (Exception ex) { Fail(ex); }
                }
                Step();
            }
            catch (Exception ex) { Fail(ex); }
        });
        return tcs.Task;
    }

    string? FolderId(int folder)
    {
        dynamic f = Session.GetDefaultFolder(folder);
        try { return TryGet(() => (string)f.EntryID); } finally { OutlookCom.Release(f); }
    }

    /// Tags the item shown in the inspector window `hwnd` (an open email or a compose window).
    /// `untagViewId`: the view it moved from, whose category comes off (in memory for a compose window,
    /// like the add). Null when no inspector has that window. Off (even if switched off after the caller
    /// chose this call): no category change, and the same ids are still returned, so the tab never loses them.
    public Task<InspectorItem?> TagInspectorAsync(string viewId, IntPtr hwnd, string? untagViewId = null) => Run(() =>
    {
        dynamic? insp = FindInspector(hwnd);
        if (insp == null) return (InspectorItem?)null;
        dynamic? item = null;
        try
        {
            item = insp.CurrentItem;
            if (_categoryWrites)
            {
                string? from = untagViewId != null && _viewCategory.TryGetValue(untagViewId, out var f) ? f : null;
                // Tag, then untag: cut off between them, the email is in both views, not neither.
                foreach (var (c, add) in CategoryWriteRule.MoveSteps(from, CategoryOf(viewId))) SetCategory(item, c, add);
                if (_categoryWrites) Remember(item, viewId); // off mid-call: not remembered
            }
            return (InspectorItem?)ReadIds(item);
        }
        finally { OutlookCom.Release(item); OutlookCom.Release(insp); }
    });

    /// Park (Decision 17): the item in inspector window `hwnd` has no unsaved changes and was sent or received
    /// (an unsent email, meeting or task request, or an item with no Sent at all, is kept). Null when no
    /// inspector has that window, or its item can't be shown to be `expected` (MailIdRule).
    public Task<bool?> InspectorSavedAsync(IntPtr hwnd, MailIds expected) => Run(() =>
    {
        dynamic? insp = FindInspector(hwnd);
        if (insp == null) return (bool?)null;
        dynamic? item = null;
        try
        {
            item = insp.CurrentItem;
            return item == null ? null : MailIdRule.Saved(expected, new OpenItem((object)item), OutlookCom.IsDead);
        }
        finally { OutlookCom.Release(item); OutlookCom.Release(insp); }
    });

    /// Reads one item, which its caller releases.
    sealed class OpenItem(dynamic item) : IMailItem
    {
        public string? EntryId => (string?)item.EntryID;
        public string? StoreId
        {
            get
            {
                dynamic? parent = item.Parent;
                try { return (string?)parent?.StoreID; } finally { OutlookCom.Release(parent); }
            }
        }
        public bool? Sent => TryGet(() => (bool?)(bool)item.Sent);
        public bool Saved => (bool)item.Saved;
    }

    /// The view was deleted: stop listing, sweeping and auto-tagging for it. Its emails keep the
    /// category, so an Undo (same view id) brings them back.
    /// Its category stays reserved (no other view takes it) until ReleaseViewAsync.
    public Task ForgetViewAsync(string viewId) => Run(() =>
    {
        if (_viewCategory.TryGetValue(viewId, out var cat)) _reserved[viewId] = cat;
        _viewCategory.Remove(viewId);
        _viewColour.Remove(viewId); // an owed retag stays (its old name reserved) until ReleaseViewAsync
        _learned.Remove(viewId);
        foreach (var conv in _conversationView.Where(kv => kv.Value == viewId).Select(kv => kv.Key).ToList())
        {
            _conversationView.Remove(conv);
            _taggedThisSession.Remove(conv);
        }
    });

    /// The deleted view's Undo has expired: its category is free for other views again.
    public Task ReleaseViewAsync(string viewId) => Run(() => { _reserved.Remove(viewId); _retagFrom.Remove(viewId); });

    dynamic? FindInspector(IntPtr hwnd)
    {
        dynamic insps = _inspectors ?? throw new InvalidOperationException("Outlook is not running.");
        int n = insps.Count;
        for (int i = 1; i <= n; i++)
        {
            dynamic insp = insps.Item(i);
            bool found = false;
            try { if (found = OutlookCom.WindowOf((object)insp) == hwnd) return insp; }
            finally { if (!found) OutlookCom.Release(insp); }
        }
        return null;
    }

    void WithItem(string entryId, string? storeId, Action<dynamic> act)
    {
        dynamic item = string.IsNullOrEmpty(storeId)
            ? Session.GetItemFromID(entryId)
            : Session.GetItemFromID(entryId, storeId);
        try { act(item); } finally { OutlookCom.Release(item); }
    }

    void Remember(dynamic item, string viewId)
    {
        var conv = TryGet(() => (string)item.ConversationID);
        if (string.IsNullOrEmpty(conv)) return;
        _conversationView[conv] = viewId;
        _taggedThisSession.Add(conv);
    }

    // ---- query ----

    /// Items with the view's category in the default Inbox and Sent Items, newest first, capped.
    public Task<IReadOnlyList<OutlookMail>> ListAsync(string viewId, int max = MaxResults) => Run(() =>
    {
        var list = Query(CategoryOf(viewId), max);
        Learn(list, viewId);
        return (IReadOnlyList<OutlookMail>)list;
    });

    /// Lets reply auto-tagging cover each view's conversations from before this session. Runs after
    /// ConnectionChanged at idle priority, one view per dispatcher turn, so requests go first; each view
    /// is swept once per connection, and Disconnect cancels it.
    void StartSweep()
    {
        if (_sweeping || !IsConnected) return;
        _sweeping = true;
        int gen = _sweepGen;
        void Step()
        {
            if (gen != _sweepGen || !IsConnected) return;
            var next = _viewCategory.Keys.FirstOrDefault(v => !_learned.Contains(v));
            if (next == null) { _sweeping = false; return; }
            _learned.Add(next);
            try { Learn(Query(CategoryOf(next), MaxResults), next); }
            catch (Exception ex)
            {
                if (OutlookCom.IsDead(ex)) { SafeDisconnect(); return; } // Disconnect cancels the sweep
                Store.Log($"[outlook] sweep: {ex.GetType().Name}: {ex.Message}");
            }
            _com.BeginInvoke(DispatcherPriority.ApplicationIdle, Step);
        }
        _com.BeginInvoke(DispatcherPriority.ApplicationIdle, Step);
    }

    void Learn(List<OutlookMail> list, string viewId)
    {
        // A conversation tagged this session keeps that view: an older tag in another view must not win.
        foreach (var m in list)
            if (m.ConversationId != "" && !_taggedThisSession.Contains(m.ConversationId)) _conversationView[m.ConversationId] = viewId;
    }

    List<OutlookMail> Query(string cat, int max)
    {
        // LIKE plus an exact check: equality on the multi-valued Keywords property isn't reliable for
        // items with several categories, and LIKE alone would also match "Focus: X2" for "Focus: X".
        var filter = "@SQL=\"urn:schemas-microsoft-com:office:office#Keywords\" LIKE '%" + cat.Replace("'", "''") + "%'";
        var all = new List<OutlookMail>();
        foreach (var folderId in new[] { OlFolderInbox, OlFolderSent })
        {
            dynamic? folder = null, items = null, found = null;
            try
            {
                folder = Session.GetDefaultFolder(folderId);
                items = folder.Items;
                found = items.Restrict(filter);
                string storeId = folder.StoreID;
                found.Sort("[ReceivedTime]", true);
                int n = found.Count, kept = 0;
                for (int i = 1; i <= n && kept < max; i++)
                {
                    dynamic it = found.Item(i);
                    try
                    {
                        if (!OutlookCom.SplitCategories(TryGet(() => (string)it.Categories))
                            .Contains(cat, StringComparer.OrdinalIgnoreCase)) continue;
                        all.Add(Describe(it, storeId));
                        kept++;
                    }
                    finally { OutlookCom.Release(it); } // not Final: an open inspector may share this RCW
                }
            }
            finally { OutlookCom.Release(found); OutlookCom.Release(items); OutlookCom.Release(folder); }
        }
        return all.OrderByDescending(m => m.Received).Take(max).ToList();
    }

    // SenderName is read instead of the address entry's SMTP address, which can trigger the
    // object-model guard. Each read is guarded so a non-mail item (meeting, report) still lists.
    static OutlookMail Describe(dynamic it, string storeId) => new(
        (string)it.EntryID, storeId,
        TryGet(() => (string)it.Subject) ?? "",
        TryGet(() => (string)it.SenderName) ?? "",
        TryGet(() => (DateTime?)(DateTime)it.ReceivedTime) ?? DateTime.MinValue,
        TryGet(() => (bool?)(bool)it.UnRead) ?? false,
        TryGet(() => (string)it.ConversationID) ?? "");

    static T? TryGet<T>(Func<T> f)
    {
        try { return f(); }
        catch (Exception) { return default; }
    }

    // ---- open ----

    /// Opens the item in its own inspector and returns the window handle.
    /// When storeId is null or empty, looks up the item in the default mailbox.
    public Task<IntPtr> OpenAsync(string entryId, string? storeId = null) => Run(() =>
    {
        IntPtr hwnd = IntPtr.Zero;
        WithItem(entryId, storeId, item =>
        {
            item.Display(false);
            dynamic insp = item.GetInspector;
            hwnd = OutlookCom.WindowOf(insp);
            OutlookCom.Release(insp);
        });
        return hwnd;
    });

    // ---- events (COM thread) ----

    /// Classifies the inspector now (the pending Reply and the foreground window only mean something
    /// at this moment) but raises NewInspector once its window exists: on its first Activate, or from
    /// the 500 ms poll when Activate comes late or never (Display(false), a window opened behind others).
    void OnNewInspector(object inspector)
    {
        var t = new Tracked(inspector) { Kind = InspectorKind.Opened };
        dynamic? item = null;
        try
        {
            dynamic insp = inspector;
            item = insp.CurrentItem;
            t.Subject = TryGet(() => (string)item.Subject) ?? "";
            bool compose = TryGet(() => (int)item.Class) == OlMail && !(TryGet(() => (bool?)(bool)item.Sent) ?? true);
            if (!compose)
            {
                t.Item = (object)item;
                item = null; // owned by t from here
                dynamic it = t.Item;
                t.EntryId = (string)it.EntryID;
                dynamic parent = it.Parent;
                try { t.StoreId = (string)parent.StoreID; } finally { OutlookCom.Release(parent); }
                t.Source = new Source(IntPtr.Zero, t.EntryId, t.StoreId, ViewOf(it));
                var itemSink = new ItemSink(k => Guard(() =>
                {
                    var src = SourceOf(t);
                    _pendingResponse = (k, src, DateTime.UtcNow);
                    Raise(ResponseStarted, new ResponseStarting(src.Hwnd, src.EntryId));
                }));
                if (OutlookCom.Advise(t.Item, typeof(IItemEvents).GUID, itemSink) is { } ic) t.Connections.Add(ic);
            }
            else
            {
                var own = ViewOf(item); // already tagged: an inline reply popped out of the reading pane
                OutlookCom.Release(item);
                item = null;
                t.Kind = InspectorKind.New;
                if (_pendingResponse is { } p && DateTime.UtcNow - p.At < ResponseWindow) (t.Kind, t.Source) = (p.Kind, p.Source);
                else if (_tracked.FirstOrDefault(x => x.Item != null && x.Hwnd == OutlookCom.GetForegroundWindow()) is { } fg)
                    (t.Kind, t.Source) = (InspectorKind.NewFromInspector, SourceOf(fg));
                else if (own != null) t.Source = new Source(IntPtr.Zero, null, null, own);
                _pendingResponse = null;
            }
            var sink = new InspectorSink(
                () => { if (!t.Raised) Guard(() => RaiseOpened(t, "Activate")); },
                () => _com.BeginInvoke(() => Guard(() => { _tracked.Remove(t); ReleaseTracked(t); })));
            if (OutlookCom.Advise(inspector, typeof(IInspectorEvents).GUID, sink) is { } c) t.Connections.Add(c);
            _tracked.Add(t);
            _shownTimer?.Start();
        }
        catch (Exception ex)
        {
            Store.Log($"[outlook] NewInspector: {ex.GetType().Name}: {ex.Message}");
            OutlookCom.Release(item);
            ReleaseTracked(t); // the inspector, the item and any sink already advised
        }
    }

    /// A snapshot of an existing email's inspector, as the source of a new window.
    Source SourceOf(Tracked t)
    {
        if (t.Hwnd == IntPtr.Zero && t.Inspector != null) t.Hwnd = OutlookCom.WindowOf(t.Inspector);
        return new Source(t.Hwnd, t.EntryId, t.StoreId, t.Item == null ? null : ViewOf(t.Item));
    }

    void RaiseOpened(Tracked t, string via)
    {
        if (t.Inspector == null) return;
        t.Raised = true;
        t.Hwnd = OutlookCom.WindowOf(t.Inspector);
        Store.Log($"[outlook] NewInspector 0x{t.Hwnd:X} raised by {via}");
        var src = t.Source;
        Raise(NewInspector, new InspectorOpened(t.Hwnd, t.Kind, t.Subject,
            t.Kind == InspectorKind.Opened ? IntPtr.Zero : src?.Hwnd ?? IntPtr.Zero, src?.EntryId, src?.StoreId, src?.ViewId));
    }

    /// Raises inspectors whose window became visible without an Activate, and drops ones never shown:
    /// Outlook may never send their Close, and holding them could keep Outlook alive.
    void PollShown()
    {
        foreach (var t in _tracked.Where(x => !x.Raised).ToList())
        {
            var h = t.Inspector == null ? IntPtr.Zero : OutlookCom.WindowOf(t.Inspector);
            if (h != IntPtr.Zero && OutlookCom.IsWindowVisible(h))
                Guard(() => RaiseOpened(t, "500 ms poll"));
            else if (DateTime.UtcNow - t.Created > NeverShown)
            {
                // Known gap: an inspector first shown after this give-up is never reported. Rare, and
                // holding unshown inspectors forever could keep Outlook alive.
                Store.Log($"[outlook] inspector 0x{h:X} ({t.Kind}) never shown; released");
                _tracked.Remove(t);
                ReleaseTracked(t);
            }
        }
        if (!_tracked.Any(x => !x.Raised)) _shownTimer?.Stop();
    }

    static void Guard(Action a)
    {
        try { a(); } catch (Exception ex) { Store.Log($"[outlook] {a.Method.Name}: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// The view whose category the item carries, if any. With several, the view its conversation was
    /// last tagged into (a tab's view, when it came from one).
    string? ViewOf(dynamic item)
    {
        var cats = OutlookCom.SplitCategories(TryGet(() => (string)item.Categories));
        var conv = TryGet(() => (string)item.ConversationID);
        if (!string.IsNullOrEmpty(conv) && _conversationView.TryGetValue(conv, out var v)
            && _viewCategory.TryGetValue(v, out var c) && cats.Contains(c, StringComparer.OrdinalIgnoreCase)) return v;
        return _viewCategory.FirstOrDefault(kv => cats.Contains(kv.Value, StringComparer.OrdinalIgnoreCase)).Key;
    }

    /// New Inbox mail: a reply in a tagged conversation joins its view (Decision 3); else an email rule may give
    /// it a view (Decision 20). Either way it is listed with a "new" badge; no window opens.
    void OnInboxItemAdd(object added)
    {
        dynamic item = added;
        try
        {
            // Off: no tag, no rule (so no guarded sender read and no Outlook prompt), no "new" badge.
            if (!_categoryWrites) return;
            if (TryGet(() => (int)item.Class) != OlMail) return;
            var conv = TryGet(() => (string)item.ConversationID);
            string? viewId = null, cat = null;
            Guid? byRule = null;
            if (AutoTagReplies && !string.IsNullOrEmpty(conv) && _conversationView.TryGetValue(conv, out var replyView)
                && _viewCategory.TryGetValue(replyView, out var replyCat)) (viewId, cat) = (replyView, replyCat);
            else if (MatchRule(added) is { } rule && _viewCategory.TryGetValue(rule.ViewId.ToString(), out var ruleCat))
            {
                (viewId, cat) = (rule.ViewId.ToString(), ruleCat);
                byRule = rule.Id;
            }
            if (viewId == null || cat == null) return;
            SetCategory(item, cat, true);
            if (!_categoryWrites) return; // off mid-call: the write was skipped, so no badge, remember or event
            if (byRule is { } ruleId)
            {
                if (AutoTagReplies && _categoryWrites) Remember(item, viewId); // its replies follow it (Decision 3); not if off mid-call
                Raise(RuleTagged, (ruleId, viewId));
            }
            dynamic parent = item.Parent;
            string storeId;
            try { storeId = parent.StoreID; } finally { OutlookCom.Release(parent); }
            OutlookMail mail = Describe(item, storeId);
            Raise(TaggedReplyArrived, new TaggedReply(viewId, mail));
        }
        catch (Exception ex) { Store.Log($"[outlook] ItemAdd: {ex.GetType().Name}: {ex.Message}"); }
        finally { OutlookCom.Release(added); }
    }

    /// The email rule for new mail, or null. Mail that already has a Focus category (a view's, or a deleted
    /// view's kept for Undo) is left alone. The sender's address is read only when a rule needs it.
    SortRule? MatchRule(object mail)
    {
        dynamic item = mail;
        var rules = Rules().Where(SortRules.IsMailRule).ToList();
        if (!rules.Any(r => r.Enabled)) return null;
        var cats = OutlookCom.SplitCategories(TryGet(() => (string)item.Categories));
        if (cats.Any(c => _viewCategory.Values.Concat(_reserved.Values).Contains(c, StringComparer.OrdinalIgnoreCase))) return null;
        var live = _viewCategory.Keys.Select(k => Guid.TryParse(k, out var g) ? g : Guid.Empty).ToHashSet();
        var subject = new MailSubject(SortRules.WantsSender(rules) ? SenderAddress(mail) : null, TryGet(() => (string)item.Subject) ?? "");
        return SortRules.MatchMail(rules, subject, live);
    }

    /// A guarded read over this is taken as Outlook's "A program is trying to access e-mail address information"
    /// prompt; two in a row stop sender lookups for the session.
    const int SenderSlowMs = 1500;
    bool _senderBlocked; // COM thread
    int _slowReads;      // slow guarded reads in a row; a fast one resets it

    /// Outlook's guard denied a read (the user clicked Deny, or policy refuses without asking).
    sealed class SenderRefused : Exception;

    /// The sender's SMTP address, or null. These reads are guarded by Outlook's object model guard: with no
    /// up-to-date antivirus it shows a modal prompt per read, which would block this thread on every new mail.
    /// So they are made only while an enabled rule needs a sender, and a denied read, or two slow ones in a
    /// row, stop them until Focus restarts (SenderBlocked: one toast). Any other failure (the item moved,
    /// Exchange offline) is only logged.
    string? SenderAddress(object mail)
    {
        if (_senderBlocked) return null;
        try { return ReadSender(mail); }
        catch (SenderRefused) { PauseSenders("refused"); }
        catch (Exception ex) { Store.Log($"[outlook] sender address: {ex.GetType().Name}"); }
        return null;
    }

    void PauseSenders(string why)
    {
        if (_senderBlocked) return;
        _senderBlocked = true;
        Store.Log($"[outlook] sender address reads {why}: sender lookups paused until restart");
        Raise(SenderBlocked, EventArgs.Empty);
    }

    /// One read the guard protects: a denial throws SenderRefused; it is timed for the slow count.
    T Guarded<T>(Func<T> read)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        T value;
        try { value = read(); }
        catch (COMException ex) when (ex.HResult is unchecked((int)0x80004004) or unchecked((int)0x80070005)) { throw new SenderRefused(); } // E_ABORT, E_ACCESSDENIED
        if (watch.ElapsedMilliseconds <= SenderSlowMs) _slowReads = 0;
        else if (++_slowReads >= 2) PauseSenders($"were slow twice ({watch.ElapsedMilliseconds} ms)");
        return value;
    }

    /// An SMTP sender's SenderEmailAddress. An Exchange sender's is an X.500 path, so its SMTP address comes from
    /// PR_SENDER_SMTP_ADDRESS, else Sender.GetExchangeUser().PrimarySmtpAddress.
    string? ReadSender(object mail)
    {
        dynamic item = mail;
        if (TryGet(() => (string)item.SenderEmailType) != "EX") return Guarded(() => (string)item.SenderEmailAddress);
        object? pa = null;
        try
        {
            pa = item.PropertyAccessor;
            if (Guarded(() => ((dynamic)pa).GetProperty("http://schemas.microsoft.com/mapi/proptag/0x5D01001F") as string) is { Length: > 0 } smtp) return smtp;
        }
        catch (COMException) { } // the property isn't set: ask the address entry
        finally { OutlookCom.Release(pa); }
        object? sender = null, user = null;
        try
        {
            sender = item.Sender;
            if (sender == null) return null;
            user = ((dynamic)sender).GetExchangeUser();
            return user == null ? null : Guarded(() => (string)((dynamic)user).PrimarySmtpAddress);
        }
        finally { OutlookCom.Release(user); OutlookCom.Release(sender); }
    }

    /// The sender's address of one email (the email panel's right-click menu), or null.
    public Task<string?> SenderAddressAsync(string entryId, string storeId) => Run(() =>
    {
        string? address = null;
        try { WithItem(entryId, storeId, item => address = SenderAddress((object)item)); }
        catch (Exception ex) { Store.Log($"[outlook] sender: {ex.GetType().Name}"); }
        return address;
    });

    /// Watches an Outlook main window for inline replies. Takes ownership of `explorer`.
    void Watch(object explorer)
    {
        var w = new Watched(explorer);
        var sink = new ExplorerSink(
            response => Guard(() => OnInlineResponse(w, response)),
            () => _com.BeginInvoke(() => Guard(() =>
            {
                _watched.Remove(w);
                ReleaseWatched(w);
                NoteMainExplorer();
                Hurry(OutlookPollRule.ExplorerHurryMs); // a closing explorer may still be listed
            })));
        if (OutlookCom.Advise(explorer, typeof(IExplorerEvents).GUID, sink) is { } c) { w.Connections.Add(c); _watched.Add(w); }
        else ReleaseWatched(w);
    }

    /// The main window: Explorers.Item(1), as Outlook keeps them in opening order. Asked at connect, when an
    /// explorer opens or closes, and on every poll (a new explorer may have no window yet; a closing one
    /// may still be listed: the poll runs fast for a few seconds after either). Zero when unknown: Focus's
    /// own rule (OutlookMainWindow) covers that.
    void NoteMainExplorer()
    {
        object? first = null;
        try
        {
            if (_explorers is { } all && (int)all.Count > 0) first = all.Item(1);
            _mainExplorer = first == null ? IntPtr.Zero : OutlookCom.WindowOf(first);
        }
        catch (Exception) { _mainExplorer = IntPtr.Zero; } // Outlook busy or going away: unknown
        finally { OutlookCom.Release(first); }
    }

    /// Decision 3 for a reply written in the reading pane: when its conversation belongs to a view, it
    /// gets that view's category in memory, which goes out with the message (like a compose window).
    void OnInlineResponse(Watched w, object response)
    {
        dynamic item = response;
        _pendingResponse = null; // this is the response: a stale one must not claim the next New (Ctrl+N)
        try
        {
            if (!AutoTagReplies || !_categoryWrites) return;
            var conv = TryGet(() => (string)item.ConversationID);
            if (string.IsNullOrEmpty(conv) && w.Explorer != null) conv = SelectedConversation(w.Explorer);
            if (string.IsNullOrEmpty(conv) || !_conversationView.TryGetValue(conv, out var viewId)
                || !_viewCategory.TryGetValue(viewId, out var cat)) return;
            SetCategory(item, cat, true);
            if (!_categoryWrites) return; // off mid-call: nothing was tagged
            Store.Log($"[outlook] inline reply tagged \"{cat}\"");
        }
        finally { OutlookCom.Release(response); }
    }

    /// The conversation of the email selected in the main window (the one an inline reply answers).
    static string? SelectedConversation(dynamic explorer)
    {
        dynamic sel = explorer.Selection;
        try
        {
            if ((int)sel.Count < 1) return null;
            dynamic it = sel.Item(1);
            try { return TryGet(() => (string)it.ConversationID); } finally { OutlookCom.Release(it); }
        }
        finally { OutlookCom.Release(sel); }
    }

    static void ReleaseWatched(Watched w)
    {
        foreach (var c in w.Connections) c.Dispose();
        w.Connections.Clear();
        OutlookCom.Release(w.Explorer);
        w.Explorer = null;
    }

    static void ReleaseTracked(Tracked t)
    {
        foreach (var c in t.Connections) c.Dispose();
        t.Connections.Clear();
        OutlookCom.Release(t.Item);
        OutlookCom.Release(t.Inspector);
        t.Item = t.Inspector = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Never hang Focus's exit on a hung Outlook: give the cleanup 3 s, then stop the thread anyway.
        var op = _com.BeginInvoke(() => { _timer?.Stop(); SafeDisconnect(); });
        op.Wait(TimeSpan.FromSeconds(3));
        _com.InvokeShutdown();
    }
}
