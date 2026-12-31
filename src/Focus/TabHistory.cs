namespace FocusApp;

/// A single recorded cross-view tab visit: which view and which tab within it.
public readonly record struct TabVisit(Guid WorkspaceId, Guid TabId);

/// Bounded cross-view tab navigation history (Back / Forward) with consecutive dedupe,
/// forward truncation on new visits, re-entrancy protection, and stale-entry skipping.
public sealed class TabHistory
{
    public const int DefaultMax = 50;
    readonly int _max;
    readonly List<TabVisit> _entries = [];
    int _cursor = -1, _navigating;

    public TabHistory(int max = DefaultMax) =>
        _max = max >= 1 ? max : throw new ArgumentOutOfRangeException(nameof(max), "Capacity must be at least 1.");

    public int Count => _entries.Count;
    public TabVisit? Current => _cursor >= 0 && _cursor < _entries.Count ? _entries[_cursor] : null;
    public bool IsNavigating => _navigating > 0;
    public bool CanGoBack => _cursor > 0;
    public bool CanGoForward => _cursor >= 0 && _cursor < _entries.Count - 1;

    /// Guard a programmatic Back/Forward/PickTab navigation so intermediate activations do not push visits.
    public IDisposable BeginNavigating() { _navigating++; return new NavScope(this); }

    /// Record a visit. No-op while navigating or when identical to Current; truncates forward entries and enforces cap.
    public bool Record(Guid workspaceId, Guid tabId)
    {
        if (IsNavigating || workspaceId == Guid.Empty || tabId == Guid.Empty) return false;
        var visit = new TabVisit(workspaceId, tabId);
        if (_cursor >= 0 && _entries[_cursor] == visit) return false;
        if (_cursor < _entries.Count - 1) _entries.RemoveRange(_cursor + 1, _entries.Count - (_cursor + 1));
        _entries.Add(visit);
        if (_entries.Count > _max) _entries.RemoveRange(0, _entries.Count - _max);
        _cursor = _entries.Count - 1;
        return true;
    }

    public TabVisit? PeekBack(Func<TabVisit, bool> exists) => FindIndex(false, exists) is { } i ? _entries[i] : null;
    public TabVisit? PeekForward(Func<TabVisit, bool> exists) => FindIndex(true, exists) is { } i ? _entries[i] : null;

    public TabVisit? GoBack(Func<TabVisit, bool> exists)
    {
        if (FindIndex(false, exists) is not { } i) return null;
        _cursor = i;
        return _entries[i];
    }

    public TabVisit? GoForward(Func<TabVisit, bool> exists)
    {
        if (FindIndex(true, exists) is not { } i) return null;
        _cursor = i;
        return _entries[i];
    }

    /// Up to max distinct existing visits (back targets most-recent-first, then forward entries), optionally excluding one.
    public IReadOnlyList<TabVisit> RecentDistinct(int max, Func<TabVisit, bool> exists, TabVisit? exclude = null)
    {
        if (max <= 0 || _entries.Count == 0) return [];
        var seen = new HashSet<TabVisit>();
        if (exclude is { } ex) seen.Add(ex);
        var result = new List<TabVisit>(Math.Min(max, _entries.Count));
        void Scan(int from, int to)
        {
            for (var i = from; i >= to && result.Count < max; i--)
                if (seen.Add(_entries[i]) && exists(_entries[i])) result.Add(_entries[i]);
        }
        if (_cursor >= 0) Scan(Math.Min(_cursor, _entries.Count - 1), 0);
        if (result.Count < max && _cursor + 1 < _entries.Count) Scan(_entries.Count - 1, Math.Max(0, _cursor + 1));
        return result;
    }

    /// Remove missing visits and collapse newly adjacent duplicates while preserving cursor position.
    public bool Prune(Func<TabVisit, bool> exists)
    {
        if (_entries.Count == 0) return false;
        var kept = new List<TabVisit>(_entries.Count);
        var newCursor = -1;
        for (var i = 0; i < _entries.Count; i++)
        {
            var v = _entries[i];
            if (!exists(v)) continue;
            if (kept.Count == 0 || kept[^1] != v) kept.Add(v);
            if (i <= _cursor) newCursor = kept.Count - 1;
        }
        if (kept.Count > 0 && newCursor < 0) newCursor = 0;
        if (kept.Count == _entries.Count && newCursor == _cursor && kept.SequenceEqual(_entries)) return false;
        _entries.Clear();
        _entries.AddRange(kept);
        _cursor = newCursor;
        return true;
    }

    int? FindIndex(bool forward, Func<TabVisit, bool> exists)
    {
        if (_cursor < 0 || _cursor >= _entries.Count) return null;
        var current = _entries[_cursor];
        for (var i = _cursor + (forward ? 1 : -1); forward ? i < _entries.Count : i >= 0; i += forward ? 1 : -1)
            if (_entries[i] != current && exists(_entries[i])) return i;
        return null;
    }

    public static string BackTooltip(string? tabTitle, string? viewName)
    {
        if (string.IsNullOrWhiteSpace(tabTitle) && string.IsNullOrWhiteSpace(viewName)) return "No recent tab";
        var title = string.IsNullOrWhiteSpace(tabTitle) ? "(untitled)" : tabTitle.Trim();
        return string.IsNullOrWhiteSpace(viewName) ? $"Back to {title}" : $"Back to {title} · {viewName.Trim()}";
    }

    public static bool ShouldRecordCause(string? cause) => cause is not (
        "restore" or StrayRule.BehindCause or "re-attached after a cancelled logoff" or "parked" or "reopened");

    sealed class NavScope(TabHistory owner) : IDisposable
    {
        bool _disposed;
        public void Dispose() { if (!_disposed) { _disposed = true; owner._navigating = Math.Max(0, owner._navigating - 1); } }
    }
}
