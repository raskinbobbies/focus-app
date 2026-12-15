using System.Text.Json;
using FocusApp;
using Xunit;

namespace Focus.Tests;

/// Reading a saved file: an IO error is retried and never counts as bad JSON; a parse failure of any kind is Bad.
public class SafeFileTests
{
    static ReadResult<int[]> ReadWith(Func<string> read, int tries = 1, List<int>? waits = null, bool exists = true) =>
        SafeFile.Read(() => exists, read, text => JsonSerializer.Deserialize<int[]>(text)!, tries, n => waits?.Add(n));

    [Fact]
    public void NoFileIsMissing() =>
        Assert.Equal(ReadOutcome.Missing, ReadWith(() => throw new InvalidOperationException("not read"), exists: false).Outcome);

    [Fact]
    public void GoodFileIsOk()
    {
        var r = ReadWith(() => "[1,2]");
        Assert.Equal(ReadOutcome.Ok, r.Outcome);
        Assert.Equal([1, 2], r.Value);
    }

    [Fact]
    public void SharingViolationIsUnreadableAfterEveryTry()
    {
        var reads = 0;
        var waits = new List<int>();
        var r = ReadWith(() => { reads++; throw new IOException("being used by another process"); }, tries: 4, waits);
        Assert.Equal(ReadOutcome.Unreadable, r.Outcome);
        Assert.Equal(4, reads);
        Assert.Equal([1, 2, 3], waits);
        Assert.Contains("another process", r.Error);
    }

    [Fact]
    public void NoAccessIsUnreadable() =>
        Assert.Equal(ReadOutcome.Unreadable, ReadWith(() => throw new UnauthorizedAccessException()).Outcome);

    [Fact]
    public void ReadThatWorksOnARetryIsOk()
    {
        var reads = 0;
        var r = ReadWith(() => ++reads < 3 ? throw new IOException("locked") : "[7]", tries: 4);
        Assert.Equal(ReadOutcome.Ok, r.Outcome);
        Assert.Equal([7], r.Value);
        Assert.Equal(3, reads);
    }

    [Fact]
    public void NotJsonIsBadAndNotRetried()
    {
        var reads = 0;
        var r = ReadWith(() => { reads++; return "{not json"; }, tries: 4);
        Assert.Equal(ReadOutcome.Bad, r.Outcome);
        Assert.Equal(1, reads);
    }

    [Fact]
    public void WrongShapeIsBad()
    {
        // Parseable JSON whose conversion throws something else (a missing list, say): Bad too, not Unreadable.
        var r = SafeFile.Read<int>(() => true, () => "{}", text => JsonSerializer.Deserialize<Dictionary<string, int[]>>(text)!["Urls"].Length);
        Assert.Equal(ReadOutcome.Bad, r.Outcome);
        Assert.Contains("KeyNotFoundException", r.Error);
    }

    [Fact]
    public void FileHeldOpenByAnotherProcessIsUnreadable()
    {
        if (!OperatingSystem.IsWindows()) return; // FileShare.None locks only on Windows
        var path = Path.Combine(Path.GetTempPath(), $"focus-safefile-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, "[1]");
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.Equal(ReadOutcome.Unreadable, SafeFile.Read(path, t => JsonSerializer.Deserialize<int[]>(t)!, tries: 2, waitMs: 10).Outcome);
            Assert.Equal(ReadOutcome.Ok, SafeFile.Read(path, t => JsonSerializer.Deserialize<int[]>(t)!).Outcome);
        }
        finally { File.Delete(path); }
    }
}

/// The persist-allowed gate: a file the start couldn't read is never written over until a read works.
public class ReadGateTests
{
    [Theory]
    [InlineData(ReadOutcome.Missing)]
    [InlineData(ReadOutcome.Ok)]
    [InlineData(ReadOutcome.Bad)]
    public void ReadStartLetsEveryWriteThrough(ReadOutcome start)
    {
        var gate = new ReadGate();
        gate.Started(start);
        Assert.False(gate.Unread);
        Assert.True(gate.MayWrite(() => throw new InvalidOperationException("no retry when read")));
    }

    [Fact]
    public void UnreadFileBlocksWritesWhileItStaysUnreadable()
    {
        var gate = new ReadGate();
        gate.Started(ReadOutcome.Unreadable);
        var retries = 0;
        Assert.False(gate.MayWrite(() => { retries++; return ReadOutcome.Unreadable; }));
        Assert.False(gate.MayWrite(() => { retries++; return ReadOutcome.Unreadable; }));
        Assert.Equal(2, retries);
        Assert.True(gate.Unread);
    }

    [Theory]
    [InlineData(ReadOutcome.Ok)]
    [InlineData(ReadOutcome.Bad)]
    [InlineData(ReadOutcome.Missing)]
    public void FirstWorkingReadOpensTheGateForGood(ReadOutcome late)
    {
        var gate = new ReadGate();
        gate.Started(ReadOutcome.Unreadable);
        Assert.True(gate.MayWrite(() => late));
        Assert.False(gate.Unread);
        Assert.True(gate.MayWrite(() => throw new InvalidOperationException("read once only")));
    }

    // ── Saving (Store.WriteAtomic, WindowGuard.Write) ──

    [Theory]
    [InlineData(true, "text, may write, write made")]
    [InlineData(false, "text, may write")] // refused: the file stays as it was
    public void TheTextIsMadeBeforeMayWriteIsAsked(bool mayWrite, string steps)
    {
        var done = new List<string>();
        Assert.Equal(mayWrite, SafeFile.Write(() => { done.Add("text"); return "made"; },
            () => { done.Add("may write"); return mayWrite; }, t => done.Add($"write {t}")));
        Assert.Equal(steps, string.Join(", ", done));
    }

    [Fact]
    public void AFailedWriteIsNeverReportedAsSaved() =>
        Assert.Throws<IOException>(() => { SafeFile.Write(() => "made", () => true, _ => throw new IOException("locked")); });

    [Fact]
    public void ALockedTemporaryFileKeepsTheOldOneAndTheNextWriteWorks() => ALockedFileKeepsTheOldOne(".tmp");

    [Fact]
    public void TheSameBadFileIsKeptOnlyOnce()
    {
        var dir = Directory.CreateTempSubdirectory("focus-safefile-").FullName;
        try
        {
            var path = Path.Combine(dir, "saved.json");
            File.WriteAllText(path, "bad");
            SafeFile.KeepBadCopy(path);
            File.Move(Assert.Single(Directory.GetFiles(dir, "*.bad")), path + ".20000101-000000.bad"); // an earlier start's
            SafeFile.KeepBadCopy(path);
            Assert.Single(Directory.GetFiles(dir, "*.bad"));
            File.WriteAllText(path, "worse");
            SafeFile.KeepBadCopy(path);
            Assert.Equal(2, Directory.GetFiles(dir, "*.bad").Length);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [WindowsFact]
    public void ALockThatEndsSoonIsRetried()
    {
        var dir = Directory.CreateTempSubdirectory("focus-safefile-").FullName;
        try
        {
            var path = Path.Combine(dir, "saved.json");
            SafeFile.WriteAtomic(path, "old");
            var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var waits = 0;
            using (held) SafeFile.WriteAtomic(path, "new", wait: () => { if (++waits == 2) held.Dispose(); });
            Assert.Equal(2, waits);
            Assert.Equal("new", File.ReadAllText(path));
            Assert.Single(Directory.GetFiles(dir));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [WindowsFact] // elsewhere an open file can be replaced
    public void ALockedSavedFileStaysAndTheNextWriteWorks() => ALockedFileKeepsTheOldOne("");

    sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute() { if (!OperatingSystem.IsWindows()) Skip = "Needs Windows file locking"; }
    }

    static void ALockedFileKeepsTheOldOne(string locked)
    {
        var dir = Directory.CreateTempSubdirectory("focus-safefile-").FullName;
        try
        {
            var path = Path.Combine(dir, "saved.json");
            SafeFile.WriteAtomic(path, "old");
            using (new FileStream(path + locked, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var ex = Record.Exception(() => SafeFile.WriteAtomic(path, "new"));
                Assert.True(ex is IOException or UnauthorizedAccessException, $"{ex}");
                if (locked == "") Assert.Single(Directory.GetFiles(dir)); // no temporary file left, even while still locked
            }
            Assert.Equal("old", File.ReadAllText(path));
            SafeFile.WriteAtomic(path, "newer");
            Assert.Equal("newer", File.ReadAllText(path));
            Assert.Single(Directory.GetFiles(dir));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
