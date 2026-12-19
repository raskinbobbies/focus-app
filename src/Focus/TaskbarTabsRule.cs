namespace FocusApp;

/// Diff plan for reconciling Windows taskbar tabbed thumbnails (ITaskbarList3) against the desired docked views.
public sealed record TaskbarTabsSyncPlan(
    IReadOnlyList<Guid> ToUnregister,
    IReadOnlyList<Guid> ToRegister,
    IReadOnlyList<Guid> OrderUpdates,
    Guid? ActiveTabId);

/// Pure planning and message rules for Windows taskbar multi-view thumbnail previews (ITaskbarList3).
/// Compiled into both Focus and Focus.Tests (no WPF dependency in the core overloads).
public static class TaskbarTabsRule
{
    public const int WM_ACTIVATE = 0x0006;
    public const int WA_INACTIVE = 0;
    public const int WM_CLOSE = 0x0010;
    public const int WM_NCACTIVATE = 0x0086;
    public const int WM_SYSCOMMAND = 0x0112;
    public const int SC_RESTORE = 0xF120;

    /// Bounded exponential backoff delays (ms) for ITaskbarList3 sync retries (max 5 attempts).
    public static readonly int[] RetryBackoffMs = [250, 500, 1000, 2000, 5000];

    /// Proxy WM_CLOSE (from preview card ✕ or taskbar "Close all windows") minimizes the main window and never deletes views.
    public static bool ShouldMinimizeMainOnProxyClose(int msg) => msg == WM_CLOSE;

    /// All docked (!PoppedOut) views in order, ONLY when 2 or more docked views exist.
    /// With 0 or 1 docked view, returns empty so the main window uses its normal single taskbar preview without duplicates.
    public static IReadOnlyList<T> DockedViews<T>(IEnumerable<T> views, Func<T, bool> isPoppedOut)
    {
        var docked = new List<T>();
        foreach (var v in views)
            if (!isPoppedOut(v)) docked.Add(v);
        return docked.Count >= 2 ? docked : [];
    }

    /// The label shown at the top of a view's taskbar preview card.
    public static string TabTitle(string? name, bool parked)
    {
        var label = string.IsNullOrWhiteSpace(name) ? "Focus" : name.Trim();
        return parked ? $"{label} (Parked)" : label;
    }

#if !FOCUS_TESTS
    /// Docked views that should appear as side-by-side taskbar preview cards (empty when <= 1 docked view exists).
    public static IReadOnlyList<Workspace> DockedViews(IEnumerable<Workspace> views) =>
        DockedViews(views, v => v.PoppedOut);

    /// The label shown at the top of ws's taskbar preview card.
    public static string TabTitle(Workspace ws) => TabTitle(ws.Name, ws.Parked);
#endif

    /// Computes minimal ITaskbarList3 updates (unregister, register, SetTabOrder with IntPtr.Zero, SetTabActive)
    /// to reconcile currently registered tab IDs with desiredIds.
    public static TaskbarTabsSyncPlan PlanSync(
        IReadOnlyList<Guid> desiredIds,
        IReadOnlyList<Guid> currentIds,
        Guid? activeViewId)
    {
        var desiredSet = new HashSet<Guid>(desiredIds);
        var currentSet = new HashSet<Guid>(currentIds);

        var toUnregister = new List<Guid>();
        var surviving = new List<Guid>();
        foreach (var id in currentIds)
        {
            if (desiredSet.Contains(id)) surviving.Add(id);
            else toUnregister.Add(id);
        }

        var toRegister = new List<Guid>();
        foreach (var id in desiredIds)
            if (!currentSet.Contains(id)) toRegister.Add(id);

        // Per MSDN, every newly registered tab must have SetTabOrder called so Explorer adds it to the group.
        // If surviving tabs followed by newly registered tabs already match desiredIds, only newly registered
        // tabs need SetTabOrder(hwnd, IntPtr.Zero); otherwise pass all desiredIds in order so every tab lands
        // in exact desiredIds order.
        IReadOnlyList<Guid> orderUpdates;
        if (desiredIds.Count == 0)
        {
            orderUpdates = [];
        }
        else if (toRegister.Count == 0 && SequenceEquals(surviving, desiredIds))
        {
            orderUpdates = [];
        }
        else if (toRegister.Count > 0 && ConcatEquals(surviving, toRegister, desiredIds))
        {
            orderUpdates = toRegister;
        }
        else
        {
            orderUpdates = desiredIds.ToArray();
        }

        Guid? activeTabId = desiredIds.Count > 0 && activeViewId is { } active && desiredSet.Contains(active)
            ? active
            : null;

        return new TaskbarTabsSyncPlan(toUnregister, toRegister, orderUpdates, activeTabId);
    }

    /// True when a proxy tab window received an activation or restore message from clicking its taskbar card.
    /// Triggers on WM_ACTIVATE (not WM_NCACTIVATE, which fires mid-handshake before WM_ACTIVATE and caused
    /// nested SetForegroundWindow/COM re-entrancy) and WM_SYSCOMMAND(SC_RESTORE).
    public static bool ShouldActivateOnMessage(int msg, IntPtr wParam)
    {
        var w = wParam.ToInt64();
        return msg switch
        {
            WM_ACTIVATE => (w & 0xFFFF) != WA_INACTIVE,
            WM_SYSCOMMAND => (w & 0xFFF0) == SC_RESTORE,
            _ => false,
        };
    }

    /// True when an activation message should be marked handled (swallowed) instead of passed to DefWindowProc.
    /// WM_ACTIVATE must reach DefWindowProc so Windows completes its activation handshake;
    /// only WM_SYSCOMMAND (SC_RESTORE) is swallowed.
    public static bool ShouldSwallowActivationMessage(int msg) => msg == WM_SYSCOMMAND;

    /// Fits (srcW, srcH) inside (maxW, maxH) preserving aspect ratio, always returning at least 1x1 and at most maxW x maxH.
    public static (int Width, int Height) FitSize(int srcW, int srcH, int maxW, int maxH, bool allowUpscale = false)
    {
        var boundW = Math.Max(1, maxW);
        var boundH = Math.Max(1, maxH);
        if (srcW <= 0 || srcH <= 0) return (boundW, boundH);
        var scale = Math.Min((double)boundW / srcW, (double)boundH / srcH);
        if (!allowUpscale) scale = Math.Min(1.0, scale);
        var w = Math.Clamp((int)Math.Floor(srcW * scale), 1, boundW);
        var h = Math.Clamp((int)Math.Floor(srcH * scale), 1, boundH);
        return (w, h);
    }

    /// Subtitle for the themed fallback preview card of an inactive view.
    public static string FallbackSubtitle(int tabCount, bool parked)
    {
        var tabs = tabCount switch
        {
            <= 0 => "Empty view",
            1 => "1 tab",
            _ => $"{tabCount} tabs",
        };
        return parked ? (tabCount <= 0 ? "Parked" : $"Parked \u00B7 {tabs}") : tabs;
    }

    static bool SequenceEquals(IReadOnlyList<Guid> a, IReadOnlyList<Guid> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    static bool ConcatEquals(IReadOnlyList<Guid> first, IReadOnlyList<Guid> second, IReadOnlyList<Guid> target)
    {
        if (first.Count + second.Count != target.Count) return false;
        for (var i = 0; i < first.Count; i++)
            if (first[i] != target[i]) return false;
        for (var i = 0; i < second.Count; i++)
            if (second[i] != target[first.Count + i]) return false;
        return true;
    }
}

/// Platform/COM seam for TaskbarTabsCoordinator so sync, gating, partial-failure recovery, and bounded backoff
/// can be verified deterministically in unit tests without creating real HWNDs or Explorer COM objects.
public interface ITaskbarTabsBackend
{
    bool EnsureTaskbarList();
    void ReleaseTaskbarList();
    IntPtr CreateProxy(Guid viewId);
    void DisposeProxy(Guid viewId, IntPtr hwnd);
    int RegisterTab(IntPtr proxyHwnd);
    int UnregisterTab(IntPtr proxyHwnd);
    int SetTabOrder(IntPtr proxyHwnd, IntPtr insertBefore);
    int SetTabActive(IntPtr activeProxyHwnd);
    void ScheduleRetry(int delayMs);
    void CancelRetry();
    void InvalidateOwnerPreviews();
    void InvalidateProxy(IntPtr proxyHwnd);
    void Log(string message);
}

/// Pure-C# state machine for Windows taskbar tabbed thumbnails (ITaskbarList3):
/// - Gates all tab registration on owner visibility AND TaskbarButtonCreated readiness (MSDN contract).
/// - Tracks _proxies (registered HWNDs) separately from _order (registered AND SetTabOrder S_OK in exact order).
/// - Rolls back partially registered recovery tabs via UnregisterTab before disposing their HWNDs.
/// - Retries failures with bounded exponential backoff ([250, 500, 1000, 2000, 5000] ms, max 5 attempts),
///   resetting attempts when TaskbarButtonCreated arrives or the docked views list changes.
public sealed class TaskbarTabsCoordinator : IDisposable
{
    readonly ITaskbarTabsBackend _backend;
    readonly Dictionary<Guid, IntPtr> _proxies = [];
    readonly List<Guid> _order = [];
    Guid[] _lastDesiredIds = [];
    Guid? _activeViewId;
    Guid? _pendingActivateId;
    IntPtr _pendingActivateHwnd;
    bool _activating;
    long _activateSeq;
    int _retryAttempts;
    bool _retryPending;
    bool _recovering;
    bool _disposed;

    public TaskbarTabsCoordinator(ITaskbarTabsBackend backend, Guid? initialActiveViewId = null)
    {
        _backend = backend;
        _activeViewId = initialActiveViewId;
    }

    public bool HasTabs => _proxies.Count > 0;
    public Guid? ActiveViewId => _activeViewId;
    public long ActivateGeneration => _activateSeq;
    public int RetryAttempts => _retryAttempts;
    public bool RetryPending => _retryPending;
    public IReadOnlyList<Guid> OrderedIds => _order;
    public IReadOnlyDictionary<Guid, IntPtr> Proxies => _proxies;
    public IEnumerable<IntPtr> ProxyHandles => _proxies.Values;

    public bool OwnsProxy(IntPtr hwnd) => hwnd != IntPtr.Zero && _proxies.ContainsValue(hwnd);

    public bool TryGetProxy(Guid id, out IntPtr hwnd) => _proxies.TryGetValue(id, out hwnd);

    public bool IsProxyAlive(Guid id, IntPtr hwnd) =>
        !_disposed && _proxies.TryGetValue(id, out var current) && current == hwnd;

    /// Synchronously activates the clicked view while preserving Windows' foreground-activation grant.
    /// If another proxy activation arrives re-entrantly while open is running, latest-request-wins:
    /// _pendingActivateId is overwritten with the newest live proxy and processed right after open returns.
    public void RequestActivate(Guid viewId, IntPtr proxyHwnd, Action<Guid> open)
    {
        if (_disposed || !IsProxyAlive(viewId, proxyHwnd)) return;
        _activateSeq++;
        _pendingActivateId = viewId;
        _pendingActivateHwnd = proxyHwnd;
        if (_activating) return;
        _activating = true;
        try
        {
            while (_pendingActivateId is { } targetId)
            {
                var targetHwnd = _pendingActivateHwnd;
                _pendingActivateId = null;
                _pendingActivateHwnd = IntPtr.Zero;
                if (!_disposed && IsProxyAlive(targetId, targetHwnd))
                    open(targetId);
            }
        }
        finally
        {
            _activating = false;
            _pendingActivateId = null;
            _pendingActivateHwnd = IntPtr.Zero;
        }
    }

    public void SetActive(Guid? activeId)
    {
        if (_disposed || _activeViewId == activeId) return;
        _activeViewId = activeId;
        if (_proxies.Count == 0) return;
        ApplyActiveTab(_activeViewId);
        if (activeId is { } id && _proxies.TryGetValue(id, out var hwnd))
            _backend.InvalidateProxy(hwnd);
    }

    /// Explorer restarted (TaskbarCreated): drop the stale COM interface and local proxy HWNDs without calling COM,
    /// then wait for TaskbarButtonCreated before registering tabs on the new taskbar.
    public void OnTaskbarCreated()
    {
        if (_disposed) return;
        CancelRetryState();
        _retryAttempts = 0;
        _recovering = false;
        _backend.ReleaseTaskbarList();
        UnregisterAllProxies(callCom: false);
    }

    /// TaskbarButtonCreated arrived: reset retry state, drop any stale COM/proxies, and register all docked views.
    public void OnTaskbarButtonCreated(IReadOnlyList<Guid> desiredIds, bool isVisible, bool isTaskbarButtonReady)
    {
        if (_disposed) return;
        CancelRetryState();
        _retryAttempts = 0;
        _backend.ReleaseTaskbarList();
        UnregisterAllProxies(callCom: false);
        _recovering = true;
        Sync(desiredIds, isVisible, isTaskbarButtonReady);
    }

    /// Docked views list or PoppedOut state changed: reset retry backoff when desired docked views changed, then sync.
    public void OnDockedViewsChanged(IReadOnlyList<Guid> desiredIds, bool isVisible, bool isTaskbarButtonReady)
    {
        if (_disposed) return;
        if (!SameSequence(desiredIds, _lastDesiredIds))
        {
            _retryAttempts = 0;
            CancelRetryState();
        }
        Sync(desiredIds, isVisible, isTaskbarButtonReady);
    }

    public void OnRetryTick(IReadOnlyList<Guid> desiredIds, bool isVisible, bool isTaskbarButtonReady)
    {
        _retryPending = false;
        if (_disposed || !isVisible || !isTaskbarButtonReady) return;
        Sync(desiredIds, isVisible, isTaskbarButtonReady);
    }

    public void Sync(IReadOnlyList<Guid> desiredIds, bool isVisible, bool isTaskbarButtonReady)
    {
        if (_disposed) return;
        _lastDesiredIds = desiredIds.ToArray();

        if (!isVisible)
        {
            CancelRetryState();
            if (_proxies.Count > 0)
            {
                UnregisterAllProxies(callCom: true);
                _backend.InvalidateOwnerPreviews();
            }
            _recovering = false;
            return;
        }

        if (!isTaskbarButtonReady)
        {
            CancelRetryState();
            return;
        }

        var hadTabs = _proxies.Count > 0;
        var desiredSet = new HashSet<Guid>(desiredIds);

        // Unregister any proxy no longer in desiredIds (including tabs registered in _proxies that failed SetTabOrder).
        foreach (var id in _proxies.Keys.ToList())
        {
            if (!desiredSet.Contains(id))
                RemoveProxy(id, callCom: true);
        }
        _order.RemoveAll(id => !_proxies.ContainsKey(id));

        if (desiredIds.Count == 0)
        {
            _order.Clear();
            CancelRetryState();
            _retryAttempts = 0;
            _recovering = false;
            if (hadTabs) _backend.InvalidateOwnerPreviews();
            return;
        }

        var toRegister = new List<Guid>();
        foreach (var id in desiredIds)
            if (!_proxies.ContainsKey(id)) toRegister.Add(id);

        var plan = TaskbarTabsRule.PlanSync(desiredIds, _order, _activeViewId);
        if (toRegister.Count > 0 || plan.OrderUpdates.Count > 0)
        {
            if (!_backend.EnsureTaskbarList())
            {
                if (_recovering)
                    UnregisterAllProxies(callCom: false);
                ScheduleRetry();
                return;
            }
        }

        if (toRegister.Count > 0)
        {
            var newlyRegistered = new List<Guid>();
            var failed = false;
            foreach (var id in toRegister)
            {
                var hwnd = _backend.CreateProxy(id);
                if (hwnd == IntPtr.Zero)
                {
                    failed = true;
                    break;
                }
                if (_backend.RegisterTab(hwnd) != 0)
                {
                    _backend.DisposeProxy(id, hwnd);
                    failed = true;
                    break;
                }
                _proxies[id] = hwnd; // Not added to _order until SetTabOrder returns S_OK (0).
                newlyRegistered.Add(id);
            }
            if (failed)
            {
                if (_recovering)
                {
                    // Roll back partially registered recovery tabs via UnregisterTab before disposing their HWNDs.
                    foreach (var regId in newlyRegistered)
                        RemoveProxy(regId, callCom: true);
                }
                ScheduleRetry();
                return;
            }
        }

        plan = TaskbarTabsRule.PlanSync(desiredIds, _order, _activeViewId);
        if (plan.OrderUpdates.Count > 0)
        {
            var isAppend = _order.Count + plan.OrderUpdates.Count == desiredIds.Count
                && IsPrefix(_order, desiredIds)
                && MatchesAt(plan.OrderUpdates, desiredIds, _order.Count);

            if (isAppend)
            {
                foreach (var id in plan.OrderUpdates)
                {
                    if (!_proxies.TryGetValue(id, out var hwnd) || _backend.SetTabOrder(hwnd, IntPtr.Zero) != 0)
                    {
                        ScheduleRetry();
                        return;
                    }
                    _order.Add(id);
                }
            }
            else
            {
                var newOrder = new List<Guid>(plan.OrderUpdates.Count);
                foreach (var id in plan.OrderUpdates)
                {
                    if (!_proxies.TryGetValue(id, out var hwnd) || _backend.SetTabOrder(hwnd, IntPtr.Zero) != 0)
                    {
                        // Full reorder partially failed: clear _order so the retry cleanly re-orders all registered tabs.
                        _order.Clear();
                        ScheduleRetry();
                        return;
                    }
                    newOrder.Add(id);
                }
                _order.Clear();
                _order.AddRange(newOrder);
            }
        }

        CancelRetryState();
        _retryAttempts = 0;
        _recovering = false;

        if (_proxies.Count > 0)
            ApplyActiveTab(plan.ActiveTabId);
        else if (hadTabs)
            _backend.InvalidateOwnerPreviews();
    }

    void ApplyActiveTab(Guid? activeId)
    {
        if (!_backend.EnsureTaskbarList()) return;
        var activeHwnd = activeId is { } id && _proxies.TryGetValue(id, out var hwnd) ? hwnd : IntPtr.Zero;
        _backend.SetTabActive(activeHwnd);
    }

    void RemoveProxy(Guid id, bool callCom)
    {
        if (!_proxies.Remove(id, out var hwnd)) return;
        _order.Remove(id);
        if (callCom) _backend.UnregisterTab(hwnd);
        _backend.DisposeProxy(id, hwnd);
    }

    void UnregisterAllProxies(bool callCom)
    {
        foreach (var id in _proxies.Keys.ToList())
            RemoveProxy(id, callCom);
        _order.Clear();
    }

    void ScheduleRetry()
    {
        if (_disposed || _retryPending) return;
        if (_retryAttempts >= TaskbarTabsRule.RetryBackoffMs.Length)
        {
            _backend.Log($"taskbar tabs sync stopped retrying after {_retryAttempts} attempt(s)");
            return;
        }
        var delayMs = TaskbarTabsRule.RetryBackoffMs[_retryAttempts++];
        _retryPending = true;
        _backend.ScheduleRetry(delayMs);
    }

    void CancelRetryState()
    {
        if (!_retryPending) return;
        _retryPending = false;
        _backend.CancelRetry();
    }

    static bool SameSequence(IReadOnlyList<Guid> a, IReadOnlyList<Guid> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    static bool IsPrefix(IReadOnlyList<Guid> prefix, IReadOnlyList<Guid> full)
    {
        if (prefix.Count > full.Count) return false;
        for (var i = 0; i < prefix.Count; i++)
            if (prefix[i] != full[i]) return false;
        return true;
    }

    static bool MatchesAt(IReadOnlyList<Guid> slice, IReadOnlyList<Guid> full, int offset)
    {
        if (offset + slice.Count > full.Count) return false;
        for (var i = 0; i < slice.Count; i++)
            if (slice[i] != full[offset + i]) return false;
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelRetryState();
        UnregisterAllProxies(callCom: true);
        _backend.ReleaseTaskbarList();
    }
}
