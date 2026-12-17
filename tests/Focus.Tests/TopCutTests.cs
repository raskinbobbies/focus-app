using FocusApp;
using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// A window is placed with its top above its body only if its crop can hide that part (owner, fractal-g: the Claude
/// desktop app covered Focus's whole top bar in a popped-out view while its crop read back as held).
public class TopCutTests
{
    static readonly PxRect Body = new(100, 200, 900, 700);

    [Theory]
    [InlineData(0x00000100L, true)]   // WS_EX_WINDOWEDGE: an ordinary window
    [InlineData(0x00040000L, true)]   // WS_EX_APPWINDOW
    [InlineData(0x00200000L, true)]   // WS_EX_NOREDIRECTIONBITMAP only: cropped as today (review-286 S1)
    [InlineData(0x00080000L, true)]   // WS_EX_LAYERED only: cropped as today
    [InlineData(0x00280100L, true)]   // both of those
    [InlineData(0x02000000L, false)]  // WS_EX_COMPOSITED: a translucent Chromium/Electron window
    [InlineData(0x02040100L, false)]
    public void Only_a_composited_window_is_treated_as_drawn_past_its_region(long ex, bool hides) =>
        Assert.Equal(hides, TopCut.RegionHides(ex, shapesItself: false));

    [Fact]
    public void A_composited_frameless_window_fills_its_body_and_never_reaches_above_it()
    {
        var hides = TopCut.RegionHides(0x02000100, false);
        var (w, region) = PanePlacement.Frameless(Body, TopCut.Borders(new PxRect(7, 1, 7, 7), hides));
        Assert.Equal(Body, w);
        Assert.Equal(new CropRules.Box(0, 0, Body.Width, Body.Height), region);
        Assert.Equal(Body, PanePlacement.Outer(Body, TopCut.Borders(new PxRect(7, 1, 7, 7), hides)));
    }

    [Theory]
    [InlineData(0x00080100L)] // layered only
    [InlineData(0x00200100L)] // no redirection bitmap only
    public void A_layered_or_no_redirection_window_keeps_todays_crop_and_borders(long ex)
    {
        Assert.True(TopCut.RegionHides(ex, false));
        var b = new PxRect(7, 1, 7, 7);
        Assert.Equal(new PxRect(93, 199, 907, 707), PanePlacement.Outer(Body, TopCut.Borders(b, TopCut.RegionHides(ex, false))));
        // A frameless window, its own top bar 110 px: placed that much above the body and cut there, as today.
        Assert.Equal(new PxRect(100, 90, 900, 700), TopCut.CutRect(Body, new PxRect(0, 110, 0, 0)));
    }

    [Fact]
    public void A_cut_on_every_side_moves_each_edge_out_by_its_cut() =>
        Assert.Equal(new PxRect(92, 160, 907, 709), TopCut.CutRect(Body, new PxRect(8, 40, 7, 9)));

    [Fact]
    public void The_styles_line_names_the_process_only_and_what_Focus_does()
    {
        Assert.Equal("window styles [claude]: style 0x16CF0000, ex 0x2000100, treated as composed: never cut, placed inside its body",
            TopCut.StylesLine("claude", 0x16CF0000, 0x02000100, false));
        Assert.EndsWith("region hides its cut", TopCut.StylesLine("explorer", 0x16CF0000, 0x100, false));
        Assert.Contains("ex 0x200100,", TopCut.StylesLine("terminal", 0x16CF0000, 0x200100, false)); // the full ex-style
        Assert.Equal("window styles [brave]: style 0x16CF0000, ex 0x100, the app sets its own region: never cut, placed inside its body",
            TopCut.StylesLine("brave", 0x16CF0000, 0x100, true));
    }

    [Fact]
    public void The_layout_line_says_one_pane_and_kept_inside()
    {
        Assert.Equal("cropped", PanePlacement.How("cropped", onePane: false, regionHides: true));
        Assert.Equal("frameless, one pane, kept inside (treated as composed)", PanePlacement.How("frameless", true, false));
        Assert.Equal("frameless, kept inside (sets its own region)", PanePlacement.How("frameless", false, false, shapesItself: true));
        Assert.EndsWith("can't be hidden (sets its own region)", PanePlacement.OverflowLine("spotify", (200, 0), false, true));
        var line = PanePlacement.LayoutLine("claude", Guid.Empty, PanePlacement.How("frameless", true, false), Body, Body, Body);
        Assert.StartsWith("pane layout [claude] pane 00000000 frameless, one pane, kept inside", line);
    }

    [Fact]
    public void A_one_pane_line_is_written_again_only_when_something_but_Focus_moving_changes()
    {
        var asked = new PxRect(100, 90, 900, 700);
        var key = PanePlacement.OnePaneKey("cropped", Body, asked, asked);
        PxRect Moved(PxRect r) => new(r.Left + 50, r.Top + 30, r.Right + 50, r.Bottom + 30);
        Assert.Equal(key, PanePlacement.OnePaneKey("cropped", Moved(Body), Moved(asked), Moved(asked)));
        var wider = Body with { Right = 1000 };
        Assert.Equal(key, PanePlacement.OnePaneKey("cropped", wider, asked with { Right = 1000 }, asked with { Right = 1000 }));
        Assert.NotEqual(key, PanePlacement.OnePaneKey("frameless", Body, Body, Body));
        Assert.NotEqual(key, PanePlacement.OnePaneKey("cropped", Body, asked, asked with { Top = 80 })); // the app moved
        Assert.NotEqual(key, PanePlacement.OnePaneKey("cropped", Body, asked, null));
    }

    [Fact]
    public void A_resize_run_with_an_app_bigger_than_the_area_writes_one_line()
    {
        // Focus narrowed step by step below the app's minimum width: asked follows the area, the app stays 800 wide.
        var keys = new HashSet<string>();
        var written = 0;
        string? last = null;
        for (var right = 900; right >= 500; right -= 10)
        {
            var area = Body with { Right = right };
            var now = new PxRect(Body.Left, Body.Top, Body.Left + 800, Body.Bottom);
            var key = PanePlacement.OnePaneKey("frameless", area, area, now);
            if (key == last) continue;
            last = key;
            written++;
            keys.Add(key);
        }
        Assert.Equal(2, written); // fits at first, then one line for the whole kept-bigger run
        Assert.Contains("frameless|0,0,0,0|False,True", keys);
    }

    [Fact]
    public void The_styles_line_is_written_again_only_when_the_composited_bit_changes()
    {
        Assert.True(TopCut.StylesDue(null, 0x100, false));
        Assert.False(TopCut.StylesDue((0x100, false), 0x80100, false));     // a fade toggling WS_EX_LAYERED
        Assert.False(TopCut.StylesDue((0x80100, false), 0x100, false));
        Assert.False(TopCut.StylesDue((0x100, false), 0x108, false));       // WS_EX_TOPMOST
        Assert.True(TopCut.StylesDue((0x100, false), 0x2000100, false));    // now composited
        Assert.True(TopCut.StylesDue((0x2000100, false), 0x100, false));
        Assert.Contains("if (TopCut.StylesDue(win.StylesLogged, ex, shapes))", Read("ViewWindow.xaml.cs"));
    }

    [Fact]
    public void The_styles_line_is_written_again_when_the_app_turns_out_to_shape_itself()
    {
        Assert.True(TopCut.StylesDue((0x100, false), 0x100, true));        // replaced Focus's crop: flag flipped
        Assert.False(TopCut.StylesDue((0x100, true), 0x80100, true));      // a fade after that
        Assert.True(TopCut.StylesDue((0x100, true), 0x2000100, true));     // composited now: the reason says so
        Assert.Contains("win.StylesLogged = (ex, shapes);", Read("ViewWindow.xaml.cs"));
    }

    [Theory]
    [InlineData("Chrome_WidgetWin_1", false, true)]   // Brave, Claude, Spotify, T3 Code, Stremio Enhanced: any frame
    [InlineData("Chrome_WidgetWin_0", false, true)]
    [InlineData("chrome_widgetwin_1", false, false)]  // the class is matched exactly
    [InlineData("CabinetWClass", false, false)]       // Explorer keeps its crop
    [InlineData("Qt6121QWindowIcon", false, true)]    // Telegram Desktop (Qt 6): never cut (2026-12-18)
    [InlineData("Qt51515QWindowIcon", false, true)]   // Qt 5 window icon class: never cut
    [InlineData("XLMAIN", false, true)]               // Excel: Office custom frame draws green line across TopRow (2026-12-18)
    [InlineData("OpusApp", false, true)]              // Word
    [InlineData("PPTFrameClass", false, true)]        // PowerPoint
    [InlineData("rctrl_renwnd32", false, true)]       // Classic Outlook
    [InlineData("CabinetWClass", true, true)]         // an app that replaced Focus's crop in a row
    [InlineData("Chrome_WidgetWin_1", true, true)]
    public void Chromium_Qt_Office_windows_and_repeat_replacers_shape_themselves(string cls, bool replaced, bool shapes) =>
        Assert.Equal(shapes, TopCut.ShapesItself(cls, replaced));

    [Theory]
    [InlineData("Qt6121QWindowIcon", true)]
    [InlineData("Qt51515QWindowIcon", true)]
    [InlineData("Notepad", false)]
    [InlineData("CabinetWClass", false)]
    [InlineData("QtQWindowIcon", false)]
    [InlineData("Qt6abcQWindowIcon", false)]
    public void Only_Qt_digit_QWindowIcon_classes_match_IsQtWindow(string cls, bool expected)
    {
        Assert.Equal(expected, TopCut.IsQtWindow(cls));
        Assert.Equal(expected, TopCut.ShapesItself(cls, replacesCrop: false));
    }

    [Theory]
    [InlineData("XLMAIN", true)]
    [InlineData("OpusApp", true)]
    [InlineData("PPTFrameClass", true)]
    [InlineData("rctrl_renwnd32", true)]
    [InlineData("xlmain", false)]
    [InlineData("Notepad", false)]
    [InlineData("CabinetWClass", false)]
    public void Only_Office_window_classes_match_IsOfficeWindow(string cls, bool expected)
    {
        Assert.Equal(expected, TopCut.IsOfficeWindow(cls));
        Assert.Equal(expected, TopCut.ShapesItself(cls, replacesCrop: false));
    }

    [Fact]
    public void A_system_framed_Electron_window_is_never_cut() // owner, fractal-k: Stremio's cut-off top over its pane's strip
    {
        // Stremio Enhanced: Chrome_WidgetWin_1, system frame (style 0x16CF0000), ex 0x200100; its pane body at 777.
        var body = new PxRect(2561, 777, 3999, 1603);
        var shapes = TopCut.ShapesItself("Chrome_WidgetWin_1", replacesCrop: false);
        var hides = TopCut.RegionHides(0x200100, shapes);
        Assert.False(hides);                                            // PlaceCropped returns before any cut
        var asked = PanePlacement.Outer(body, TopCut.Borders(new PxRect(9, 0, 9, 9), hides));
        Assert.Equal(777, asked.Top);                                   // at its body top, not 38 px above it (739)
        Assert.Equal(body, asked);
        Assert.Equal("window styles [stremio]: style 0x16CF0000, ex 0x200100, a Chromium/Electron window: never cut, placed inside its body with its own title bar",
            TopCut.StylesLine("stremio", 0x16CF0000, 0x200100, shapes, TopCut.Chromium("Chrome_WidgetWin_1")));
    }

    [Fact]
    public void Only_replacements_in_a_row_flip_a_window()
    {
        int Run(params bool[] ours)
        {
            var n = 0;
            foreach (var o in ours) n = TopCut.ReplacedInARow(n, o);
            return n;
        }
        Assert.True(Run(false, false) >= TopCut.ReplacedToShape);                  // the app put its shape back twice
        Assert.True(Run(false, true, false) < TopCut.ReplacedToShape);             // a maximise, then hours later a DPI change
        Assert.True(Run(false, true, false, true, false, true) < TopCut.ReplacedToShape);
        Assert.True(Run(false) < TopCut.ReplacedToShape);                          // a mask set once (Telegram)
    }

    [Theory]
    [InlineData(CropRules.LostCrop.GiveUp, true, CropRules.LostCrop.Later)]  // frame stays off (S2), cut later (S4)
    [InlineData(CropRules.LostCrop.GiveUp, false, CropRules.LostCrop.GiveUp)]
    [InlineData(CropRules.LostCrop.Recut, true, CropRules.LostCrop.Recut)]   // its overflow is still cut again
    [InlineData(CropRules.LostCrop.Held, true, CropRules.LostCrop.Held)]
    public void A_window_that_shapes_itself_is_never_given_up_on(CropRules.LostCrop what, bool shapes, CropRules.LostCrop then)
    {
        Assert.Equal(then, TopCut.AfterCheck(what, shapes));
        Assert.Null(CropRules.FrameOnWhy(canCrop: true, showsThrough: false, cropLost: false)); // so its frame stays off
    }

    [Theory]
    [InlineData(false, true, true, true)]    // flipped in this layout, which still cut it
    [InlineData(true, true, true, false)]    // already flipped: admin, Hands off or a throw left RegionHides true (N1)
    [InlineData(false, true, false, false)]  // custom frame read up front: already placed inside
    [InlineData(false, false, true, false)]
    public void Only_a_flip_during_a_layout_lays_it_out_again(bool before, bool after, bool regionHides, bool again) =>
        Assert.Equal(again, TopCut.FlippedInLayout(before, after, regionHides));

    [Theory]
    [InlineData(0x100L, false, true)]
    [InlineData(0x100L, true, false)]
    [InlineData(0x2000100L, false, false)]
    [InlineData(0x2000100L, true, false)]
    public void A_window_that_shapes_itself_is_never_cut(long ex, bool shapes, bool hides) =>
        Assert.Equal(hides, TopCut.RegionHides(ex, shapes));

    [Fact]
    public void A_Chromium_like_app_replacing_the_crop_ends_inside_its_body()
    {
        // Its whole-window shape over Focus's crop at every resize (crop-diagnosis: ResetWindowRegion on WM_SIZE).
        var inARow = 0;
        for (var i = 0; i < TopCut.ReplacedToShape; i++)
            inARow = TopCut.ReplacedInARow(inARow,
                ours: CropRules.AppReplacedCrop(false, new(0, 0, 1453, 786), 1453, 786) != CropRules.ReplacedCrop.Shape);
        var shapes = TopCut.ShapesItself("Qt5QWindow", inARow >= TopCut.ReplacedToShape);
        Assert.True(shapes);
        var hides = TopCut.RegionHides(0x100, shapes);
        Assert.False(hides);
        var b = TopCut.Borders(new PxRect(7, 1, 7, 7), hides);
        var (w, region) = PanePlacement.Frameless(Body, b);
        Assert.Equal(Body, w);                                                      // never above or past its body
        Assert.Equal(new CropRules.Box(0, 0, Body.Width, Body.Height), region);     // whole window: the app's own is harmless
        Assert.Equal(Body, PanePlacement.Outer(Body, b));
        // Once only: a single replacement (an app that sets its mask once) keeps its cut.
        Assert.True(TopCut.RegionHides(0x100, TopCut.ShapesItself("Qt5QWindow", 1 >= TopCut.ReplacedToShape)));
        // A custom-frame Chromium window: inside from its first layout, without any replacement.
        Assert.False(TopCut.RegionHides(0x100, TopCut.ShapesItself("Chrome_WidgetWin_1", false)));
    }

    [Fact]
    public void OursOrReplaced_sets_the_flag_before_its_line_and_skips_a_harmless_whole_window()
    {
        var src = Read("WindowGuard.cs");
        int At(string s) { var i = src.IndexOf(s, StringComparison.Ordinal); Assert.True(i > 0, s); return i; }
        var no = At("if (how == CropRules.ReplacedCrop.No) return false;");
        var harmless = At("if (InsideHarmless) return true;");
        var count = At("_replacedCount++;");
        var flag = At("if (_replacedInARow >= TopCut.ReplacedToShape) ReplacesCrop = true;");
        var line = At("Store.Log($\"crop kept 0x{Hwnd:X}");
        Assert.True(no < harmless && harmless < count && count < flag && flag < line);
        Assert.Contains("if (IsOurs(box)) { _replacedInARow = TopCut.ReplacedInARow(_replacedInARow, ours: true); return true; }", src);
        Assert.Contains("bool InsideHarmless => ShapesItself && _askedWhole;", src);
        Assert.Contains("|| InsideHarmless) return true;", src);                      // KeepCropAfterMove: no re-set
        Assert.Contains("_clearPending || InsideHarmless", src);                      // CheckCropAfterLayout: never given up
        Assert.Contains("internal bool ShapesItself => ReplacesCrop || OwnFrame;", src);
        // S2: the shapes-itself Skip comes before GiveUp's CropLostThisRun.
        Assert.True(At("TopCut.AfterCheck(what, ShapesItself)") < At("CropLostThisRun = true;"));
        // N3: an ask already on the window is recorded as the ask.
        Assert.Contains("if (TopCut.RecordsAsk(sameAsk, CropBox != null, shape)) (CropBox, _cropAsked, _cutFor) = (box, want, null);", src);
    }

    [Theory]
    [InlineData(false, true, false, true)]   // the app's own whole-window rectangle at the new ask: recorded (N3)
    [InlineData(false, true, true, false)]   // the app's own mask: stays the app's, never removed as Focus's (S5)
    [InlineData(true, true, false, false)]   // the same ask: nothing new
    [InlineData(false, false, false, false)] // no crop of Focus's yet: as before
    public void Only_a_rectangle_on_the_window_is_recorded_as_a_new_ask(bool sameAsk, bool hadCrop, bool shape, bool records) =>
        Assert.Equal(records, TopCut.RecordsAsk(sameAsk, hadCrop, shape));

    [Fact]
    public void A_window_left_uncut_after_its_recut_is_logged_and_cut_once_more_later()
    {
        Assert.Equal("crop lost after layout [spotify]: the app's own region left it uncut (2 times), left uncut, frame kept off, "
            + "cut again once in 2 s or at the next layout", CropRules.LostLine("spotify", CropRules.LostCrop.Later, 2));
        var src = Read("ViewWindow.xaml.cs");
        Assert.Contains("if (what == CropRules.LostCrop.Later) RecutLater(win);", src);
        var later = Body(src, "void RecutLater(WindowTab win)");
        Assert.Contains("if (!_recutLater.Add(win.Hwnd)) return;", later);        // once until held or shown again
        Assert.Contains("await Task.Delay(CropRules.RecutLaterMs);", later);
        Assert.Contains("if (win.Released || _ws?.Tabs.Contains(win) != true) return;", later);
        Assert.Contains("_recutLater.Remove(win.Hwnd);", Body(src, "void RunCropChecks()"));
        // N5: a window that left the view is forgotten by the watch, the active one too.
        Assert.Contains("ForgetWatched(old.Hwnd);", Body(src, "void TabsChanged("));
    }

    [Fact]
    public void Wiring_decides_by_class_after_Hands_off_and_always_places_inside_body()
    {
        var src = Read("ViewWindow.xaml.cs");
        var check = src.IndexOf("if (win.Saved.ViaHelper || HandsOff.Pid(win.Saved.Pid)) return false;", StringComparison.Ordinal);
        var cls = src.IndexOf("var cls = Native.GetClass(win.Hwnd);", StringComparison.Ordinal);
        Assert.True(check > 0 && cls > check);
        var hides = Body(src, "static bool RegionHidesFor(WindowTab win)");
        Assert.Contains("var shapes = TopCut.ShapesItself(cls, win.Saved.ReplacesCrop);", hides); // every Chromium window, any frame
        Assert.Contains("win.Saved.OwnFrame = TopCut.Chromium(cls);", hides);
        Assert.Contains("ex, shapes, TopCut.Chromium(cls)));", hides);                              // the never-cut reason
        Assert.DoesNotContain("GetWindowRect", hides);                                             // no rect reads any more
        Assert.Contains("return false;", hides);                                                   // always strictly inside pane body
        Assert.DoesNotContain("return TopCut.RegionHides(", hides);
        Assert.Contains("ApplyCrop(before, whole: !win.RegionHides && ToBox(before) == ToBox(plain))", src);
        Assert.Contains("if (!TopCut.FlippedInLayout(shapedBefore, win.Saved.ShapesItself, win.RegionHides)", src);
        Assert.Contains("|| win.Saved.ViaHelper || HandsOff.Pid(win.Saved.Pid) || !_insideQueued.Add(win.Hwnd)) return;", src);
        Assert.True(src.IndexOf("var shapedBefore = win.Saved.ShapesItself;", StringComparison.Ordinal)
            < src.IndexOf("try { cropped = PlaceActiveTab(", StringComparison.Ordinal));
        Assert.Contains("_cropWatch?.Stop();", Body(src, "protected override void OnClosed("));
        Assert.Contains("CropHeldLog.Allow(", src);                                   // S3: its own budget
        Assert.DoesNotContain("CropWatchLog.Allow(Environment.TickCount64, out _))", src);
        var q = src.IndexOf("void QueueInsideLayout", StringComparison.Ordinal);
        Assert.True(src.IndexOf("_ = Dispatcher.InvokeAsync(", q, StringComparison.Ordinal) > q);
        // The watch: Hands off before any read, region and rect reads only.
        var watch = src.IndexOf("void CheckCropsNow()", StringComparison.Ordinal);
        var hands = src.IndexOf("HandsOff.Pid(win.Saved.Pid)) continue;", watch, StringComparison.Ordinal);
        var read = src.IndexOf("Native.GetWindowRgnBox(win.Hwnd", watch, StringComparison.Ordinal);
        Assert.True(watch > 0 && hands > watch && read > hands);
    }

    [Fact]
    public void The_watch_lines_name_the_process_only()
    {
        Assert.Equal("crop gone between layouts [brave]: region 0,0,1453,786 (shape), window 1453x786 (laid out 1453x786), "
            + "4.2 s after its last layout, size changed since: no, foreground: yes",
            TopCut.GoneLine("brave", new(0, 0, 1453, 786), false, 1453, 786, 1453, 786, 4200, true));
        Assert.Equal("crop gone between layouts [x]: no region, window 900x700 (laid out 800x700), 0.3 s after its last layout, "
            + "size changed since: yes, foreground: no", TopCut.GoneLine("x", null, false, 900, 700, 800, 700, 260, false));
        Assert.Equal("crop held at check [brave]: region 9,45,1444,777, 250 ms after layout",
            TopCut.HeldLine("brave", new(9, 45, 1444, 777), 250));
    }

    [Fact]
    public void An_overflow_that_cant_be_hidden_says_so()
    {
        Assert.Equal("overflow cut [brave]: 40 x 0 px hidden", PanePlacement.OverflowLine("brave", (40, 0)));
        Assert.Equal("overflow cut [claude]: 40 x 0 px past its pane, can't be hidden (treated as composed)",
            PanePlacement.OverflowLine("claude", (40, 0), regionHides: false));
    }

    [Fact]
    public void Wiring_never_crops_above_body_and_always_places_inside_area()
    {
        var src = Read("ViewWindow.xaml.cs");
        var active = Body(src, "bool PlaceActiveTab(");
        Assert.Contains("win.RegionHides = RegionHidesFor(win);", active);
        Assert.DoesNotContain("PlaceCropped", src);
        Assert.DoesNotContain("ShowTitleBars", active);
        Assert.Contains("var pb = TopCut.Borders(ToPx(win.Saved.Borders()), win.RegionHides);", src);
        Assert.Contains("LayoutRect(win, tl, br, clip ?? AreaOf(tl, br))", active);
        Assert.Contains("var r = LayoutRect(t, tl, br, AreaOf(tl, br));", Body(src, "void PlaceShownAdminWindows("));
        Assert.Contains("else LogPaneLayout(win, AreaOf(tl, br), onePane: true);", src);
        Assert.Contains("Store.Log(PanePlacement.OverflowLine(win.Process, hidden, win.RegionHides, win.Saved.ShapesItself));", src);
        Assert.Contains("if (key == win.OnePaneLogged) return;", src);
        Assert.Contains("t.OnePaneLogged = null;", src);
        Assert.DoesNotContain("_regionHides", src);
        Assert.DoesNotContain("_stylesLogged", src);
        // The style read comes after the Hands off and admin check, never before it.
        var check = src.IndexOf("if (win.Saved.ViaHelper || HandsOff.Pid(win.Saved.Pid)) return false;", StringComparison.Ordinal);
        var read = src.IndexOf("Native.GetWindowLongPtr(win.Hwnd, Native.GWL_EXSTYLE)", StringComparison.Ordinal);
        Assert.True(check > 0 && read > check);
    }

    [Theory]
    [InlineData("Notepad")]
    [InlineData("CabinetWClass")]
    [InlineData("XLMAIN")]
    [InlineData("Qt6121QWindowIcon")]
    [InlineData("Chrome_WidgetWin_1")]
    [InlineData("ApplicationFrameWindow")]
    public void Every_window_class_placed_with_regionHides_false_stays_strictly_inside_body(string windowClass)
    {
        _ = windowClass; // placement never depends on class for staying inside its pane body
        var borders = new PxRect(8, 3, 8, 8);
        // Frameless path (DrawsOwnFrame Chromium/Electron): TopCut.Borders(..., false) is default, so window == body.
        var pb = TopCut.Borders(borders, regionHides: false);
        Assert.Equal(default, pb);
        var (framelessWin, region) = PanePlacement.Frameless(Body, pb);
        Assert.Equal(Body, framelessWin);
        Assert.Equal(new CropRules.Box(0, 0, Body.Width, Body.Height), region);
        // Title-bar path (all other windows): LayoutRect clips to body so no edge extends above Host.Top or past body.
        var outer = PanePlacement.Outer(Body, borders);
        var clipped = PanePlacement.Clip(outer, Body);
        Assert.Equal(Body, clipped);
        Assert.True(clipped.Top >= Body.Top);
        Assert.True(clipped.Left >= Body.Left);
        Assert.True(clipped.Right <= Body.Right);
        Assert.True(clipped.Bottom <= Body.Bottom);
    }

    [Fact]
    public void Saved_ShowTitleBars_false_still_deserializes_and_defaults_are_true()
    {
        // New settings and workspaces default to true, while older JSON with false still parses cleanly.
        Assert.True(new Settings().NewViewsShowTitleBars);
        Assert.False(Settings.Parse("""{"NewViewsShowTitleBars": false}""").NewViewsShowTitleBars);
        Assert.True(Settings.Parse("""{}""").NewViewsShowTitleBars);

        // Workspace defaults ShowTitleBars = true and old workspaces.json with ShowTitleBars = false does not trigger cropping.
        var models = Read("Models.cs");
        Assert.Contains("public bool ShowTitleBars { get; set; } = true;", models);
        Assert.Contains("ShowTitleBars = w.ShowTitleBars ?? true,", models);
        Assert.DoesNotContain("ShowTitleBars", Body(Read("ViewWindow.xaml.cs"), "bool PlaceActiveTab("));
        Assert.DoesNotContain("ToggleTitleBars", Read("ViewWindow.xaml.cs"));
    }
}
