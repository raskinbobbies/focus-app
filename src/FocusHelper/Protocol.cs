using System;
using System.Buffers.Binary;

namespace FocusHelper;

/// The wire format between Focus (client) and the helper (server): small fixed binary records over a
/// message-mode pipe, little-endian. Step 3's client in Focus mirrors these numbers.
public enum Op : ushort
{
    Hello = 1,          // reply value: Protocol.Version. Focus's first call; it tells Focus the client check passed.
    // 2 was Strip (Focus's strip HWNDs): gone in v2, refused as unknown. The helper draws its own strip.
    Adopt = 3,          // hwnd, arg: host (a Focus window); the helper must have seen the user drop hwnd on its strip
    Rehost = 4,         // hwnd, arg: new host
    Place = 5,          // hwnd, a..d: x, y, w, h; arg: SWP_ flags. Fire-and-forget (no reply).
    Show = 6,           // hwnd, a: SW_ command. Fire-and-forget (no reply).
    TitleBarBottom = 7, // hwnd; reply value: rows from the window's top edge to its content
    Crop = 8,           // hwnd, a: top (must equal what the helper measures now)
    Uncrop = 9,         // hwnd
    Release = 10,       // hwnd: give it back (owner, placement, shown)
    ReleaseHidden = 11, // hwnd: give it back but leave it hidden
    ReleaseAll = 12,    // every adopted window
    StripSetup = 13,    // the helper's drop strip (StripSetup below); b = 0 clears it: no strip, no drops
    Reclaim = 14,       // hwnd, a..d: give-back normal rect x, y, w, h; arg: 0 normal, 1 minimized, 2 maximized.
                        // Re-adopt, without a drag, a window a Focus window owns already (a restarted helper)
    ShowOrphan = 15,    // hwnd: SW_SHOWNA on a hidden, unowned admin window (Focus died with it hidden)
#if HELPER_TEST
    TestCursor = 0x7F01, // smoke-test build only: a 1 uses (c, d) as the cursor, a 0 the real one
    TestLoop = 0x7F02,   // smoke-test build only: a 1 stands for "the window's thread is in its move loop"
#endif
}

public enum Status : int { Ok = 0, Refused = 1, NotAdopted = 2, Gone = 3, Failed = 4 }

/// Sent by the helper without a request.
/// StripShown: the helper's strip is up for a drag of hwnd (Focus hides its own strip for it).
/// Dropped: the user dropped hwnd on target `value` of the helper's strip; Adopt may follow within 5 s.
/// RecordBusy (no hwnd): an earlier helper has held the held record's lock for 30 s, so nothing is recorded.
public enum Event : int { Gone = 1, ReleasedHungHost = 2, StripShown = 3, Dropped = 4, RecordBusy = 5 }

public readonly record struct Request(Op Op, uint Seq, IntPtr Hwnd, long Arg, int A, int B, int C, int D)
{
    public const int Size = 40;
    /// Only StripSetup carries a payload; every other op is exactly Size bytes.
    public const int MaxMessage = Size + StripSetup.Head + StripSetup.MaxTargets * StripSetup.TargetSize
        + StripSetup.ListHead + StripSetup.MaxNames * StripSetup.NameSize;

    // 0 u16 op | 2 u16 reserved (0) | 4 u32 seq | 8 i64 hwnd | 16 i64 arg | 24 i32 a | 28 b | 32 c | 36 d
    public static bool TryParse(ReadOnlySpan<byte> m, out Request r)
    {
        r = default;
        if (m.Length < Size || BinaryPrimitives.ReadUInt16LittleEndian(m[2..]) != 0) return false;
        r = new Request((Op)BinaryPrimitives.ReadUInt16LittleEndian(m), BinaryPrimitives.ReadUInt32LittleEndian(m[4..]),
            (IntPtr)BinaryPrimitives.ReadInt64LittleEndian(m[8..]), BinaryPrimitives.ReadInt64LittleEndian(m[16..]),
            BinaryPrimitives.ReadInt32LittleEndian(m[24..]), BinaryPrimitives.ReadInt32LittleEndian(m[28..]),
            BinaryPrimitives.ReadInt32LittleEndian(m[32..]), BinaryPrimitives.ReadInt32LittleEndian(m[36..]));
        return m.Length == Size || r.Op == Op.StripSetup;
    }
}

/// The helper's drop strip, as Focus describes it. Header: a edge (0 right, 1 left, 2 top, 3 bottom: Focus's
/// StripEdge), b targets (0..MaxTargets), c/d a point on the monitor, arg bit 0: the monitor under the
/// cursor when the drag starts instead. b = 0: no payload (clears the strip). Payload: 5 u32 colours 0x00BBGGRR (surface, stroke, subtle, text,
/// muted text), then b targets of TargetSize bytes: u32 colour | u16 flags (bit 0: "+" glyph, not a dot) |
/// u16 length (1..MaxLabel) | MaxLabel u16 chars, unused ones 0. Labels are display text only.
/// Then Focus's Hands off list (HandsOff): u16 count (0..MaxNames) | u16 0, then count names of NameSize bytes:
/// u16 length (1..MaxName) | MaxName u16 chars, unused ones 0. A setup with b = 0 leaves the list as it was.
public sealed record StripSetup(int Edge, bool CursorMonitor, int X, int Y, uint[] Colours, StripTarget[] Targets, string[] HandsOff)
{
    public const int Head = 20, TargetSize = 72, MaxTargets = 16, MaxLabel = 32;
    public const int ListHead = 4, NameSize = 128, MaxNames = 64, MaxName = 63;

    public static StripSetup? Parse(Request r, ReadOnlySpan<byte> m, out string? why)
    {
        why = null;
        var n = r.B;
        if (r.A is < 0 or > 3) why = "edge";
        else if ((r.Arg & ~1L) != 0) why = "flags";
        else if (n is < 0 or > MaxTargets || (n == 0 ? m.Length != Request.Size : m.Length < Request.Size + Head + n * TargetSize + ListHead)) why = "size";
        if (why != null) return null;
        if (n == 0) return new StripSetup(r.A, false, 0, 0, [], [], []);
        var p = m[Request.Size..];
        var colours = new uint[5];
        for (var i = 0; i < 5; i++) colours[i] = BinaryPrimitives.ReadUInt32LittleEndian(p[(i * 4)..]);
        var targets = new StripTarget[n];
        for (var i = 0; i < n; i++)
        {
            var t = p.Slice(Head + i * TargetSize, TargetSize);
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(t[4..]);
            int len = BinaryPrimitives.ReadUInt16LittleEndian(t[6..]);
            if (flags > 1 || len is < 1 or > MaxLabel) { why = $"target {i}"; return null; }
            var chars = new char[MaxLabel];
            for (var k = 0; k < MaxLabel; k++) chars[k] = (char)BinaryPrimitives.ReadUInt16LittleEndian(t[(8 + k * 2)..]);
            var label = new string(chars, 0, len);
            for (var k = len; k < MaxLabel; k++) if (chars[k] != 0) { why = $"target {i} padding"; return null; }
            if (!PlainText(label)) { why = $"target {i} label"; return null; }
            targets[i] = new StripTarget(BinaryPrimitives.ReadUInt32LittleEndian(t), (flags & 1) != 0, label);
        }
        foreach (var c in colours) if (c > 0xFFFFFF) { why = "colour"; return null; }
        foreach (var t in targets) if (t.Colour > 0xFFFFFF) { why = "colour"; return null; }
        var list = p[(Head + n * TargetSize)..];
        int count = BinaryPrimitives.ReadUInt16LittleEndian(list);
        if (count > MaxNames || BinaryPrimitives.ReadUInt16LittleEndian(list[2..]) != 0 || list.Length != ListHead + count * NameSize)
        { why = "hands off size"; return null; }
        var names = new string[count];
        for (var i = 0; i < count; i++)
        {
            var e = list.Slice(ListHead + i * NameSize, NameSize);
            int len = BinaryPrimitives.ReadUInt16LittleEndian(e);
            if (len is < 1 or > MaxName) { why = $"hands off {i}"; return null; }
            var chars = new char[MaxName];
            for (var k = 0; k < MaxName; k++) chars[k] = (char)BinaryPrimitives.ReadUInt16LittleEndian(e[(2 + k * 2)..]);
            for (var k = len; k < MaxName; k++) if (chars[k] != 0) { why = $"hands off {i} padding"; return null; }
            names[i] = new string(chars, 0, len);
            // An exe file name or pattern: plain text, no path.
            if (!PlainText(names[i]) || names[i].IndexOfAny(['\\', '/', ':']) >= 0) { why = $"hands off {i} name"; return null; }
        }
        return new StripSetup(r.A, (r.Arg & 1) != 0, r.C, r.D, colours, targets, names);
    }

    /// Plain text: no control, format, separator or private-use characters (so no bidi overrides, tag or
    /// zero-width characters), no Hangul fillers (blank-looking letters), no unpaired surrogates, not blank.
    static bool PlainText(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        for (var i = 0; i < s.Length;)
        {
            if (System.Text.Rune.DecodeFromUtf16(s.AsSpan(i), out var r, out var n) != System.Buffers.OperationStatus.Done) return false;
            i += n;
            if (r.Value is 0x115F or 0x1160 or 0x3164 or 0xFFA0) return false;
            if (System.Text.Rune.GetUnicodeCategory(r) is System.Globalization.UnicodeCategory.Control
                or System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator or System.Globalization.UnicodeCategory.PrivateUse
                or System.Globalization.UnicodeCategory.Surrogate or System.Globalization.UnicodeCategory.OtherNotAssigned) return false;
        }
        return true;
    }
}

public readonly record struct StripTarget(uint Colour, bool Add, string Label);

public static class Protocol
{
    public const int Version = 4; // Focus's HelperClient.Version must match (tests/Focus.Tests, HelperProtocolTests)
    public const byte KindReply = 1, KindLog = 2, KindEvent = 3;
    public const int MaxLog = 1024;

    /// Program.Send: whether a message is written even in the 5 s after a write timed out (still bounded by its
    /// 500 ms timeout). Replies are, and FocusHelper-9 on the Dropped and Gone events (a lost one is a drop or a close
    /// Focus never sees). Everything else is dropped then: log lines, and StripShown, ReleasedHungHost and RecordBusy,
    /// so the strip's pump and the watcher never wait up to ~1 s each on them during a drag or a hung host.
    public static bool TriedWhileStalled(byte[] message, bool reply) =>
        reply || (message.Length == 24 && message[0] == KindEvent
            && (Event)BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(4)) is Event.Dropped or Event.Gone);

    // Reply, 16 bytes: 0 u8 kind=1 | 4 u32 seq | 8 i32 status | 12 i32 value
    public static byte[] Reply(uint seq, Status s, int value = 0)
    {
        var b = new byte[16];
        b[0] = KindReply;
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), seq);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), (int)s);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(12), value);
        return b;
    }

    // Log: u8 kind=2, then UTF-8 text (at most MaxLog bytes). Focus writes it to its own log.
    public static byte[] Log(string text)
    {
        var t = System.Text.Encoding.UTF8.GetBytes(text);
        var b = new byte[1 + Math.Min(t.Length, MaxLog)];
        b[0] = KindLog;
        t.AsSpan(0, b.Length - 1).CopyTo(b.AsSpan(1));
        return b;
    }

    // Event, 24 bytes: 0 u8 kind=3 | 4 i32 event | 8 i64 hwnd | 16 i32 value (Dropped: the target index)
    public static byte[] Evt(Event e, IntPtr hwnd, int value = 0)
    {
        var b = new byte[24];
        b[0] = KindEvent;
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), (int)e);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(8), hwnd);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(16), value);
        return b;
    }
}
