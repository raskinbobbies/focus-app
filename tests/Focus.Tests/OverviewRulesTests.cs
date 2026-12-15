using FocusApp;
using Xunit;

namespace Focus.Tests;

public class OverviewRulesTests
{
    static readonly HandsOffList Maple = new(["MapleStory.exe", "EasyAntiCheat*.exe", "BlackCipher64.aes"]);
    static readonly HandsOffList Empty = new([]);

    static Preview P(PreviewFacts f, HandsOffList? list = null) => OverviewRules.Preview(f, list ?? Maple);

    [Theory]
    [InlineData("MapleStory.exe")]
    [InlineData("maplestory.EXE")]
    [InlineData("EasyAntiCheat_EOS.exe")]
    [InlineData("BlackCipher64.aes")]
    public void A_listed_app_shows_only_its_icon_shown_or_not(string exe)
    {
        Assert.Equal(Preview.IconOnly, P(new(exe, Shown: true)));
        Assert.Equal(Preview.IconOnly, P(new(exe, Shown: false)));
        Assert.Equal(Preview.IconOnly, P(new(exe, Shown: true, ViaHelper: true)));
    }

    [Fact]
    public void The_name_without_exe_is_not_what_the_gate_takes()
    {
        // Process ("MapleStory") would miss the "MapleStory.exe" entry: the gate must get ExeFile.
        Assert.False(Maple.Matches("MapleStory"));
        Assert.Equal(Preview.IconOnly, P(new("MapleStory.exe", Shown: true)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("?")]
    public void An_unread_name_fails_closed_even_with_an_empty_list(string? exe)
    {
        Assert.Equal(Preview.IconOnly, P(new(exe, Shown: true)));
        Assert.Equal(Preview.IconOnly, P(new(exe, Shown: true), Empty));
        Assert.Equal(Preview.IconOnly, P(new(exe, Shown: false), Empty));
    }

    [Fact]
    public void An_ordinary_app_is_live_when_shown_and_last_seen_when_hidden()
    {
        Assert.Equal(Preview.Live, P(new("notepad.exe", Shown: true)));
        Assert.Equal(Preview.LastSeen, P(new("notepad.exe", Shown: false)));
        Assert.Equal(Preview.Live, P(new("notepad.exe", Shown: true), Empty));
    }

    [Fact]
    public void An_admin_window_is_live_only_never_last_seen()
    {
        Assert.Equal(Preview.Live, P(new("regedit.exe", ViaHelper: true, Shown: true)));
        Assert.Equal(Preview.IconOnly, P(new("regedit.exe", ViaHelper: true, Shown: false)));
        Assert.Equal(Preview.IconOnly, P(new("regedit.exe", ViaHelper: true, HelperStopped: true, Shown: true)));
    }

    [Fact]
    public void Protected_released_web_and_closed_tabs_get_their_icon()
    {
        Assert.Equal(Preview.IconOnly, P(new("app.exe", Protected: true, Shown: true)));
        Assert.Equal(Preview.IconOnly, P(new("app.exe", Released: true, Shown: true)));
        Assert.Equal(Preview.IconOnly, P(new(null, PreviewKind.Web, Shown: true)));
        Assert.Equal(Preview.IconOnly, P(new("app.exe", PreviewKind.Closed, Shown: true)));
    }

    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(2, 2, 1)]
    [InlineData(3, 2, 2)]
    [InlineData(4, 2, 2)]
    [InlineData(5, 3, 2)]
    [InlineData(6, 3, 2)]
    [InlineData(7, 3, 3)]
    [InlineData(8, 3, 3)]
    [InlineData(9, 3, 3)]
    [InlineData(10, 4, 3)]
    [InlineData(11, 4, 3)]
    [InlineData(12, 4, 3)]
    public void The_grid_for_a_wide_screen(int n, int cols, int rows) =>
        Assert.Equal((cols, rows), OverviewRules.Grid(n, 1600, 900, 16.0 / 9));

    [Fact]
    public void A_tall_screen_stacks_views()
    {
        Assert.Equal((1, 2), OverviewRules.Grid(2, 900, 1600, 9.0 / 16 * 4)); // wide tiles on a tall area
        Assert.Equal((0, 0), OverviewRules.Grid(0, 1600, 900, 16.0 / 9));
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)] [InlineData(6)]
    [InlineData(7)] [InlineData(8)] [InlineData(9)] [InlineData(10)] [InlineData(11)] [InlineData(12)]
    public void Tiles_fit_the_area_keep_the_aspect_and_never_overlap(int n)
    {
        var area = new OvRect(0, 0, 1600, 900);
        var tiles = OverviewRules.Tiles(n, area, 16.0 / 9, gap: 24, label: 20);
        Assert.Equal(n, tiles.Count);
        foreach (var t in tiles)
        {
            Assert.InRange(t.X, 0, 1600 - t.W + 1e-6);
            Assert.InRange(t.Y - 20, 0, 900 - t.H - 20 + 1e-6);
            Assert.Equal(16.0 / 9, t.W / t.H, 6);
        }
        for (var i = 0; i < n; i++)
            for (var j = i + 1; j < n; j++)
                Assert.False(tiles[i].X < tiles[j].Right && tiles[j].X < tiles[i].Right
                    && tiles[i].Y - 20 < tiles[j].Bottom && tiles[j].Y - 20 < tiles[i].Bottom, $"{i} overlaps {j}");
    }

    [Fact]
    public void A_short_last_row_is_centred()
    {
        var tiles = OverviewRules.Tiles(3, new(0, 0, 1600, 900), 16.0 / 9);
        Assert.Equal(800, tiles[0].W, 6);
        Assert.Equal(0, tiles[0].X, 6);
        Assert.Equal(400, tiles[2].X, 6); // centred under the first two
    }

    [Fact]
    public void Fit_puts_the_tile_exactly_on_the_window_and_back()
    {
        var tile = new OvRect(100, 50, 320, 180);
        var window = new OvRect(0, 0, 1600, 900);
        var cam = OverviewRules.Fit(tile, window);
        Assert.Equal(5, cam.Scale, 9);
        Assert.Equal(window, Round(cam.Map(tile)));
        Assert.Equal((100.0, 50.0), cam.Unmap(0, 0));
        Assert.Equal(new OvRect(0, 0, 1600, 900), OverviewRules.Fit(window, window).Map(window));
    }

    [Fact]
    public void Fit_keeps_the_aspect_and_centres()
    {
        var cam = OverviewRules.Fit(new(0, 0, 100, 100), new(0, 0, 400, 200));
        Assert.Equal(new OvRect(100, 0, 200, 200), cam.Map(new(0, 0, 100, 100)));
        Assert.Equal(OvCamera.Identity, OverviewRules.Fit(new(0, 0, 0, 10), new(0, 0, 400, 200)));
    }

    [Fact]
    public void A_pane_sits_in_its_tile_where_it_sits_in_the_window()
    {
        var pane = OverviewRules.PaneInTile(new(800, 0, 800, 900), new(0, 0, 1600, 900), new(10, 20, 160, 90));
        Assert.Equal(new OvRect(90, 20, 80, 90), pane);
    }

    [Fact]
    public void Land_picks_a_pane_then_the_frame_or_name_else_nothing()
    {
        var tiles = new[]
        {
            new OvTile("a", new(0, 0, 160, 20), new(0, 20, 160, 90), [("left", new(0, 20, 80, 90)), ("right", new(80, 20, 80, 90))]),
            new OvTile("b", new(200, 0, 160, 20), new(200, 20, 160, 90), []),
        };
        var cam = new OvCamera(2, 10, 0); // screen = world * 2 + (10, 0)
        Assert.Equal(new OvLand("a", "left"), OverviewRules.Land(10 + 40 * 2, 60 * 2, cam, tiles));
        Assert.Equal(new OvLand("a", "right"), OverviewRules.Land(10 + 100 * 2, 60 * 2, cam, tiles));
        Assert.Equal(new OvLand("a", null), OverviewRules.Land(10 + 40 * 2, 10 * 2, cam, tiles));
        Assert.Equal(new OvLand("b", null), OverviewRules.Land(10 + 250 * 2, 50 * 2, cam, tiles));
        Assert.Null(OverviewRules.Land(10 + 180 * 2, 50 * 2, cam, tiles));
        Assert.Null(OverviewRules.Land(10 + 40 * 2, 200 * 2, cam, tiles));
    }

    [Theory]
    [InlineData("notepad.exe")]
    [InlineData("msedgewebview2.exe")]
    [InlineData("brave.exe")]
    public void A_web_tab_never_gets_live_even_with_an_exe_name(string exe)
    {
        foreach (var list in new[] { Maple, Empty })
        {
            Assert.Equal(Preview.IconOnly, P(new(exe, PreviewKind.Web, Shown: true), list));
            Assert.Equal(Preview.IconOnly, P(new(exe, PreviewKind.Web, Shown: true, ViaHelper: true), list));
            Assert.Equal(Preview.IconOnly, P(new(exe, PreviewKind.Web, Shown: false), list));
        }
    }

    static bool Finite(OvRect r) => double.IsFinite(r.X) && double.IsFinite(r.Y) && double.IsFinite(r.W) && double.IsFinite(r.H);

    [Theory]
    [InlineData(0, 200)]
    [InlineData(400, 0)]
    [InlineData(-400, 200)]
    [InlineData(400, -200)]
    [InlineData(double.NaN, 200)]
    [InlineData(double.PositiveInfinity, 200)]
    public void Fit_onto_a_screen_with_no_size_gives_identity_never_zero_or_a_mirror(double w, double h)
    {
        Assert.Equal(OvCamera.Identity, OverviewRules.Fit(new(0, 0, 100, 100), new(0, 0, w, h)));
        Assert.Equal(OvCamera.Identity, OverviewRules.Fit(new(0, 0, w, h), new(0, 0, 400, 200)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1.5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Tiles_with_no_usable_aspect_are_none(double aspect) =>
        Assert.Empty(OverviewRules.Tiles(4, new(0, 0, 1600, 900), aspect, gap: 24, label: 20));

    [Theory]
    [InlineData(0, 900)]
    [InlineData(1600, 0)]
    [InlineData(-1600, 900)]
    [InlineData(double.NaN, 900)]
    public void Tiles_in_an_area_with_no_size_are_none(double w, double h) =>
        Assert.Empty(OverviewRules.Tiles(4, new(0, 0, w, h), 16.0 / 9, gap: 24, label: 20));

    [Fact]
    public void Tiles_in_a_tiny_area_are_finite_and_never_negative()
    {
        foreach (var t in OverviewRules.Tiles(6, new(0, 0, 10, 10), 16.0 / 9, gap: 24, label: 20))
        {
            Assert.True(Finite(t));
            Assert.True(t.W >= 0 && t.H >= 0);
        }
    }

    [Theory]
    [InlineData(0, 900)]
    [InlineData(1600, 0)]
    [InlineData(-1600, 900)]
    [InlineData(1600, -900)]
    [InlineData(double.NaN, 900)]
    public void A_pane_of_a_window_with_no_size_fills_its_tile(double w, double h)
    {
        var tile = new OvRect(10, 20, 160, 90);
        var pane = OverviewRules.PaneInTile(new(800, 0, 800, 900), new(0, 0, w, h), tile);
        Assert.Equal(tile, pane);
        Assert.True(Finite(pane));
    }

    static OvRect Round(OvRect r) => new(Math.Round(r.X, 6), Math.Round(r.Y, 6), Math.Round(r.W, 6), Math.Round(r.H, 6));
}
