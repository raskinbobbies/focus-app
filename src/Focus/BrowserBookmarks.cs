using System.IO;
using System.Text;

namespace FocusApp;

/// Reads the default Chromium browser's Bookmarks Bar JSON off the UI thread with bounded reads,
/// canonical profile path containment, FileShare.ReadWrite | FileShare.Delete, and mtime caching.
/// Never logs bookmark URLs or titles to Store.Log.
internal static class BrowserBookmarks
{
    readonly record struct CacheKey(string ProgId, string BookmarksPath, DateTime LastWriteUtc);

    static readonly object CacheLock = new();
    static CacheKey? _cachedKey;
    static BrowserBookmarksResult? _cachedResult;

    /// Invalidates the in-memory bookmarks cache so the next LoadAsync reads fresh from disk.
    public static void InvalidateCache()
    {
        lock (CacheLock)
        {
            _cachedKey = null;
            _cachedResult = null;
        }
    }

    /// Loads the default browser's Bookmarks Bar asynchronously off the UI thread.
    public static Task<BrowserBookmarksResult> LoadAsync(bool forceRefresh = false) =>
        Task.Run(() => LoadCore(forceRefresh));

    static BrowserBookmarksResult LoadCore(bool forceRefresh)
    {
        try
        {
            var progId = DefaultBrowser.ProgId();
            var spec = LaunchpadRules.MapChromiumProgId(progId);
            if (progId == null || spec == null)
                return new BrowserBookmarksResult(null, progId, null, [], Supported: false);

            var baseRoot = Environment.GetFolderPath(
                spec.UseLocalAppData ? Environment.SpecialFolder.LocalApplicationData : Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(baseRoot))
                return new BrowserBookmarksResult(spec.BrowserName, progId, null, [], Supported: true);

            var userDataDir = Path.Combine(baseRoot, spec.RelativeDataPath);
            if (!Directory.Exists(userDataDir))
                return new BrowserBookmarksResult(spec.BrowserName, progId, null, [], Supported: true);

            string? bookmarksPath;
            if (spec.FlatProfile)
            {
                bookmarksPath = LaunchpadRules.ResolveContainedPath(userDataDir, "Bookmarks");
            }
            else
            {
                var profile = "Default";
                var localStatePath = LaunchpadRules.ResolveContainedPath(userDataDir, "Local State");
                if (localStatePath != null && File.Exists(localStatePath))
                {
                    var localStateText = ReadBoundedText(localStatePath, LaunchpadRules.MaxLocalStateBytes);
                    if (localStateText != null)
                        profile = LaunchpadRules.ExtractActiveProfileName(localStateText);
                }

                bookmarksPath = LaunchpadRules.ResolveContainedPath(userDataDir, profile, "Bookmarks");
                if (bookmarksPath == null || !File.Exists(bookmarksPath))
                    bookmarksPath = LaunchpadRules.ResolveContainedPath(userDataDir, "Default", "Bookmarks");
            }

            if (bookmarksPath == null || !File.Exists(bookmarksPath))
                return new BrowserBookmarksResult(spec.BrowserName, progId, bookmarksPath, [], Supported: true);

            var lastWriteUtc = File.GetLastWriteTimeUtc(bookmarksPath);
            var key = new CacheKey(progId, bookmarksPath, lastWriteUtc);
            if (!forceRefresh)
            {
                lock (CacheLock)
                {
                    if (_cachedKey == key && _cachedResult != null)
                        return _cachedResult;
                }
            }

            var json = ReadBoundedText(bookmarksPath, LaunchpadRules.MaxBookmarksBytes);
            var items = json != null ? LaunchpadRules.ParseChromiumBookmarks(json) : [];
            var result = new BrowserBookmarksResult(spec.BrowserName, progId, bookmarksPath, items, Supported: true);

            lock (CacheLock)
            {
                _cachedKey = key;
                _cachedResult = result;
            }
            return result;
        }
        catch (Exception ex)
        {
            // Privacy: never log bookmark URLs, titles, or file contents.
            Store.Log($"launchpad: bookmarks load failed: {ex.GetType().Name}");
            return new BrowserBookmarksResult(null, null, null, [], Supported: false, Error: "Couldn't read browser bookmarks.");
        }
    }

    static string? ReadBoundedText(string path, int maxBytes)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > maxBytes) return null;
            using var ms = new MemoryStream((int)Math.Min(fs.Length, maxBytes));
            var buffer = new byte[16384];
            var total = 0;
            int read;
            while ((read = fs.Read(buffer, 0, Math.Min(buffer.Length, maxBytes - total + 1))) > 0)
            {
                total += read;
                if (total > maxBytes) return null;
                ms.Write(buffer, 0, read);
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch
        {
            return null;
        }
    }
}
