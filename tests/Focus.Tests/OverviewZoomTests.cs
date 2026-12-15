using FocusApp;
using Xunit;

namespace Focus.Tests;

/// The overview's zoom and landing rules (fractal PR 9b): the animations-off path, the camera's path, the pane a
/// click lands on, and the tab each pane of a tile shows.
public class OverviewZoomTests
{
    static readonly OvRect Screen = new(0, 0, 1600, 900);
    static readonly OvRect Tile = new(100, 100, 320, 180);

    [Fact]
    public void Windows_animations_off_gives_an_instant_switch()
    {
        Assert.False(OverviewZoom.Animates(false, Tile, Screen));
        Assert.True(OverviewZoom.Animates(true, Tile, Screen));
    }

    [Fact]
    public void No_tile_or_no_size_gives_an_instant_switch()
    {
        Assert.False(OverviewZoom.Animates(true, null, Screen)); // the view it came from is filtered out, say
        Assert.False(OverviewZoom.Animates(true, Tile, new OvRect(0, 0, 0, 0)));
        Assert.False(OverviewZoom.Animates(true, new OvRect(0, 0, 0, 180), Screen));
        Assert.False(OverviewZoom.Animates(true, new OvRect(0, 0, double.NaN, 180), Screen));
        Assert.False(OverviewZoom.Animates(true, Tile, new OvRect(0, 0, double.PositiveInfinity, 900)));
    }

    [Fact]
    public void Ease_runs_from_0_to_1_fast_first()
    {
        Assert.Equal(0, OverviewZoom.Ease(0));
        Assert.Equal(1, OverviewZoom.Ease(1));
        Assert.Equal(1, OverviewZoom.Ease(3));
        Assert.Equal(0, OverviewZoom.Ease(-1));
        Assert.Equal(0, OverviewZoom.Ease(double.NaN));
        Assert.True(OverviewZoom.Ease(0.5) > 0.5);
        var last = 0.0;
        for (var t = 0.05; t <= 1; t += 0.05) { var e = OverviewZoom.Ease(t); Assert.True(e >= last); last = e; }
    }

    [Fact]
    public void A_zoom_starts_at_from_and_ends_exactly_at_to()
    {
        var from = OverviewRules.Fit(Tile, Screen); // the tile over the whole window: frame 1 matches the screen
        var to = OvCamera.Identity;
        var (start, startDone) = OverviewZoom.Step(from, to, Screen, 0);
        Assert.False(startDone);
        Assert.Equal(from.Scale, start.Scale, 6);
        Assert.Equal(from.Dx, start.Dx, 6);
        Assert.Equal(from.Dy, start.Dy, 6);
        Assert.Equal((to, true), OverviewZoom.Step(from, to, Screen, OverviewZoom.DurationMs));
        Assert.Equal((to, true), OverviewZoom.Step(from, to, Screen, 10_000));
        Assert.Equal((to, true), OverviewZoom.Step(from, to, Screen, double.NaN));
    }

    [Fact]
    public void Halfway_the_tile_is_between_the_screen_and_its_grid_place()
    {
        var from = OverviewRules.Fit(Tile, Screen);
        var (mid, done) = OverviewZoom.Step(from, OvCamera.Identity, Screen, OverviewZoom.DurationMs / 2);
        Assert.False(done);
        Assert.InRange(mid.Scale, 1, from.Scale);
        var r = mid.Map(Tile);
        Assert.InRange(r.W, Tile.W, Screen.W);
        Assert.Equal(Tile.W / Tile.H, r.W / r.H, 6); // never stretched
        // Eased: halfway through the time, the world seen is well past halfway from the tile to the whole grid.
        Assert.Equal(Tile.W + (Screen.W - Tile.W) * OverviewZoom.Ease(0.5), OverviewZoom.Seen(mid, Screen).W, 6);
        Assert.True(OverviewZoom.Seen(mid, Screen).W > (Tile.W + Screen.W) / 2);
    }

    [Fact]
    public void Landing_zooms_onto_the_picked_tile()
    {
        var to = OverviewRules.Fit(Tile, Screen);
        var (end, done) = OverviewZoom.Step(OvCamera.Identity, to, Screen, OverviewZoom.DurationMs);
        Assert.True(done);
        var r = end.Map(Tile);
        Assert.Equal(Screen, new OvRect(Math.Round(r.X, 6), Math.Round(r.Y, 6), Math.Round(r.W, 6), Math.Round(r.H, 6)));
    }

    [Fact]
    public void A_bad_camera_or_duration_ends_the_zoom_at_once()
    {
        var bad = new OvCamera(0, 0, 0);
        Assert.Equal((OvCamera.Identity, true), OverviewZoom.Step(bad, OvCamera.Identity, Screen, 0));
        Assert.Equal((OvCamera.Identity, true), OverviewZoom.Step(OvCamera.Identity, OvCamera.Identity, Screen, 0, 0));
    }

    static readonly Guid Left = Guid.NewGuid(), Right = Guid.NewGuid();
    static readonly SplitNode Two = new Split(SplitDir.Horizontal, 0.5, new Pane(Left), new Pane(Right));

    [Fact]
    public void A_click_on_a_pane_lands_on_that_pane()
    {
        Assert.Equal(Right, OverviewZoom.LandPane(new OvLand("v", Right.ToString()), Two));
        Assert.Equal(Left, OverviewZoom.LandPane(new OvLand("v", Left.ToString()), Two));
    }

    [Fact]
    public void A_click_on_the_name_or_frame_or_a_one_pane_view_lands_on_the_view_as_it_was()
    {
        Assert.Null(OverviewZoom.LandPane(new OvLand("v", null), Two));
        Assert.Null(OverviewZoom.LandPane(new OvLand("v", Left.ToString()), new Pane(Left))); // one pane, or Split panes off
        Assert.Null(OverviewZoom.LandPane(new OvLand("v", Guid.NewGuid().ToString()), Two)); // the pane has gone
        Assert.Null(OverviewZoom.LandPane(new OvLand("v", "not a pane"), Two));
    }

    [Fact]
    public void A_click_maps_through_the_camera_to_the_pane_under_it()
    {
        var panes = new List<(string, OvRect)> { (Left.ToString(), new OvRect(100, 100, 160, 180)), (Right.ToString(), new OvRect(260, 100, 160, 180)) };
        var tiles = new[] { new OvTile("v", new OvRect(100, 80, 320, 20), Tile, panes) };
        var camera = OverviewRules.Fit(Tile, Screen); // mid-zoom clicks map through the camera too
        var land = OverviewRules.Land(1200, 450, camera, tiles);
        Assert.Equal(Right, OverviewZoom.LandPane(land!.Value, Two));
        Assert.Equal(Left, OverviewZoom.LandPane(OverviewRules.Land(150, 150, OvCamera.Identity, tiles)!.Value, Two));
    }

    sealed record T(string Name, Guid Pane, bool Email = false);

    static T? TabOf(SplitNode shown, Guid focused, T? active, Dictionary<Guid, T> paneShown, List<T> tabs, Guid pane) =>
        OverviewZoom.PaneTab(shown, focused, active, paneShown, tabs, t => t.Pane, t => t.Email, pane);

    [Fact]
    public void Each_pane_shows_what_its_window_shows()
    {
        T a = new("a", Left), b = new("b", Right), c = new("c", Right);
        var tabs = new List<T> { a, b, c };
        var shown = new Dictionary<Guid, T> { [Right] = c };
        Assert.Equal(a, TabOf(Two, Left, a, shown, tabs, Left)); // the focused pane: the active tab
        Assert.Equal(c, TabOf(Two, Left, a, shown, tabs, Right)); // another pane: its PaneShown entry, not its first tab
        Assert.Equal(b, TabOf(Two, Left, a, new(), tabs, Right)); // nothing shown there: its first tab
    }

    [Fact]
    public void Tabs_of_an_unknown_pane_belong_to_the_first_and_emails_to_none()
    {
        T mail = new("mail", Left, Email: true), lost = new("lost", Guid.NewGuid()), b = new("b", Right);
        var tabs = new List<T> { mail, lost, b };
        Assert.Equal(lost, TabOf(Two, Right, b, new(), tabs, Left));
        Assert.Null(TabOf(Two, Left, mail, new(), [mail, b], Left)); // an email is never a pane's tab
    }

    [Fact]
    public void A_shown_entry_that_left_the_view_or_its_pane_is_not_shown()
    {
        T a = new("a", Left), b = new("b", Right), gone = new("gone", Right);
        var tabs = new List<T> { a, b };
        Assert.Equal(b, TabOf(Two, Left, a, new() { [Right] = gone }, tabs, Right));
        Assert.Equal(b, TabOf(Two, Left, a, new() { [Right] = a }, tabs, Right)); // a is in the left pane
    }

    [Fact]
    public void With_one_pane_it_is_todays_active_tab_else_the_first()
    {
        T a = new("a", Left), b = new("b", Right);
        var one = PanePlacement.Effective(false, Two, Right); // Split panes off: the focused pane alone
        var only = SplitTree.FirstPane(one);
        Assert.Equal(b, TabOf(one, Right, b, new() { [Left] = a }, [a, b], only));
        Assert.Equal(a, TabOf(one, Right, null, new(), [a, b], only));
    }
}
