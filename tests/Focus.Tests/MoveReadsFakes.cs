namespace FocusApp;

/// What MoveReads.cs is built with here instead of Windows. Only MoveCheckTests uses it, and one class's tests never
/// run at the same time.
static class Fakes
{
    public const long Start = 7;
    public static HandsOffList List = new([]);
    public static string? Name;
    public static uint Pid;
    public static string Reads = ""; // P: pid, S: start time, O: owner
    static ExeNameCache _names = null!;
    static int _listAt;

    /// One process, 50, has the window. listAtPidRead: from which pid read on it's listed.
    public static void Reset(string? name, int listAtPidRead = 0)
    {
        (List, Name, Pid, Reads, _listAt) = (new(["game.exe"]), name, 50, "", listAtPidRead);
        _names = new(() => Name is { } n ? new Dictionary<uint, string> { [Pid] = n } : new Dictionary<uint, string>(), () => 1000);
    }

    public static uint ReadPid()
    {
        Reads += "P";
        if (_listAt > 0 && Reads.Count(c => c == 'P') == _listAt) List.Add(Name!);
        return Pid;
    }

    /// As HandsOff.LookPid, but for its own-process case.
    public static ZSeen? Look(uint pid, uint heldPid, long maxAgeMs) =>
        !List.Any ? ZSeen.Fine : pid == 0 ? null : ZRules.Seen(List, _names.Of(pid, maxAgeMs), pid, heldPid);
}

static class Native
{
    public static uint GetPid(IntPtr hwnd)
    {
        Xunit.Assert.Equal((IntPtr)1, hwnd);
        return Fakes.ReadPid();
    }
    public static long StartTimeToUndo(uint pid) { Fakes.Reads += "S"; return Fakes.Start; }
    /// Gated: 0 for a listed app.
    public static long GetProcessStartTime(uint pid) => Fakes.List.Matches(Fakes.Name) ? 0 : StartTimeToUndo(pid);
}

static class HandsOff
{
    public static ZSeen? LookPid(uint pid, uint heldPid, long maxAgeMs = ExeNameCache.MaxAgeMs) => Fakes.Look(pid, heldPid, maxAgeMs);
}

static partial class WindowOps
{
    public static bool OwnedByFocus(IntPtr hwnd)
    {
        Xunit.Assert.Equal((IntPtr)1, hwnd);
        Fakes.Reads += "O";
        return true;
    }
}
