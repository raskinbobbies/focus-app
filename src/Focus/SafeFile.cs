using System.IO;

namespace FocusApp;

/// How reading a saved file went. Missing: no file. Ok: read and parsed. Bad: read, but its contents don't parse
/// (not JSON, or JSON of the wrong shape: a missing field, a null where a list was expected); it is kept as .bad and
/// may be written over. Unreadable: the file couldn't be read at all (held by antivirus, a backup or the indexer,
/// or no access): it may be fine, so nothing may write over it until a read works (ReadGate).
public enum ReadOutcome { Missing, Ok, Bad, Unreadable }

public readonly record struct ReadResult<T>(ReadOutcome Outcome, T? Value, string? Error);

/// Reading and writing Focus's saved files (no WPF, no Win32), so the tests can cover it.
public static class SafeFile
{
    /// read gives the file's text: any exception there is Unreadable, and is tried again (tries in all, wait(n)
    /// between). parse turns the text into T: an exception there is Bad (a malformed file never gets better)
    /// when isBad says so (null: any exception). One it doesn't (a bug in the conversion, say) is Unreadable,
    /// not retried here: the file may be fine, so it is kept and never written over.
    public static ReadResult<T> Read<T>(Func<bool> exists, Func<string> read, Func<string, T> parse, int tries = 1, Action<int>? wait = null,
        Func<Exception, bool>? isBad = null)
    {
        string? error = null;
        for (var n = 1; n <= Math.Max(1, tries); n++)
        {
            if (n > 1) wait?.Invoke(n - 1);
            string text;
            try
            {
                if (!exists()) return new(ReadOutcome.Missing, default, null);
                text = read();
            }
            catch (Exception ex) { error = ex.Message; continue; }
            try { return new(ReadOutcome.Ok, parse(text), null); }
            catch (Exception ex)
            {
                var outcome = isBad == null || isBad(ex) ? ReadOutcome.Bad : ReadOutcome.Unreadable;
                return new(outcome, default, $"{ex.GetType().Name}: {ex.Message}");
            }
        }
        return new(ReadOutcome.Unreadable, default, error);
    }

    /// The file on disk, with waitMs between tries (at start only: never on a path the user waits on for long).
    public static ReadResult<T> Read<T>(string path, Func<string, T> parse, int tries = 1, int waitMs = 0, Func<Exception, bool>? isBad = null) =>
        Read(() => File.Exists(path), () => File.ReadAllText(path), parse, tries, waitMs > 0 ? _ => Thread.Sleep(waitMs) : null, isBad);

    /// The text is made first and then mayWrite is asked, so nothing that changes later is in the text. False: it
    /// said no, and nothing is written. A write that fails throws.
    public static bool Write(Func<string> text, Func<bool> mayWrite, Action<string> write)
    {
        var made = text();
        if (!mayWrite()) return false;
        write(made);
        return true;
    }

    /// Write to a temp file, then swap it in, so a crash mid-write never leaves a half-written file.
    /// A sharing violation (antivirus, backup, the indexer) is usually over soon, so it is tried tries times in all
    /// (1: where nothing may wait, a window give-back).
    public static void WriteAtomic(string path, string text, int tries = WriteTries, Action? wait = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // One name, so a temp file left behind is reused by the next save; each file's writers take turns.
        var tmp = path + ".tmp";
        for (var n = 1; ; n++)
        {
            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(text);
                    fs.Write(bytes);
                    fs.Flush(flushToDisk: true); // durable before it replaces the good copy
                }
                File.Move(tmp, path, overwrite: true);
                return;
            }
            catch (Exception ex)
            {
                if (n < tries && ex is IOException or UnauthorizedAccessException)
                {
                    if (wait != null) wait(); else Thread.Sleep(80);
                    continue;
                }
                // e.g. the target is locked: leave the old file intact, drop the temp, retry on the next save.
                try { File.Delete(tmp); } catch { }
                throw;
            }
        }
    }

    public const int WriteTries = 3;

    /// Keep an unreadable file for inspection. Never overwrites an earlier .bad copy, and makes none when one
    /// already holds the same bytes (the same file read at each start).
    public static void KeepBadCopy(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (Directory.EnumerateFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*.bad")
                    .Any(old => File.ReadAllBytes(old).AsSpan().SequenceEqual(bytes))) return;
            File.Copy(path, $"{path}.{DateTime.Now:yyyyMMdd-HHmmss}.bad", overwrite: false);
        }
        catch { }
    }

    /// The text isn't JSON, or not JSON of the shape asked for: only these make a file Bad (System.Text.Json).
    public static bool IsBadJson(Exception ex) => ex is System.Text.Json.JsonException or NotSupportedException;
}

/// A saved file that was there but couldn't be read: nothing may write over it until a read works. Each write
/// asks MayWrite first, which tries the read again while the file is unread; Ok (merge its contents then),
/// Bad (kept as .bad by the caller) or Missing open the gate for good.
public sealed class ReadGate
{
    public bool Unread { get; private set; }

    /// The start's read: only Unreadable closes the gate.
    public void Started(ReadOutcome outcome) => Unread = outcome == ReadOutcome.Unreadable;

    /// True when the write may go ahead. retry runs only while the file is unread.
    public bool MayWrite(Func<ReadOutcome> retry)
    {
        if (!Unread) return true;
        if (retry() == ReadOutcome.Unreadable) return false;
        Unread = false;
        return true;
    }
}
