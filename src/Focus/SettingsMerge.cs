using System.Text.Json.Nodes;

namespace FocusApp;

/// Pure rule for a settings.json read late (it couldn't be read at start, Settings.ReadLate): each value this run
/// set keeps this run's, whatever it is (also one set back to its default); every other value comes from the file.
public static class SettingsMerge
{
    /// take(name) copies one value from the file. Returns how many were taken.
    public static int Merge(IEnumerable<string> names, IReadOnlySet<string> setThisRun, Action<string> take)
    {
        var n = 0;
        foreach (var name in names)
        {
            if (setThisRun.Contains(name)) continue;
            take(name);
            n++;
        }
        return n;
    }

    /// A per-view on/off map from settings.json (EmailPanel, SidebarExpanded): entries keyed by a view's Guid
    /// with a bool value. Any other entry (a key from a build that keyed by view name, a value that isn't a
    /// bool) is skipped, not a reason to throw the whole file away.
    public static Dictionary<Guid, bool> ViewFlags(JsonObject? map)
    {
        var d = new Dictionary<Guid, bool>();
        foreach (var (key, value) in map ?? new JsonObject())
            if (Guid.TryParse(key, out var id) && value is JsonValue v && v.TryGetValue<bool>(out var on)) d[id] = on;
        return d;
    }
}
