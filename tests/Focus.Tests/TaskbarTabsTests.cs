using System.Text.RegularExpressions;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Unit tests for TaskbarTabsRule, behavioral tests for TaskbarTabsCoordinator (TaskbarButtonCreated gating,
/// partial RegisterTab/SetTabOrder failure recovery, bounded exponential backoff, Explorer restart recovery),
/// and wiring/privacy checks for TaskbarTabs, ViewWindow, ViewWindow.Thumbnail, and ViewManager.NewWindows.
public class TaskbarTabsTests
{
    sealed record FakeView(Guid Id, string Name, bool PoppedOut = false, bool Parked = false);

    sealed class FakeBackend : ITaskbarTabsBackend
    {
        long _nextHwnd = 0x1000;
        public bool ComReady { get; set; }
        public Func<bool>? OnEnsureTaskbarList { get; set; }
        public Func<IntPtr, int>? OnRegisterTab { get; set; }
        public Func<IntPtr, IntPtr, int>? OnSetTabOrder { get; set; }
        public Func<Guid, IntPtr>? OnCreateProxy { get; set; }

        public List<string> Events { get; } = [];
        public List<int> ScheduledDelays { get; } = [];
        public List<IntPtr> RegisteredOrder { get; } = [];
        public HashSet<IntPtr> LiveProxies { get; } = [];
        public Dictionary<IntPtr, Guid> HwndToView { get; } = [];
        public IntPtr ActiveTab { get; private set; }
        public int OwnerPreviewInvalidations { get; private set; }
        public int CancelRetryCalls { get; private set; }
        public int ReleaseCalls { get; private set; }

        public bool EnsureTaskbarList()
        {
            if (ComReady) return true;
            var ok = OnEnsureTaskbarList?.Invoke() ?? true;
            Events.Add(ok ? "EnsureCom:OK" : "EnsureCom:FAIL");
            if (ok) ComReady = true;
            return ok;
        }

        public void ReleaseTaskbarList()
        {
            if (!ComReady) return;
            ComReady = false;
            ReleaseCalls++;
            Events.Add("ReleaseCom");
        }

        public IntPtr CreateProxy(Guid viewId)
        {
            var hwnd = OnCreateProxy != null ? OnCreateProxy(viewId) : new IntPtr(++_nextHwnd);
            if (hwnd != IntPtr.Zero)
            {
                LiveProxies.Add(hwnd);
                HwndToView[hwnd] = viewId;
                Events.Add($"CreateProxy:{viewId:N}");
            }
            return hwnd;
        }

        public void DisposeProxy(Guid viewId, IntPtr hwnd)
        {
            LiveProxies.Remove(hwnd);
            Events.Add($"DisposeProxy:{viewId:N}");
        }

        public int RegisterTab(IntPtr proxyHwnd)
        {
            var hr = OnRegisterTab?.Invoke(proxyHwnd) ?? 0;
            var id = HwndToView[proxyHwnd];
            Events.Add($"RegisterTab:{id:N}:{(hr == 0 ? "OK" : "FAIL")}");
            return hr;
        }

        public int UnregisterTab(IntPtr proxyHwnd)
        {
            var id = HwndToView[proxyHwnd];
            RegisteredOrder.Remove(proxyHwnd);
            Events.Add($"UnregisterTab:{id:N}");
            return 0;
        }

        public int SetTabOrder(IntPtr proxyHwnd, IntPtr insertBefore)
        {
            var hr = OnSetTabOrder?.Invoke(proxyHwnd, insertBefore) ?? 0;
            var id = HwndToView[proxyHwnd];
            Events.Add($"SetTabOrder:{id:N}:{(hr == 0 ? "OK" : "FAIL")}");
            if (hr == 0)
            {
                RegisteredOrder.Remove(proxyHwnd);
                RegisteredOrder.Add(proxyHwnd);
            }
            return hr;
        }

        public int SetTabActive(IntPtr activeProxyHwnd)
        {
            ActiveTab = activeProxyHwnd;
            Events.Add(activeProxyHwnd == IntPtr.Zero ? "SetTabActive:Zero" : $"SetTabActive:{HwndToView[activeProxyHwnd]:N}");
            return 0;
        }

        public void ScheduleRetry(int delayMs)
        {
            ScheduledDelays.Add(delayMs);
            Events.Add($"ScheduleRetry:{delayMs}");
        }

        public void CancelRetry()
        {
            CancelRetryCalls++;
            Events.Add("CancelRetry");
        }

        public void InvalidateOwnerPreviews()
        {
            OwnerPreviewInvalidations++;
            Events.Add("InvalidateOwnerPreviews");
        }

        public void InvalidateProxy(IntPtr proxyHwnd) => Events.Add($"InvalidateProxy:{HwndToView[proxyHwnd]:N}");

        public void Log(string message) => Events.Add($"Log:{message}");
    }

    // ───────────── Behavioral Coordinator Tests ─────────────

    [Fact]
    public void Coordinator_gates_on_TaskbarButtonCreated_and_recovers_after_TaskbarCreated()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var backend = new FakeBackend();
        using var coord = new TaskbarTabsCoordinator(backend, initialActiveViewId: a);

        // Before TaskbarButtonCreated: visible window must NOT call COM or RegisterTab.
        coord.Sync([a, b], isVisible: true, isTaskbarButtonReady: false);
        Assert.False(coord.HasTabs);
        Assert.Empty(backend.Events);
        Assert.Empty(backend.ScheduledDelays);

        // TaskbarButtonCreated arrives: registers A & B in order and marks A active.
        coord.OnTaskbarButtonCreated([a, b], isVisible: true, isTaskbarButtonReady: true);
        Assert.Equal(2, coord.Proxies.Count);
        Assert.Equal([a, b], coord.OrderedIds);
        Assert.Equal(coord.Proxies[a], backend.ActiveTab);
        Assert.True(coord.OwnsProxy(coord.Proxies[a]));
        Assert.True(coord.OwnsProxy(coord.Proxies[b]));
        Assert.Equal([coord.Proxies[a], coord.Proxies[b]], backend.RegisteredOrder);

        var oldHwndA = coord.Proxies[a];
        backend.Events.Clear();

        // Explorer restarts (TaskbarCreated): drops COM and disposes proxies WITHOUT calling UnregisterTab.
        coord.OnTaskbarCreated();
        Assert.False(coord.HasTabs);
        Assert.Empty(coord.OrderedIds);
        Assert.Empty(backend.LiveProxies);
        Assert.False(coord.OwnsProxy(oldHwndA));
        Assert.DoesNotContain(backend.Events, e => e.StartsWith("UnregisterTab:", StringComparison.Ordinal));
        Assert.Contains("ReleaseCom", backend.Events);

        // Docked view changes while waiting for TaskbarButtonCreated still do not call COM.
        backend.Events.Clear();
        coord.OnDockedViewsChanged([a, b], isVisible: true, isTaskbarButtonReady: false);
        Assert.Empty(backend.Events);

        // Next TaskbarButtonCreated re-registers A & B in order with fresh proxies and restores active tab.
        coord.OnTaskbarButtonCreated([a, b], isVisible: true, isTaskbarButtonReady: true);
        Assert.Equal(2, coord.Proxies.Count);
        Assert.Equal([a, b], coord.OrderedIds);
        Assert.NotEqual(oldHwndA, coord.Proxies[a]);
        Assert.Equal(coord.Proxies[a], backend.ActiveTab);
    }

    [Fact]
    public void Coordinator_partial_RegisterTab_failure_does_not_commit_unordered_tabs_and_retry_recovers()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var d = Guid.NewGuid();
        var backend = new FakeBackend();
        using var coord = new TaskbarTabsCoordinator(backend, initialActiveViewId: a);

        // Start cleanly with [a, b].
        coord.OnTaskbarButtonCreated([a, b], isVisible: true, isTaskbarButtonReady: true);
        Assert.Equal([a, b], coord.OrderedIds);

        // Now add [c, d]; RegisterTab fails for d on first attempt.
        var failD = true;
        backend.OnRegisterTab = h => failD && backend.HwndToView[h] == d ? unchecked((int)0x80004005) : 0;

        coord.OnDockedViewsChanged([a, b, c, d], isVisible: true, isTaskbarButtonReady: true);

        // c registered into Proxies, d disposed, NEITHER committed to OrderedIds!
        Assert.True(coord.Proxies.ContainsKey(c));
        Assert.False(coord.Proxies.ContainsKey(d));
        Assert.Equal([a, b], coord.OrderedIds);
        Assert.Equal([250], backend.ScheduledDelays);

        // Retry succeeds: registers only d (does not re-register c), orders c then d!
        failD = false;
        backend.Events.Clear();
        coord.OnRetryTick([a, b, c, d], isVisible: true, isTaskbarButtonReady: true);

        Assert.Equal([a, b, c, d], coord.OrderedIds);
        Assert.DoesNotContain($"RegisterTab:{c:N}:OK", backend.Events);
        Assert.Contains($"RegisterTab:{d:N}:OK", backend.Events);
        Assert.Contains($"SetTabOrder:{c:N}:OK", backend.Events);
        Assert.Contains($"SetTabOrder:{d:N}:OK", backend.Events);
        Assert.Equal(0, coord.RetryAttempts);
    }

    [Fact]
    public void Coordinator_recovery_partial_RegisterTab_failure_unregisters_before_disposing_and_EnsureCom_failure_clears_state()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var backend = new FakeBackend();
        using var coord = new TaskbarTabsCoordinator(backend, initialActiveViewId: a);

        // 1. EnsureTaskbarList fails during TaskbarButtonCreated recovery -> clean state + retry.
        backend.OnEnsureTaskbarList = () => false;
        coord.OnTaskbarButtonCreated([a, b], isVisible: true, isTaskbarButtonReady: true);
        Assert.Empty(coord.Proxies);
        Assert.Empty(coord.OrderedIds);
        Assert.Empty(backend.LiveProxies);
        Assert.Equal([250], backend.ScheduledDelays);

        // 2. Next retry: COM succeeds, RegisterTab(a) succeeds, RegisterTab(b) fails -> rolls back a with UnregisterTab BEFORE DisposeProxy!
        backend.OnEnsureTaskbarList = () => true;
        backend.OnRegisterTab = h => backend.HwndToView[h] == b ? unchecked((int)0x80004005) : 0;
        backend.Events.Clear();

        coord.OnRetryTick([a, b], isVisible: true, isTaskbarButtonReady: true);

        Assert.Empty(coord.Proxies);
        Assert.Empty(coord.OrderedIds);
        Assert.Empty(backend.LiveProxies);
        Assert.Equal([250, 500], backend.ScheduledDelays);

        var unregIdx = backend.Events.IndexOf($"UnregisterTab:{a:N}");
        var disposeIdx = backend.Events.IndexOf($"DisposeProxy:{a:N}");
        Assert.True(unregIdx >= 0 && disposeIdx > unregIdx, "Recovery rollback must call UnregisterTab before DisposeProxy");

        // 3. Next retry: both succeed -> recovery completes cleanly.
        backend.OnRegisterTab = _ => 0;
        coord.OnRetryTick([a, b], isVisible: true, isTaskbarButtonReady: true);
        Assert.Equal([a, b], coord.OrderedIds);
        Assert.Equal(0, coord.RetryAttempts);
    }

    [Fact]
    public void Coordinator_partial_SetTabOrder_failure_recovers_in_both_append_and_full_reorder_modes()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var backend = new FakeBackend();
        using var coord = new TaskbarTabsCoordinator(backend, initialActiveViewId: a);

        // Append mode: initial [a, b, c], SetTabOrder fails on b.
        var failTarget = b;
        backend.OnSetTabOrder = (h, _) => backend.HwndToView[h] == failTarget ? unchecked((int)0x80004005) : 0;
        coord.OnTaskbarButtonCreated([a, b, c], isVisible: true, isTaskbarButtonReady: true);

        // Only a succeeded SetTabOrder; b and c are in Proxies but NOT in OrderedIds.
        Assert.Equal(3, coord.Proxies.Count);
        Assert.Equal([a], coord.OrderedIds);
        Assert.Equal([250], backend.ScheduledDelays);

        // Retry succeeds: orders b and c without re-registering.
        failTarget = Guid.Empty;
        backend.Events.Clear();
        coord.OnRetryTick([a, b, c], isVisible: true, isTaskbarButtonReady: true);
        Assert.Equal([a, b, c], coord.OrderedIds);
        Assert.DoesNotContain(backend.Events, e => e.StartsWith("RegisterTab:", StringComparison.Ordinal));

        // Full reorder mode: [a, b, c] -> [c, a, b], SetTabOrder fails on a.
        failTarget = a;
        coord.OnDockedViewsChanged([c, a, b], isVisible: true, isTaskbarButtonReady: true);

        // Full reorder partial failure clears OrderedIds so retry re-orders all 3 cleanly.
        Assert.Empty(coord.OrderedIds);
        Assert.Equal(3, coord.Proxies.Count);

        failTarget = Guid.Empty;
        coord.OnRetryTick([c, a, b], isVisible: true, isTaskbarButtonReady: true);
        Assert.Equal([c, a, b], coord.OrderedIds);
        Assert.Equal([coord.Proxies[c], coord.Proxies[a], coord.Proxies[b]], backend.RegisteredOrder);
    }

    [Fact]
    public void Coordinator_caps_retries_at_5_attempts_and_resets_on_TaskbarButtonCreated_or_docked_view_change()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var backend = new FakeBackend { OnEnsureTaskbarList = () => false };
        using var coord = new TaskbarTabsCoordinator(backend, initialActiveViewId: a);

        coord.OnTaskbarButtonCreated([a, b], isVisible: true, isTaskbarButtonReady: true);
        for (var i = 0; i < 8; i++)
            if (coord.RetryPending)
                coord.OnRetryTick([a, b], isVisible: true, isTaskbarButtonReady: true);

        Assert.Equal(TaskbarTabsRule.RetryBackoffMs, backend.ScheduledDelays);
        Assert.Equal(5, coord.RetryAttempts);
        Assert.False(coord.RetryPending);

        // Another Sync with unchanged views does NOT schedule a 6th attempt.
        coord.Sync([a, b], isVisible: true, isTaskbarButtonReady: true);
        Assert.Equal(5, backend.ScheduledDelays.Count);
        Assert.False(coord.RetryPending);

        // Docked views change resets attempt count and restarts backoff from 250 ms.
        coord.OnDockedViewsChanged([a, b, c], isVisible: true, isTaskbarButtonReady: true);
        Assert.Equal(1, coord.RetryAttempts);
        Assert.Equal(250, backend.ScheduledDelays[^1]);

        // Exhaust again, then TaskbarButtonCreated resets attempt count too.
        for (var i = 0; i < 6; i++)
            if (coord.RetryPending)
                coord.OnRetryTick([a, b, c], isVisible: true, isTaskbarButtonReady: true);
        Assert.Equal(5, coord.RetryAttempts);
        Assert.False(coord.RetryPending);

        coord.OnTaskbarButtonCreated([a, b, c], isVisible: true, isTaskbarButtonReady: true);
        Assert.Equal(1, coord.RetryAttempts);
        Assert.True(coord.RetryPending);
        Assert.Equal(250, backend.ScheduledDelays[^1]);
    }

    [Fact]
    public void Coordinator_RequestActivate_runs_synchronously_with_latest_request_wins_and_liveness_checks()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var backend = new FakeBackend();
        using var coord = new TaskbarTabsCoordinator(backend, initialActiveViewId: a);
        coord.OnTaskbarButtonCreated([a, b, c], isVisible: true, isTaskbarButtonReady: true);

        var hwndA = coord.Proxies[a];
        var hwndB = coord.Proxies[b];
        var hwndC = coord.Proxies[c];

        // Stale/wrong proxy handle is ignored.
        var opened = new List<Guid>();
        coord.RequestActivate(b, new IntPtr(0x9999), id => opened.Add(id));
        Assert.Empty(opened);

        // Synchronous call with re-entrant clicks: A starts, B then C arrive mid-Open -> latest-request-wins (C runs, B skipped).
        coord.RequestActivate(a, hwndA, id =>
        {
            opened.Add(id);
            if (id == a)
            {
                coord.RequestActivate(b, hwndB, opened.Add);
                coord.RequestActivate(c, hwndC, opened.Add);
            }
        });
        Assert.Equal([a, c], opened);

        // If the queued target proxy dies before outer Open returns, it is skipped.
        opened.Clear();
        coord.RequestActivate(a, hwndA, id =>
        {
            opened.Add(id);
            if (id == a)
            {
                coord.RequestActivate(c, hwndC, opened.Add);
                coord.OnDockedViewsChanged([a, b], isVisible: true, isTaskbarButtonReady: true); // unregisters c
            }
        });
        Assert.Equal([a], opened);

        // Exception inside open resets _activating so subsequent clicks still work.
        Assert.Throws<InvalidOperationException>(() =>
            coord.RequestActivate(a, hwndA, _ => throw new InvalidOperationException("boom")));
        opened.Clear();
        coord.RequestActivate(b, hwndB, opened.Add);
        Assert.Equal([b], opened);
    }

    [Fact]
    public void LastSeenThrottle_blank_capture_failure_uses_short_cooldown_instead_of_60s_slot()
    {
        var t = new LastSeenThrottle<int>(periodMs: 60_000, failureCooldownMs: 2_000);

        Assert.True(t.Due(1, 0, inFront: true, busy: false));
        // Successful capture would block until 60_000 ms; blank/failed capture drops back to 2_000 ms cooldown.
        t.RecordFailure(1, 100);
        Assert.False(t.Due(1, 2_099, inFront: true, busy: false)); // does not spin before cooldown
        Assert.True(t.Due(1, 2_100, inFront: true, busy: false));  // retries after 2s cooldown

        // Normal (non-failed) capture consumes the full 60s throttle slot.
        Assert.False(t.Due(1, 62_099, inFront: true, busy: false));
        Assert.True(t.Due(1, 62_100, inFront: true, busy: false));

        // RecordFailure never resurrects a forgotten key.
        t.Forget(1);
        t.RecordFailure(1, 62_200);
        Assert.Equal(0, t.Count);
        Assert.True(t.Due(1, 62_201, inFront: true, busy: false));
    }

    // ───────────── Pure Rule Tests ─────────────

    [Fact]
    public void DockedViews_returns_empty_for_zero_or_one_docked_view()
    {
        Assert.Empty(TaskbarTabsRule.DockedViews(Array.Empty<FakeView>(), v => v.PoppedOut));

        var one = new[] { new FakeView(Guid.NewGuid(), "Work") };
        Assert.Empty(TaskbarTabsRule.DockedViews(one, v => v.PoppedOut));

        var oneDockedTwoPopped = new[]
        {
            new FakeView(Guid.NewGuid(), "Pop1", PoppedOut: true),
            new FakeView(Guid.NewGuid(), "Main", PoppedOut: false),
            new FakeView(Guid.NewGuid(), "Pop2", PoppedOut: true),
        };
        Assert.Empty(TaskbarTabsRule.DockedViews(oneDockedTwoPopped, v => v.PoppedOut));
    }

    [Fact]
    public void DockedViews_returns_all_non_popped_views_in_order_when_two_or_more()
    {
        var a = new FakeView(Guid.NewGuid(), "A");
        var pop = new FakeView(Guid.NewGuid(), "Pop", PoppedOut: true);
        var b = new FakeView(Guid.NewGuid(), "B");
        var c = new FakeView(Guid.NewGuid(), "C");

        var result = TaskbarTabsRule.DockedViews([a, pop, b, c], v => v.PoppedOut);
        Assert.Equal([a, b, c], result);
    }

    [Theory]
    [InlineData("Work", false, "Work")]
    [InlineData("  Work  ", false, "Work")]
    [InlineData("Work", true, "Work (Parked)")]
    [InlineData("", false, "Focus")]
    [InlineData("   ", false, "Focus")]
    [InlineData(null, false, "Focus")]
    [InlineData("", true, "Focus (Parked)")]
    public void TabTitle_formats_normal_parked_and_blank_names(string? name, bool parked, string expected) =>
        Assert.Equal(expected, TaskbarTabsRule.TabTitle(name, parked));

    [Fact]
    public void PlanSync_handles_initial_register_append_insert_reorder_remove_and_collapse()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();

        var init = TaskbarTabsRule.PlanSync([a, b], [], a);
        Assert.Empty(init.ToUnregister);
        Assert.Equal([a, b], init.ToRegister);
        Assert.Equal([a, b], init.OrderUpdates);
        Assert.Equal(a, init.ActiveTabId);

        var same = TaskbarTabsRule.PlanSync([a, b], [a, b], b);
        Assert.Empty(same.ToUnregister);
        Assert.Empty(same.ToRegister);
        Assert.Empty(same.OrderUpdates);
        Assert.Equal(b, same.ActiveTabId);

        var append = TaskbarTabsRule.PlanSync([a, b, c], [a, b], b);
        Assert.Empty(append.ToUnregister);
        Assert.Equal([c], append.ToRegister);
        Assert.Equal([c], append.OrderUpdates);
        Assert.Equal(b, append.ActiveTabId);

        var insert = TaskbarTabsRule.PlanSync([a, c, b], [a, b], c);
        Assert.Empty(insert.ToUnregister);
        Assert.Equal([c], insert.ToRegister);
        Assert.Equal([a, c, b], insert.OrderUpdates);
        Assert.Equal(c, insert.ActiveTabId);

        var reorder = TaskbarTabsRule.PlanSync([c, a, b], [a, b, c], a);
        Assert.Empty(reorder.ToUnregister);
        Assert.Empty(reorder.ToRegister);
        Assert.Equal([c, a, b], reorder.OrderUpdates);
        Assert.Equal(a, reorder.ActiveTabId);

        var remove = TaskbarTabsRule.PlanSync([a, c], [a, b, c], c);
        Assert.Equal([b], remove.ToUnregister);
        Assert.Empty(remove.ToRegister);
        Assert.Empty(remove.OrderUpdates);
        Assert.Equal(c, remove.ActiveTabId);

        var collapse = TaskbarTabsRule.PlanSync([], [a, b], a);
        Assert.Equal([a, b], collapse.ToUnregister);
        Assert.Empty(collapse.ToRegister);
        Assert.Empty(collapse.OrderUpdates);
        Assert.Null(collapse.ActiveTabId);

        var activeOutside = TaskbarTabsRule.PlanSync([a, b], [a, b], c);
        Assert.Null(activeOutside.ActiveTabId);
    }

    [Theory]
    [InlineData(TaskbarTabsRule.WM_ACTIVATE, 1, true)]
    [InlineData(TaskbarTabsRule.WM_ACTIVATE, 2, true)]
    [InlineData(TaskbarTabsRule.WM_ACTIVATE, 0x0001_0001, true)]
    [InlineData(TaskbarTabsRule.WM_ACTIVATE, 0, false)]
    [InlineData(TaskbarTabsRule.WM_ACTIVATE, 0x0001_0000, false)]
    [InlineData(TaskbarTabsRule.WM_NCACTIVATE, 1, false)]
    [InlineData(TaskbarTabsRule.WM_NCACTIVATE, 0, false)]
    [InlineData(0x0007, 0, false)] // WM_SETFOCUS must not activate
    [InlineData(TaskbarTabsRule.WM_SYSCOMMAND, 0xF120, true)]
    [InlineData(TaskbarTabsRule.WM_SYSCOMMAND, 0xF122, true)]
    [InlineData(TaskbarTabsRule.WM_SYSCOMMAND, 0xF030, false)] // SC_MAXIMIZE must not activate
    [InlineData(TaskbarTabsRule.WM_SYSCOMMAND, 0xF020, false)]
    [InlineData(TaskbarTabsRule.WM_SYSCOMMAND, 0xF060, false)]
    [InlineData(TaskbarTabsRule.WM_CLOSE, 0, false)]
    public void ShouldActivateOnMessage_matches_active_wm_activate_and_sc_restore_only(
        int msg, long wParam, bool expected) =>
        Assert.Equal(expected, TaskbarTabsRule.ShouldActivateOnMessage(msg, new IntPtr(wParam)));

    [Theory]
    [InlineData(TaskbarTabsRule.WM_SYSCOMMAND, true)]
    [InlineData(TaskbarTabsRule.WM_ACTIVATE, false)]
    [InlineData(TaskbarTabsRule.WM_NCACTIVATE, false)]
    public void ShouldSwallowActivationMessage_only_swallows_wm_syscommand(int msg, bool expected) =>
        Assert.Equal(expected, TaskbarTabsRule.ShouldSwallowActivationMessage(msg));

    [Theory]
    [InlineData(TaskbarTabsRule.WM_CLOSE, true)]
    [InlineData(TaskbarTabsRule.WM_ACTIVATE, false)]
    [InlineData(TaskbarTabsRule.WM_SYSCOMMAND, false)]
    public void ShouldMinimizeMainOnProxyClose_matches_only_WM_CLOSE(int msg, bool expected) =>
        Assert.Equal(expected, TaskbarTabsRule.ShouldMinimizeMainOnProxyClose(msg));

    [Theory]
    [InlineData(1600, 1000, 200, 120, false, 192, 120)]
    [InlineData(1000, 1600, 200, 120, false, 75, 120)]
    [InlineData(100, 80, 200, 120, false, 100, 80)]
    [InlineData(100, 80, 200, 120, true, 150, 120)]
    [InlineData(0, 0, 200, 120, false, 200, 120)]
    [InlineData(1600, 1000, 0, 0, false, 1, 1)]
    public void FitSize_preserves_aspect_ratio_within_bounds(
        int srcW, int srcH, int maxW, int maxH, bool allowUpscale, int expW, int expH) =>
        Assert.Equal((expW, expH), TaskbarTabsRule.FitSize(srcW, srcH, maxW, maxH, allowUpscale));

    [Theory]
    [InlineData(0, false, "Empty view")]
    [InlineData(1, false, "1 tab")]
    [InlineData(4, false, "4 tabs")]
    [InlineData(0, true, "Parked")]
    [InlineData(1, true, "Parked \u00B7 1 tab")]
    [InlineData(3, true, "Parked \u00B7 3 tabs")]
    public void FallbackSubtitle_describes_tab_count_and_parked_state(int count, bool parked, string expected) =>
        Assert.Equal(expected, TaskbarTabsRule.FallbackSubtitle(count, parked));

    // ───────────── Structural & Wiring Checks ─────────────

    [Fact]
    public void ITaskbarList3_vtable_has_exact_18_methods_in_ShObjIdl_order()
    {
        var src = SourceText.Read("TaskbarTabs.cs");
        Assert.Contains("[ComImport, Guid(\"ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf\"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]", src);
        Assert.Contains("new(\"56FDF344-FD6D-11d0-958A-006097C9A090\")", src);

        var iface = SourceText.Body(src, "internal interface ITaskbarList3");
        var methods = Regex.Matches(iface, @"\[PreserveSig\]\s+int\s+(\w+)\s*\(")
            .Select(m => m.Groups[1].Value)
            .ToList();

        string[] expected =
        [
            "HrInit",
            "AddTab",
            "DeleteTab",
            "ActivateTab",
            "SetActiveAlt",
            "MarkFullscreenWindow",
            "SetProgressValue",
            "SetProgressState",
            "RegisterTab",
            "UnregisterTab",
            "SetTabOrder",
            "SetTabActive",
            "ThumbBarAddButtons",
            "ThumbBarUpdateButtons",
            "ThumbBarSetImageList",
            "SetOverlayIcon",
            "SetThumbnailTooltip",
            "SetThumbnailClip",
        ];

        Assert.Equal(18, expected.Length);
        Assert.Equal(expected, methods);
    }

    [Fact]
    public void TaskbarTabs_uses_hidden_proxies_minimizes_on_proxy_WM_CLOSE_and_never_deletes_views()
    {
        var src = SourceText.Read("TaskbarTabs.cs");

        Assert.DoesNotContain(".Show()", src);
        Assert.DoesNotContain("ShowWindow(", src);
        Assert.DoesNotContain("WS_VISIBLE", src);
        Assert.DoesNotContain("WS_OVERLAPPED", src);
        Assert.DoesNotContain("AllowSetForegroundWindow(", src);
        Assert.DoesNotContain("CloseViewNow(", src);
        Assert.DoesNotContain("DispatcherPriority.Loaded", src);

        Assert.Contains("WS_POPUP | WS_CAPTION | WS_SYSMENU", src);
        Assert.Contains("ExtendedWindowStyle = WS_EX_TOOLWINDOW,", src);
        Assert.DoesNotContain("ExtendedWindowStyle = WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE", src);
        Assert.Contains("IconicBitmaps.Enable(proxy.Hwnd);", src);
        Assert.Contains("SetWindowText(proxy.Hwnd, title);", src);
        Assert.Contains("WM_SETICON", src);

        var createProxy = SourceText.Body(src, "IntPtr ITaskbarTabsBackend.CreateProxy(");
        RestoreListedTests.InOrder(createProxy,
            "source = new HwndSource(parameters);",
            "IconicBitmaps.Enable(proxy.Hwnd);",
            "catch (Exception ex)",
            "source.Dispose();");

        var diag = SourceText.Body(src, "static string? DiagnosticMessageName(");
        Assert.Contains("WM_ACTIVATE", diag);
        Assert.Contains("WM_NCACTIVATE", diag);
        Assert.Contains("WM_SYSCOMMAND", diag);
        Assert.Contains("WM_MOUSEACTIVATE", diag);
        Assert.Contains("WM_ACTIVATEAPP", diag);
        Assert.Contains("WM_SHOWWINDOW", diag);
        Assert.Contains("WM_CLOSE", diag);

        var wndProc = SourceText.Body(src, "IntPtr ProxyWndProc(");
        Assert.Contains("DiagnosticMessageName(msg)", wndProc);
        Assert.Contains("Native.GetForegroundWindow()", wndProc);
        Assert.Contains("WM_DWMSENDICONICTHUMBNAIL", wndProc);
        Assert.Contains("WM_DWMSENDICONICLIVEPREVIEWBITMAP", wndProc);
        Assert.Contains("TaskbarTabsRule.ShouldActivateOnMessage(msg, wParam)", wndProc);
        Assert.Contains("handled = TaskbarTabsRule.ShouldSwallowActivationMessage(msg);", wndProc);
        Assert.Contains("QueueProxyActivation(ws.Id, hwnd, \"taskbar tab\")", wndProc);
        Assert.Contains("ScheduleForegroundHandoff(", SourceText.Body(src, "void QueueProxyActivation("));
        Assert.Contains("ReclaimForegroundFromProxy();", SourceText.Body(src, "void ScheduleForegroundHandoff("));
        Assert.Contains("TaskbarTabsRule.ShouldMinimizeMainOnProxyClose(msg)", wndProc);
        Assert.Contains("_views.CloseView(_owner);", wndProc);
        Assert.Contains("WndProcFailures.Log(\"taskbar tab\", msg, ex);", wndProc);

        var dispose = SourceText.Body(src, "public void Dispose()");
        RestoreListedTests.InOrder(dispose,
            "_retryTimer.Stop();",
            "_views.Views.CollectionChanged -= OnViewsChanged;",
            "_owner.TaskbarCreated -= OnTaskbarCreated;",
            "_owner.TaskbarButtonCreated -= OnTaskbarButtonCreated;",
            "_owner.Closed -= OnOwnerClosed;",
            "_coordinator.Dispose();");
        Assert.Contains("Marshal.ReleaseComObject(_taskbar);", src);
    }

    [Fact]
    public void ViewWindow_Thumbnail_and_NewWindows_wire_privacy_serialization_and_proxy_recognition()
    {
        var vw = SourceText.Read("ViewWindow.xaml.cs");
        Assert.Contains("internal bool HasTaskbarTabs => _taskbarTabs?.HasTabs == true;", vw);
        Assert.Contains("internal bool OwnsTaskbarProxy(IntPtr hwnd) => _taskbarTabs?.OwnsProxy(hwnd) == true;", vw);
        Assert.Contains("internal Workspace? TaskbarProxyView(IntPtr hwnd) => _taskbarTabs?.WorkspaceForProxy(hwnd);", vw);
        Assert.Contains("internal void InvalidateTaskbarView(Workspace ws) => _taskbarTabs?.InvalidateView(ws);", vw);

        var ownsFg = SourceText.Body(vw, "internal bool? OwnsForeground()");
        Assert.Contains("OwnsTaskbarProxy(h)", ownsFg);

        var onSource = SourceText.Body(vw, "protected override void OnSourceInitialized(EventArgs e)");
        RestoreListedTests.InOrder(onSource,
            "InitThumbnails();",
            "if (Shared) _taskbarTabs = new TaskbarTabs(this, _views, _hwnd);");

        var switchTo = SourceText.Body(vw, "public void SwitchTo(Workspace next, string? cause = null)");
        RestoreListedTests.InOrder(switchTo,
            "CancelSettledPreview();",
            "_views.CaptureLeaving(old);",
            "CacheViewPreview(old);",
            "InvalidatePreviews();",
            "_taskbarTabs?.SetActive(_ws);",
            "ScheduleSettledPreview();");

        var unbind = SourceText.Body(vw, "public void Unbind()");
        Assert.Contains("CancelSettledPreview();", unbind);
        Assert.Contains("_taskbarTabs?.SetActive(null);", unbind);

        var vm = SourceText.Read("ViewManager.cs");
        var winEvt = SourceText.Body(vm, "void HandleWinEvent(");
        RestoreListedTests.InOrder(winEvt,
            "case Native.EVENT_SYSTEM_FOREGROUND:",
            "_main?.TaskbarProxyView(hwnd) is { } proxyWs",
            "if (Native.GetForegroundWindow() != hwnd) return;",
            "_main.ReclaimForegroundFromProxy();",
            "_main.ActivateTaskbarProxy(hwnd, \"taskbar tab foreground\")");
        Assert.DoesNotContain("_main.View != proxyWs || !((IViewHost)_main).IsShown", winEvt);

        var prepare = SourceText.Body(vw, "internal void PrepareForSwitch()");
        Assert.Contains("OwnsTaskbarProxy(Native.GetForegroundWindow())", prepare);

        var activateTab = SourceText.Body(vw, "void Activate(TabBase tab)");
        RestoreListedTests.InOrder(activateTab,
            "if (was != tab && _ws != null)",
            "ForgetViewPreview(_ws.Id);",
            "ScheduleSettledPreview();",
            "InvalidatePreviews();");

        var overview = SourceText.Read("ViewManager.Overview.cs");
        Assert.Contains("LastSeen.Captured += OnLastSeenCaptured;", overview);
        Assert.Contains("_main?.InvalidateTaskbarView(ws);", overview);

        var lastSeenSrc = SourceText.Read("LastSeen.cs");
        Assert.Contains("public static event Action<IntPtr>? Captured;", lastSeenSrc);
        Assert.Contains("Captured?.Invoke(hwnd);", lastSeenSrc);
        Assert.Contains("_throttle.RecordFailure(hwnd, Environment.TickCount64);", lastSeenSrc);

        var newWin = SourceText.Read("ViewManager.NewWindows.cs");
        var hostIn = SourceText.Body(newWin, "ViewWindow? HostIn(");
        Assert.Contains("main.OwnsTaskbarProxy", hostIn);

        var thumb = SourceText.Read("ViewWindow.Thumbnail.cs");
        var init = SourceText.Body(thumb, "void InitThumbnails()");
        Assert.Contains("Settings.Current.HandsOffApps.Changed += OnHandsOffChanged;", init);
        Assert.Contains("Settings.Current.HandsOffApps.Changed -= OnHandsOffChanged;", init);
        Assert.Contains("NotifyCollectionChangedAction.Reset", init);
        Assert.Contains("_settlePreviewTimer.Tick +=", init);
        Assert.Contains("_settlePreviewTimer.Stop();", init);

        var hasComposed = SourceText.Body(thumb, "bool HasComposedContent()");
        Assert.Contains("shown.Any(s => _frames.ContainsKey(s.Tab))", hasComposed);
        Assert.Contains("WindowTab or WebTab", hasComposed);
        Assert.DoesNotContain("_frames.Count > 0", hasComposed);

        var renderInactive = SourceText.Body(thumb, "BitmapSource RenderInactiveViewBitmap(");
        RestoreListedTests.InOrder(renderInactive,
            "_viewPreviews.TryGetValue(ws.Id, out var cached)",
            "if (HasHandsOffTab(ws))",
            "_viewPreviews.Remove(ws.Id);",
            "CachedLastSeenFor(ws)");

        var sendPreviews = SourceText.Body(thumb, "async Task SendPreviews()");
        Assert.Contains("_proxyThumbWanted", sendPreviews);
        Assert.Contains("_proxyPeekWanted", sendPreviews);
        Assert.Contains("RenderInactiveViewBitmap(pt.Ws, pt.W, pt.H, allowUpscale: false)", sendPreviews);
        Assert.Contains("_viewPreviews[pt.Ws.Id] = composed;", sendPreviews);

        var sendThumb = SourceText.Body(thumb, "internal void SendViewThumbnail(");
        Assert.Contains("if (!_previewBusy) _ = SendPreviews();", sendThumb);
        Assert.DoesNotContain("_viewPreviews[ws.Id]", sendThumb);

        var sendPeek = SourceText.Body(thumb, "internal void SendViewLivePreview(");
        Assert.Contains("TryRenderInactiveLivePreview(ws, maxW, maxH)", sendPeek);
        Assert.DoesNotContain("RenderFallbackViewCard(", sendPeek);
        Assert.DoesNotContain("allowUpscale: true", sendPeek);

        var tryPeek = SourceText.Body(thumb, "BitmapSource? TryRenderInactiveLivePreview(");
        Assert.Contains("allowUpscale: false", tryPeek);
        Assert.DoesNotContain("RenderFallbackViewCard(", tryPeek);

        var lastSeen = SourceText.Body(thumb, "static BitmapSource? CachedLastSeenFor(");
        RestoreListedTests.InOrder(lastSeen,
            "OverviewRules.Preview(facts, Settings.Current.HandsOffApps) != Preview.LastSeen",
            "LastSeen.Of(tab)");

        var models = SourceText.Read("Models.cs");
        Assert.Contains("public bool PoppedOut { get => _poppedOut; set { if (_poppedOut == value) return; _poppedOut = value; OnChanged(); } }", models);
    }

    [Fact]
    public void Coordinator_ActivateGeneration_increments_on_live_RequestActivate_only()
    {
        var backend = new FakeBackend();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var coord = new TaskbarTabsCoordinator(backend, a);
        coord.OnTaskbarButtonCreated([a, b], true, true);
        Assert.Equal(0, coord.ActivateGeneration);

        coord.RequestActivate(a, new IntPtr(0x9999), _ => { }); // stale/unknown hwnd
        Assert.Equal(0, coord.ActivateGeneration);

        var opened = new List<Guid>();
        coord.RequestActivate(b, coord.Proxies[b], id => opened.Add(id));
        Assert.Equal(1, coord.ActivateGeneration);
        Assert.Equal([b], opened);
    }
}
