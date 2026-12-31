using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

public class GlobalPinTests
{
    static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    static readonly XName TabIndex = XName.Get("KeyboardNavigation.TabIndex");

    sealed class LenientBoolConverter : JsonConverter<bool?>
    {
        public override bool? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            try { return doc.RootElement.Deserialize<bool?>(); }
            catch (JsonException) { return default; }
        }

        public override void Write(Utf8JsonWriter writer, bool? value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value);
    }

    sealed record SavedTabShape(
        string Kind,
        string? Title = null,
        [property: JsonConverter(typeof(LenientBoolConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        bool? GlobalPin = null);

    [Fact]
    public void Persistence_round_trips_true_omits_false_and_tolerates_malformed_json()
    {
        Assert.Equal(true, GlobalPinRules.SaveFlag(true));
        Assert.Null(GlobalPinRules.SaveFlag(false));
        Assert.True(GlobalPinRules.LoadFlag(true));
        Assert.False(GlobalPinRules.LoadFlag(false));
        Assert.False(GlobalPinRules.LoadFlag(null));

        var pinnedJson = JsonSerializer.Serialize(new SavedTabShape("web", "Slack", GlobalPinRules.SaveFlag(true)));
        Assert.Contains("\"GlobalPin\":true", pinnedJson);
        Assert.True(GlobalPinRules.LoadFlag(JsonSerializer.Deserialize<SavedTabShape>(pinnedJson)!.GlobalPin));

        var unpinnedJson = JsonSerializer.Serialize(new SavedTabShape("web", "Docs", GlobalPinRules.SaveFlag(false)));
        Assert.DoesNotContain("GlobalPin", unpinnedJson);
        Assert.False(GlobalPinRules.LoadFlag(JsonSerializer.Deserialize<SavedTabShape>(unpinnedJson)!.GlobalPin));

        // Legacy file without GlobalPin and hand-edited malformed GlobalPin values default cleanly to false.
        Assert.False(GlobalPinRules.LoadFlag(JsonSerializer.Deserialize<SavedTabShape>("""{"Kind":"web","Title":"Old"}""")!.GlobalPin));
        Assert.False(GlobalPinRules.LoadFlag(JsonSerializer.Deserialize<SavedTabShape>("""{"Kind":"web","GlobalPin":"yes"}""")!.GlobalPin));
        Assert.False(GlobalPinRules.LoadFlag(JsonSerializer.Deserialize<SavedTabShape>("""{"Kind":"web","GlobalPin":123}""")!.GlobalPin));
        Assert.False(GlobalPinRules.LoadFlag(JsonSerializer.Deserialize<SavedTabShape>("""{"Kind":"web","GlobalPin":{}}""")!.GlobalPin));
    }

    [Fact]
    public void Cap_enforcement_allows_up_to_six_and_trims_excess_in_order()
    {
        Assert.Equal(6, GlobalPinRules.MaxPins);
        for (var i = 0; i < 6; i++) Assert.True(GlobalPinRules.CanPin(i, alreadyPinned: false));
        Assert.False(GlobalPinRules.CanPin(6, alreadyPinned: false));
        Assert.False(GlobalPinRules.CanPin(7, alreadyPinned: false));
        // Already-pinned tabs remain actionable (so they can be unpinned) even at or above cap.
        Assert.True(GlobalPinRules.CanPin(6, alreadyPinned: true));
        Assert.True(GlobalPinRules.CanPin(8, alreadyPinned: true));

        // EnforceCap keeps first 6 pinned tabs and clears extras in order.
        var items = Enumerable.Range(0, 10).Select(i => new PinItem(i, Pinned: i != 2 && i != 5)).ToList(); // 8 pinned
        var trimmed = GlobalPinRules.EnforceCap(items, x => x.Pinned, (x, v) => x.Pinned = v);
        Assert.Equal(2, trimmed);
        Assert.Equal(6, items.Count(x => x.Pinned));
        Assert.Equal([0, 1, 3, 4, 6, 7], items.Where(x => x.Pinned).Select(x => x.Id).ToArray());
        Assert.False(items[8].Pinned);
        Assert.False(items[9].Pinned);

        // Second pass is a no-op.
        Assert.Equal(0, GlobalPinRules.EnforceCap(items, x => x.Pinned, (x, v) => x.Pinned = v));
        // Negative max clamps safely to 0.
        Assert.Equal(6, GlobalPinRules.EnforceCap(items, x => x.Pinned, (x, v) => x.Pinned = v, max: -1));
        Assert.All(items, x => Assert.False(x.Pinned));
    }

    sealed class PinItem(int id, bool Pinned)
    {
        public int Id { get; } = id;
        public bool Pinned { get; set; } = Pinned;
    }

    [Theory]
    [InlineData(true, true, true, GlobalPinAction.GoBack)]
    [InlineData(true, true, false, GlobalPinAction.Jump)]
    [InlineData(true, false, true, GlobalPinAction.Jump)]
    [InlineData(false, true, true, GlobalPinAction.Jump)]
    [InlineData(false, false, false, GlobalPinAction.Jump)]
    public void ChooseClickAction_toggles_back_only_when_active_in_showing_view_can_go_back_and_toggle_allowed(
        bool isActiveInShowingView, bool canGoBack, bool allowToggleBack, GlobalPinAction expected) =>
        Assert.Equal(expected, GlobalPinRules.ChooseClickAction(isActiveInShowingView, canGoBack, allowToggleBack));

    [Theory]
    [InlineData(double.NaN, 6, 6)]
    [InlineData(180, 6, 6)]
    [InlineData(150, 6, 4)]
    [InlineData(150, 5, 5)]
    [InlineData(120, 6, 3)]
    [InlineData(90, 6, 2)]
    [InlineData(60, 6, 1)]
    [InlineData(30, 6, 0)]
    [InlineData(0, 6, 0)]
    [InlineData(0, 1, 1)]
    [InlineData(180, 0, 0)]
    [InlineData(180, 10, 6)]
    public void VisiblePinCount_adapts_to_available_width_and_never_wastes_a_slot_on_plus_one(double availableWidth, int pinCount, int expected)
    {
        Assert.Equal(expected, GlobalPinRules.VisiblePinCount(availableWidth, pinCount));
        if (pinCount is >= 1 and <= GlobalPinRules.MaxPins)
            Assert.NotEqual(1, pinCount - expected);
    }

    [Theory]
    [InlineData(double.NaN, true, 180, 180)]
    [InlineData(120, true, 180, 180)]
    [InlineData(30, true, 180, 180)]
    [InlineData(0, true, 180, 150)]
    [InlineData(-40, true, 180, 110)]
    [InlineData(-150, true, 180, 64)]
    [InlineData(double.NaN, false, 180, 180)]
    [InlineData(20, false, 180, 180)]
    [InlineData(0, false, 180, 180)]
    [InlineData(-30, false, 180, 150)]
    [InlineData(-80, false, 180, 100)]
    [InlineData(-116, false, 180, 64)]
    [InlineData(-249, false, 180, 64)]
    // 3 emails (96 DIPs natural width): shrinks from 96 -> 66 at 30-DIP deficit and clamps at 64.
    [InlineData(30, true, 96, 180)]
    [InlineData(0, true, 96, 66)]
    [InlineData(-30, false, 96, 66)]
    [InlineData(-50, false, 96, 64)]
    // 1-2 emails (<= 64 DIPs natural width): left untouched.
    [InlineData(-50, true, 32, 180)]
    [InlineData(-50, false, 64, 180)]
    public void EmailStripMaxWidth_clamps_smoothly_with_and_without_pins(double availableWidth, bool hasPins, double baseMaxWidth, double expected) =>
        Assert.Equal(expected, GlobalPinRules.EmailStripMaxWidth(availableWidth, hasPins, baseMaxWidth));

    [Fact]
    public void IsPinActive_and_MergeOrdered_handle_popped_emails_closed_tabs_launchpad_and_history_current()
    {
        // Docked tab active & matching TabHistory.Current -> active; history mismatch (multi-window or floating popup focused) -> inactive.
        Assert.True(GlobalPinRules.IsPinActive(true, false, true, false, false, false, false, true, true, true));
        Assert.False(GlobalPinRules.IsPinActive(true, false, true, false, false, false, false, true, true, false));
        // Startup (no history yet) highlights active docked tab; ClosedTab and Launchpad-covered docked tab are never active.
        Assert.True(GlobalPinRules.IsPinActive(true, false, true, false, false, false, false, true, false, false));
        Assert.False(GlobalPinRules.IsPinActive(true, false, true, isClosedTab: true, false, false, false, true, true, true));
        Assert.False(GlobalPinRules.IsPinActive(true, false, true, false, isLaunchpadOpen: true, false, false, true, true, true));
        // Floating popup active only when visible and matching history current (works even if empty-view Launchpad is visible behind it).
        Assert.True(GlobalPinRules.IsPinActive(true, false, true, false, isLaunchpadOpen: true, isPoppedOut: true, isPoppedVisible: true, false, true, true));
        Assert.False(GlobalPinRules.IsPinActive(true, false, true, false, false, isPoppedOut: true, isPoppedVisible: false, false, true, true));
        Assert.False(GlobalPinRules.IsPinActive(true, false, true, false, false, isPoppedOut: true, isPoppedVisible: true, false, true, false));
        // Hidden/minimized host or ShowAll -> inactive.
        Assert.False(GlobalPinRules.IsPinActive(false, false, true, false, false, false, false, true, true, true));
        Assert.False(GlobalPinRules.IsPinActive(true, showingAll: true, true, false, false, false, false, true, true, true));
        Assert.False(GlobalPinRules.IsPinActive(true, false, hostShown: false, false, false, false, false, true, true, true));

        // MergeOrdered preserves PillTabs order and appends omitted tabs (e.g. popped-out emails) without duplicates.
        Assert.Equal(["t1", "t2", "email1", "email2"], GlobalPinRules.MergeOrdered(["t1", "t2"], ["email1", "t1", "email2", "t2"]));
    }

    [Fact]
    public void Tooltip_and_menu_text_format_all_states_cleanly()
    {
        Assert.Equal("Pin across all views", GlobalPinRules.PinMenuText(false));
        Assert.Equal("Unpin from all views", GlobalPinRules.PinMenuText(true));
        Assert.Equal("Up to 6 tabs can be pinned across all views", GlobalPinRules.CapTooltip);

        Assert.Equal("Slack · Comms", GlobalPinRules.Tooltip("Slack", "Comms", willToggleBack: false));
        Assert.Equal("Slack · Comms · Click again to go back", GlobalPinRules.Tooltip("Slack", "Comms", willToggleBack: true));
        Assert.Equal("(untitled) · Work", GlobalPinRules.Tooltip("  ", "Work", willToggleBack: false));
        Assert.Equal("Calendar · Click again to go back", GlobalPinRules.Tooltip("Calendar", null, willToggleBack: true));
        Assert.Equal("(untitled)", GlobalPinRules.Tooltip(null, "", willToggleBack: false));
    }

    [Fact]
    public void Model_persistence_restore_menu_caption_and_cleanup_wiring_are_intact()
    {
        var models = Read("Models.cs");
        Assert.Contains("public bool GlobalPin { get => _globalPin;", models);
        Assert.Contains("fresh.GlobalPin |= old.GlobalPin;", models);

        var closed = Read("ClosedTab.cs");
        var pinField = closed.Split('\n').Single(l => l.Contains("bool? GlobalPin = null"));
        Assert.Contains("JsonConverter(typeof(Store.Lenient<bool?>))", pinField);
        Assert.Contains("JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)", pinField);
        Assert.Contains("GlobalPin = GlobalPinRules.SaveFlag(t.GlobalPin)", closed);
        Assert.Contains("if (tab != null && GlobalPinRules.LoadFlag(GlobalPin)) tab.GlobalPin = true;", closed);

        var restore = Read("ViewManager.Restore.cs");
        var joinAt = Body(restore, "void JoinAt(");
        Assert.Contains("if (was == null) f.Tab.TabId = tab.TabId;", joinAt);
        Assert.Contains("if (tab.GlobalPin) f.Tab.GlobalPin = true;", joinAt);
        Assert.Contains("if (f.Tab.GlobalPin) NotifyGlobalPinsChanged();", joinAt);
        Assert.Contains("internal void EnforceGlobalPinCap(Workspace? trimLast = null)", restore);
        Assert.Contains("views.SelectMany(OrderedViewTabs)", Body(restore, "internal void EnforceGlobalPinCap("));

        var outlook = Read("ViewManager.Outlook.cs");
        Assert.Contains("known.Tab.GlobalPin = true;", outlook);
        Assert.DoesNotContain("known.Tab.TabId = replaceClosed.TabId;", outlook);
        Assert.Contains("if (replaceClosed.GlobalPin) found.Tab.GlobalPin = true;", outlook);
        Assert.Contains("if (known.Tab.GlobalPin) NotifyGlobalPinsChanged();", outlook);
        Assert.Contains("if (found.Tab.GlobalPin) NotifyGlobalPinsChanged();", outlook);

        var vm = Read("ViewManager.cs");
        Assert.Contains("using (_tabHistory.BeginNavigating())\n                    if (wasShown) w.PrepareForSwitch();", vm);
        Assert.Contains("EnforceGlobalPinCap();", Body(vm, "public void Start("));
        Assert.Contains("EnforceGlobalPinCap(trimLast: ws);", Body(vm, "void Restore("));
        Assert.Contains("w.Tabs.CollectionChanged += ViewTabsChanged;", vm);
        Assert.Contains("w.Tabs.CollectionChanged -= ViewTabsChanged;", vm);

        var ga = Read("ViewManager.GettingAround.cs");
        Assert.Contains("public event Action? GlobalPinsChanged;", ga);
        Assert.Contains("OrderedViewTabs(ws)", Body(ga, "public IReadOnlyList<(Workspace View, TabBase Tab)> GlobalPinnedTabs()"));
        var isActive = Body(ga, "internal bool IsGlobalPinActive(");
        Assert.Contains("GlobalPinRules.IsPinActive(", isActive);
        Assert.Contains("!pop.GivenBack", isActive);
        Assert.Contains("Settings.Current.HandsOffApps.MatchesOrUnknown(pop.ExeFile)", isActive);
        Assert.Contains("Native.GetPid(pop.Hwnd)", isActive);
        Assert.Contains("pid == pop.Saved.Pid", isActive);
        Assert.Contains("HandsOff.LookPid(pid, pop.Saved.Pid) == ZSeen.Fine", isActive);
        Assert.True(isActive.IndexOf("HandsOff.LookPid(pid, pop.Saved.Pid) == ZSeen.Fine", StringComparison.Ordinal)
            < isActive.IndexOf("Native.IsWindow(pop.Hwnd)", StringComparison.Ordinal));
        Assert.Contains("public bool SetGlobalPin(Workspace ws, TabBase tab, bool pin)", ga);
        Assert.Contains("public void ClickGlobalPin(Workspace ws, TabBase tab, bool allowToggleBack = true)", ga);
        Assert.Contains("PickTab(ws, tab, \"global pin\")", Body(ga, "public void ClickGlobalPin("));
        Assert.Contains("GoBack();", Body(ga, "public void ClickGlobalPin("));

        var xaml = XDocument.Parse(Read("ViewWindow.xaml")).Root!;
        var strip = xaml.Descendants().Single(e => (string?)e.Attribute(X + "Name") == "GlobalPinsStrip");
        Assert.Equal("Collapsed", (string?)strip.Attribute("Visibility"));
        Assert.Equal("Left", (string?)strip.Parent?.Attribute("DockPanel.Dock"));
        Assert.Null(strip.Attribute(TabIndex));
        Assert.DoesNotContain(strip.Descendants(), e => e.Attribute(TabIndex) != null);

        var vw = Read("ViewWindow.xaml.cs");
        Assert.Contains("InitGlobalPins();", vw);
        Assert.Contains("internal bool IsLaunchpadOpen =>", vw);
        Assert.Contains("SyncGlobalPinVisuals();", Body(vw, "void UpdateEmpty()"));
        Assert.Contains("SyncGlobalPinVisuals();", Body(Read("ViewWindow.PaneStrips.cs"), "void ShowNothing()"));
        var tabMenu = Body(vw, "void TabMenu(");
        Assert.Contains("GlobalPinRules.PinMenuText(tab.GlobalPin)", tabMenu);
        Assert.Contains("ToolTipService.SetShowOnDisabled(pinItem, true);", tabMenu);
        var suppress = Body(vw, "bool SuppressVisitOnActivate(");
        Assert.Contains("OverviewWindow.Current is { Leaving: true }", suppress);
        Assert.DoesNotContain("GetCursorPos", suppress);

        var caption = Read("ViewWindow.Caption.cs");
        var captionMsg = Body(caption, "bool CaptionMessage(");
        Assert.Contains("_wasForegroundBeforeClick = OwnsForeground() == true;", captionMsg);
        Assert.Contains("Contains(GlobalPinsStrip, mp.X, mp.Y)", captionMsg);
        Assert.Contains("_mouseActivatePending = onPins && mouseMsg is WM_LBUTTONDOWN or WM_LBUTTONDBLCLK;", captionMsg);
        Assert.Contains("_stripPills.Any(p => p.View != _ws && Contains(p.Pill, mp.X, mp.Y))", captionMsg);
        Assert.Contains("Contains(GlobalPinsStrip, x, y)", Body(caption, "bool IsCaption("));

        var gp = Read("ViewWindow.GlobalPins.cs");
        Assert.DoesNotContain("WindowIcon(", gp);
        Assert.DoesNotContain("E8A7", gp, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Focusable = false, IsTabStop = false", gp);
        Assert.Contains("Panel.BackgroundProperty, Brushes.Transparent", gp);
        Assert.Contains("!SystemParameters.HighContrast ? 0.6 : 1.0", gp);
        Assert.Contains("GlobalPinRules.VisiblePinCount(avail, pinned.Count)", gp);
        Assert.Contains("ViewStripRules.BaseChromeWidth + ViewStripRules.MinTopSlotWidth", Body(gp, "double AvailableGlobalPinWidth()"));
        var refreshPins = Body(gp, "void RefreshGlobalPins(");
        Assert.Contains("EmailTabs.MaxWidth = GlobalPinRules.EmailStripMaxWidth(avail, hasPins: pinned.Count > 0, baseMaxWidth: EmailNaturalWidth());", refreshPins);
        Assert.True(refreshPins.IndexOf("EmailTabs.MaxWidth = GlobalPinRules.EmailStripMaxWidth(avail, hasPins: pinned.Count > 0, baseMaxWidth: EmailNaturalWidth());", StringComparison.Ordinal)
            < refreshPins.IndexOf("if (pinned.Count == 0)", StringComparison.Ordinal));
        Assert.Contains("GlobalPinRules.EmailStripMaxWidth(avail, hasPins: hasPins, baseMaxWidth: EmailNaturalWidth())", Body(gp, "void RefreshGlobalPinsIfBudgetChanged()"));
        Assert.Contains("BuildGlobalPinOverflowButton(", gp);
        Assert.Contains("_pinOverflowClosedAt", gp);
        Assert.Contains("SyncGlobalPinOverflowVisual();", Body(gp, "void SyncGlobalPinVisuals("));
        Assert.Contains("var ownsFg = OwnsForeground() == true;", Body(gp, "void SyncGlobalPinVisuals("));
        Assert.Contains("allowToggleBack: ws == _ws && wasFg", gp);
        Assert.Contains("_views.GlobalPinsChanged -= ScheduleGlobalPinsRefresh;", gp);
        Assert.Contains("_views.HistoryChanged -= SyncGlobalPinVisuals;", gp);
        Assert.Contains("_views.ShowingAllChanged -= SyncGlobalPinVisuals;", gp);
        Assert.Contains("SizeChanged -= OnGlobalPinsSizeChanged;", gp);
        Assert.Contains("t.PropertyChanged -= GlobalPinTab_PropertyChanged;", gp);
        Assert.Contains("if (_closed) return;", Body(gp, "void RefreshGlobalPins("));
        Assert.Contains("if (!_closed) RefreshGlobalPins();", Body(gp, "void ScheduleGlobalPinsRefresh("));
    }
}
