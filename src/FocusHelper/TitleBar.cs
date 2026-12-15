using System;
using System.Collections.Generic;
using System.Diagnostics;
using static FocusHelper.Native;

namespace FocusHelper;

/// The title-bar probe from Focus's TitleBars.ContentTop, run in the helper (Medium can't hit-test a
/// High window: UIPI). It asks the app what is at each point down its right edge (where the ✕ is) and
/// down its middle; the lower first non-caption row wins. Returns a number, never a raw message.
static class TitleBar
{
    // Nowhere/border, caption, system menu, the caption buttons and the top resize edge.
    static readonly HashSet<long> CaptionHits = [0, 2, 3, 8, 9, 12, 13, 14, 18, 20, 21];
    const int MaxCaption = 160; // at 96 DPI
    const int BudgetMs = 150;

    /// Rows from the window's top edge to its content; null if it can't be told (hung, slow, no bar).
    public static int? Measure(IntPtr h)
    {
        if (!GetWindowRect(h, out var v)) return null;
        var dpi = (int)GetDpiForWindow(h);
        if (dpi <= 0) dpi = 96;
        var limit = MaxCaption * dpi / 96;
        var budget = Stopwatch.StartNew();
        var top = 0;
        foreach (var x in new[] { v.Right - 16 * dpi / 96, (v.Left + v.Right) / 2 })
        {
            int? stop = null;
            for (var y = v.Top; y < v.Top + limit; y++)
            {
                var left = BudgetMs - (int)budget.ElapsedMilliseconds;
                if (left <= 0) return null;
                var lp = new IntPtr(((y & 0xFFFF) << 16) | (x & 0xFFFF));
                if (SendMessageTimeoutW(h, WM_NCHITTEST, IntPtr.Zero, lp, SMTO_ABORTIFHUNG, (uint)left, out var hit) == IntPtr.Zero)
                    return null;
                if (CaptionHits.Contains((short)hit.ToInt64())) continue;
                stop = y;
                break;
            }
            if (stop is not { } s) return null;
            top = Math.Max(top, s - v.Top);
        }
        return top > 0 ? top : null;
    }
}
