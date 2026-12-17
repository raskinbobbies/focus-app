using System.IO;
using System.Text.Json;
using FocusApp.Tasks;
using Xunit;

namespace Focus.Tests;

public sealed class SharedBridgeStateTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "FocusTests-Bridge-" + Guid.NewGuid().ToString("N"));
    string BridgePath => Path.Combine(_dir, "TaskFocus", "bridge.json");

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void DefaultPath_ThrowsInTests_SoRealLocalAppDataIsNeverTouched()
    {
        Assert.Throws<InvalidOperationException>(() => SharedBridgeState.DefaultPath());
        Assert.Throws<InvalidOperationException>(() => SharedBridgeState.Read());
        Assert.Throws<InvalidOperationException>(() => SharedBridgeState.Write(true));
    }

    [Fact]
    public void Read_MissingFile_ReturnsNull()
    {
        Assert.Null(SharedBridgeState.Read(BridgePath));
    }

    [Fact]
    public void WriteAndRead_RoundTripsSchemaAndValues()
    {
        Assert.True(SharedBridgeState.Write(true, "focus", BridgePath));
        Assert.True(SharedBridgeState.Read(BridgePath));

        using (var doc = JsonDocument.Parse(File.ReadAllText(BridgePath)))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("enabled").GetBoolean());
            Assert.Equal("focus", root.GetProperty("updatedBy").GetString());
            var updatedAt = root.GetProperty("updatedAt").GetString();
            Assert.False(string.IsNullOrWhiteSpace(updatedAt));
            Assert.EndsWith("Z", updatedAt);
            Assert.True(DateTimeOffset.TryParse(updatedAt, out _));
        }

        Assert.True(SharedBridgeState.Write(false, "task", BridgePath));
        Assert.False(SharedBridgeState.Read(BridgePath));
        using (var doc = JsonDocument.Parse(File.ReadAllText(BridgePath)))
        {
            Assert.False(doc.RootElement.GetProperty("enabled").GetBoolean());
            Assert.Equal("task", doc.RootElement.GetProperty("updatedBy").GetString());
        }
    }

    [Fact]
    public void Write_AtomicMove_LeavesNoTempFiles()
    {
        Assert.True(SharedBridgeState.Write(true, "focus", BridgePath));
        Assert.True(SharedBridgeState.Write(false, "focus", BridgePath));

        var folder = Path.GetDirectoryName(BridgePath)!;
        var files = Directory.GetFiles(folder);
        Assert.Single(files);
        Assert.Equal(BridgePath, files[0]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{not valid json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"enabled":"true"}""")]
    [InlineData("""{"enabled":1}""")]
    public void Read_CorruptOrInvalidJson_ReturnsNull(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(BridgePath)!);
        File.WriteAllText(BridgePath, content);

        Assert.Null(SharedBridgeState.Read(BridgePath));
    }

    [Fact]
    public void ReconcileStartup_AdoptsExistingSharedValue_WithoutRewritingFile()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(BridgePath)!);
        const string original = """{"enabled":true,"updatedAt":"2026-12-18T01:12:00Z","updatedBy":"task"}""";
        File.WriteAllText(BridgePath, original);

        var adoptedOn = SharedBridgeState.ReconcileStartup(currentLocalEnabled: false, path: BridgePath);
        Assert.True(adoptedOn.EffectiveEnabled);
        Assert.True(adoptedOn.LocalChanged);
        Assert.False(adoptedOn.SeededShared);
        Assert.Equal(original, File.ReadAllText(BridgePath));

        var alreadyMatching = SharedBridgeState.ReconcileStartup(currentLocalEnabled: true, path: BridgePath);
        Assert.True(alreadyMatching.EffectiveEnabled);
        Assert.False(alreadyMatching.LocalChanged);
        Assert.False(alreadyMatching.SeededShared);
        Assert.Equal(original, File.ReadAllText(BridgePath));

        const string originalOff = """{"enabled":false,"updatedAt":"2026-12-18T01:13:00Z","updatedBy":"task"}""";
        File.WriteAllText(BridgePath, originalOff);

        var adoptedOff = SharedBridgeState.ReconcileStartup(currentLocalEnabled: true, path: BridgePath);
        Assert.False(adoptedOff.EffectiveEnabled);
        Assert.True(adoptedOff.LocalChanged);
        Assert.False(adoptedOff.SeededShared);
        Assert.Equal(originalOff, File.ReadAllText(BridgePath));
    }

    [Fact]
    public void ReconcileStartup_SeedsSharedFile_OnlyWhenMissingAndLocalIsTrue()
    {
        var bothOff = SharedBridgeState.ReconcileStartup(currentLocalEnabled: false, path: BridgePath);
        Assert.False(bothOff.EffectiveEnabled);
        Assert.False(bothOff.LocalChanged);
        Assert.False(bothOff.SeededShared);
        Assert.False(File.Exists(BridgePath));

        var seeded = SharedBridgeState.ReconcileStartup(currentLocalEnabled: true, path: BridgePath);
        Assert.True(seeded.EffectiveEnabled);
        Assert.False(seeded.LocalChanged);
        Assert.True(seeded.SeededShared);
        Assert.True(SharedBridgeState.Read(BridgePath));
        using var doc = JsonDocument.Parse(File.ReadAllText(BridgePath));
        Assert.Equal("focus", doc.RootElement.GetProperty("updatedBy").GetString());
    }

    [Fact]
    public void ApplyExternalChange_EnforcesNoWriteLoopGuard()
    {
        var applied = new List<bool>();

        Assert.False(SharedBridgeState.ApplyExternalChange(externalEnabled: true, currentLocalEnabled: true, applied.Add));
        Assert.False(SharedBridgeState.ApplyExternalChange(externalEnabled: false, currentLocalEnabled: false, applied.Add));
        Assert.Empty(applied);

        Assert.True(SharedBridgeState.ApplyExternalChange(externalEnabled: true, currentLocalEnabled: false, applied.Add));
        Assert.True(SharedBridgeState.ApplyExternalChange(externalEnabled: false, currentLocalEnabled: true, applied.Add));
        Assert.Equal(new[] { true, false }, applied);
    }

    [Fact]
    public void Watcher_NotifiesOnExternalWrite_AndStopsAfterDispose()
    {
        using var onEvent = new ManualResetEventSlim(false);
        using var offEvent = new ManualResetEventSlim(false);
        var received = new List<bool>();
        var gate = new object();

        using (var watcher = new SharedBridgeWatcher(enabled =>
        {
            lock (gate) received.Add(enabled);
            if (enabled) onEvent.Set();
            else offEvent.Set();
        }, path: BridgePath, debounceMs: 50))
        {
            Assert.True(SharedBridgeState.Write(true, "task", BridgePath));
            Assert.True(onEvent.Wait(TimeSpan.FromSeconds(5)), "Expected watcher to report enabled=true");

            Assert.True(SharedBridgeState.Write(false, "task", BridgePath));
            Assert.True(offEvent.Wait(TimeSpan.FromSeconds(5)), "Expected watcher to report enabled=false");
        }

        int countAfterDispose;
        lock (gate) countAfterDispose = received.Count;
        Assert.True(SharedBridgeState.Write(true, "task", BridgePath));
        Thread.Sleep(200);
        lock (gate) Assert.Equal(countAfterDispose, received.Count);
    }

    [Fact]
    public void Watcher_WithLoopGuard_DoesNotRewriteOnOwnWrite()
    {
        var localEnabled = true;
        var externalApplies = 0;
        using var sawEvent = new ManualResetEventSlim(false);

        using var watcher = new SharedBridgeWatcher(enabled =>
        {
            SharedBridgeState.ApplyExternalChange(enabled, localEnabled, next =>
            {
                localEnabled = next;
                Interlocked.Increment(ref externalApplies);
            });
            sawEvent.Set();
        }, path: BridgePath, debounceMs: 50);

        Assert.True(SharedBridgeState.Write(true, "focus", BridgePath));
        Assert.True(sawEvent.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, Volatile.Read(ref externalApplies));
    }
}
