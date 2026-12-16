using System.Text.Json;
using System.Text.Json.Serialization;

namespace FocusApp;

/// Decision 19's pure rules (unit-tested): which tabs may pop out, where a popped-out window goes, and how its
/// last place is saved with the view.
public static class PopOutRule
{
    /// Smallest and largest size taken from a saved or remembered place (physical pixels).
    public const int MinSize = 120, MaxSize = 32768;
    /// A first pop-out goes this far in from the content area's top-left corner.
    public const int Offset = 48;

    /// Why a tab can't pop out, or null when it can. Only held app windows (including Outlook email windows):
    /// web tabs are pages inside Focus. Admin windows aren't yet: every move goes through the helper.
    public static string? Refusal(bool appWindow, bool email, bool released, bool admin) =>
        !appWindow || released ? "Only app windows can pop out"
        : admin ? "Admin windows can't pop out yet"
        : null;

    /// Outlook email windows open as floating popups within the Focus view by default (unless elevated/admin).
    public static bool ShouldFloatByDefault(bool isEmail, bool admin) => isEmail && !admin;

    /// A popped-out window should be shown on view switch / restore / end of Show all only when it isn't
    /// already shown and wasn't tucked away (hidden) by the user.
    public static bool ShouldShowPopped(bool poppedOut, bool popShown, bool popHidden) =>
        poppedOut && !popShown && !popHidden;

    public static bool Usable((int X, int Y, int W, int H) r) =>
        r.W >= MinSize && r.H >= MinSize && r.W <= MaxSize && r.H <= MaxSize;

    /// Where the window goes when it pops out or shows again: its remembered place, kept inside work (the work
    /// area of the monitor nearest it, or null when there is none), else three quarters of the content area,
    /// Offset in from its corner, so it plainly comes off the content area. borders: the window's invisible
    /// resize borders, which may reach past the work area. allWorks: every monitor's work area; a place whose
    /// visible frame lies wholly inside them (stretched across two monitors, say) is kept as it is.
    public static (int X, int Y, int W, int H) Place((int X, int Y, int W, int H)? remembered, (int X, int Y, int W, int H)? work,
        (int X, int Y, int W, int H) content, (int L, int T, int R, int B) borders,
        IReadOnlyList<(int X, int Y, int W, int H)>? allWorks = null)
    {
        if (remembered is { } r && work is { } wa && Usable(r))
        {
            var frame = (r.X + borders.L, r.Y + borders.T, r.W - borders.L - borders.R, r.H - borders.T - borders.B);
            return allWorks != null && Covered(frame, allWorks) ? r : Clamp(r, wa, borders);
        }
        var w = Math.Max(MinSize, content.W * 3 / 4);
        var h = Math.Max(MinSize, content.H * 3 / 4);
        return (content.X + Offset, content.Y + Offset, w, h);
    }

    /// The window's visible frame inside work, as ViewWindow.ApplyPlacement keeps a view window: no bigger than
    /// it, then moved in from whichever edge it crosses, so its title bar can always be reached. A window on a
    /// monitor that's gone comes back on the nearest one.
    public static (int X, int Y, int W, int H) Clamp((int X, int Y, int W, int H) r, (int X, int Y, int W, int H) work,
        (int L, int T, int R, int B) b)
    {
        var w = Math.Min(r.W, work.W + b.L + b.R);
        var h = Math.Min(r.H, work.H + b.T + b.B);
        // Max last: the left and top edges win when nothing else fits.
        var x = Math.Max(work.X - b.L, Math.Min(r.X, work.X + work.W + b.R - w));
        var y = Math.Max(work.Y - b.T, Math.Min(r.Y, work.Y + work.H + b.B - h));
        return (x, y, w, h);
    }

    /// Every pixel of r lies in one of areas (their union covers it). Cut along every edge inside r, then each
    /// cell's centre must be in some area.
    public static bool Covered((int X, int Y, int W, int H) r, IReadOnlyList<(int X, int Y, int W, int H)> areas)
    {
        if (r.W <= 0 || r.H <= 0) return true;
        var xs = new SortedSet<int> { r.X, r.X + r.W };
        var ys = new SortedSet<int> { r.Y, r.Y + r.H };
        foreach (var a in areas)
        {
            foreach (var x in new[] { a.X, a.X + a.W }) if (x > r.X && x < r.X + r.W) xs.Add(x);
            foreach (var y in new[] { a.Y, a.Y + a.H }) if (y > r.Y && y < r.Y + r.H) ys.Add(y);
        }
        var xl = xs.ToList();
        var yl = ys.ToList();
        for (var i = 0; i + 1 < xl.Count; i++)
            for (var j = 0; j + 1 < yl.Count; j++)
            {
                double cx = (xl[i] + xl[i + 1]) / 2.0, cy = (yl[j] + yl[j + 1]) / 2.0;
                if (!areas.Any(a => cx > a.X && cx < a.X + a.W && cy > a.Y && cy < a.Y + a.H)) return false;
            }
        return true;
    }

    /// Saved with the tab as [x, y, width, height]: null when it isn't popped out.
    public static int[]? ToSaved(bool poppedOut, (int X, int Y, int W, int H)? place) =>
        !poppedOut ? null : place is { } r ? [r.X, r.Y, r.W, r.H] : [];

    /// Read back: popped out when the entry is there at all; its place only when it has four usable numbers
    /// (an empty or malformed one pops out at the default place).
    public static (bool PoppedOut, (int X, int Y, int W, int H)? Place) FromSaved(int[]? saved) =>
        saved is null ? (false, null)
        : saved.Length == 4 && Usable((saved[0], saved[1], saved[2], saved[3])) ? (true, (saved[0], saved[1], saved[2], saved[3]))
        : (true, null);

    /// The saved entry, or null (not popped out) when it isn't a list of whole numbers: one bad entry never loses
    /// the tab or the file.
    public sealed class SavedJson : JsonConverter<int[]?>
    {
        public override int[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader); // consumes the whole value either way
            try { return doc.RootElement.Deserialize<int[]?>(); }
            catch (JsonException) { return null; }
        }

        public override void Write(Utf8JsonWriter writer, int[]? value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value);
    }
}
