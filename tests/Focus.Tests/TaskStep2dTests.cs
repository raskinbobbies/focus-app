using System.Text;
using System.Text.Json;
using FocusApp;
using FocusApp.Tasks;
using Xunit;

namespace Focus.Tests;

/// Focus Step 2d: configurable Quick Switcher shortcut with conflict notice in Settings,
/// plus best-effort set-theme sync with Task.
public class TaskStep2dTests
{
    static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    // ---- SwitcherShortcut serialization & lenient parsing ----

    [Theory]
    [InlineData(SwitcherShortcut.CtrlAltSpace, 0x20u, "Ctrl+Alt+Space")]
    [InlineData(SwitcherShortcut.CtrlAltK, 0x4Bu, "Ctrl+Alt+K")]
    [InlineData(SwitcherShortcut.Off, 0u, null)]
    public void SwitcherShortcutRule_maps_vk_and_label(SwitcherShortcut shortcut, uint expectedVk, string? expectedLabel)
    {
        var (vk, label) = SwitcherShortcutRule.Key(shortcut);
        Assert.Equal(expectedVk, vk);
        Assert.Equal(expectedLabel, label);
    }

    [Theory]
    [InlineData(SwitcherShortcut.CtrlAltSpace, "CtrlAltSpace")]
    [InlineData(SwitcherShortcut.CtrlAltK, "CtrlAltK")]
    [InlineData(SwitcherShortcut.Off, "Off")]
    public void Settings_SwitcherShortcut_round_trips_as_json_string(SwitcherShortcut value, string jsonName)
    {
        var s = new Settings { SwitcherShortcut = value };
        var json = JsonSerializer.Serialize(s);
        Assert.Contains($"\"SwitcherShortcut\":\"{jsonName}\"", json);
        var parsed = Settings.Parse(json);
        Assert.Equal(value, parsed.SwitcherShortcut);
    }

    [Theory]
    [InlineData("""{"SwitcherShortcut":"NotAShortcut"}""")]
    [InlineData("""{"SwitcherShortcut":"1"}""")]
    [InlineData("""{"SwitcherShortcut":2}""")]
    [InlineData("""{"SwitcherShortcut":true}""")]
    [InlineData("""{"SwitcherShortcut":null}""")]
    [InlineData("""{}""")]
    public void Settings_SwitcherShortcut_falls_back_leniently_to_CtrlAltSpace(string json)
    {
        var parsed = Settings.Parse(json);
        Assert.Equal(SwitcherShortcut.CtrlAltSpace, parsed.SwitcherShortcut);
    }

    [Fact]
    public void Settings_SwitcherShortcut_parses_case_insensitively()
    {
        Assert.Equal(SwitcherShortcut.CtrlAltK, Settings.Parse("""{"SwitcherShortcut":"ctrlaltk"}""").SwitcherShortcut);
        Assert.Equal(SwitcherShortcut.Off, Settings.Parse("""{"SwitcherShortcut":"off"}""").SwitcherShortcut);
    }

    // ---- ShortcutList ----

    [Fact]
    public void ShortcutList_shows_active_switcher_shortcut_when_registered()
    {
        var space = ShortcutList.Build(id => id == HotkeyIds.Switcher, overviewShortcut: false, SwitcherShortcut.CtrlAltSpace, switcherConflict: false);
        var rowSpace = Assert.Single(space[0].Rows);
        Assert.Equal("Ctrl+Alt+Space", rowSpace.Keys);
        Assert.Equal("Search every view and tab.", rowSpace.Does);

        var k = ShortcutList.Build(id => id == HotkeyIds.Switcher, overviewShortcut: false, SwitcherShortcut.CtrlAltK, switcherConflict: false);
        var rowK = Assert.Single(k[0].Rows);
        Assert.Equal("Ctrl+Alt+K", rowK.Keys);
        Assert.Equal("Search every view and tab.", rowK.Does);
    }

    [Fact]
    public void ShortcutList_omits_switcher_when_off()
    {
        var off = ShortcutList.Build(_ => true, overviewShortcut: false, SwitcherShortcut.Off, switcherConflict: true);
        var keys = off.SelectMany(g => g.Rows).Select(r => r.Keys).ToList();
        Assert.DoesNotContain("Ctrl+Alt+Space", keys);
        Assert.DoesNotContain("Ctrl+Alt+K", keys);
    }

    [Theory]
    [InlineData(SwitcherShortcut.CtrlAltSpace, "Ctrl+Alt+Space")]
    [InlineData(SwitcherShortcut.CtrlAltK, "Ctrl+Alt+K")]
    public void ShortcutList_shows_conflict_note_when_held_by_another_app(SwitcherShortcut shortcut, string expectedLabel)
    {
        var groups = ShortcutList.Build(_ => false, overviewShortcut: false, shortcut, switcherConflict: true);
        Assert.Equal("Anywhere", groups[0].Name);
        var row = Assert.Single(groups[0].Rows);
        Assert.Equal(expectedLabel, row.Keys);
        Assert.Equal($"{expectedLabel} is in use by another app — pick another shortcut above.", row.Does);
    }

    // ---- ThemeRule wire mapping ----

    [Theory]
    [InlineData(Appearance.MatchWindows, "system")]
    [InlineData(Appearance.Light, "light")]
    [InlineData(Appearance.Dark, "dark")]
    public void ThemeRule_wire_theme_round_trips(Appearance appearance, string wire)
    {
        Assert.Equal(wire, ThemeRule.ToWireTheme(appearance));
        Assert.True(ThemeRule.TryParseWireTheme(wire, out var parsed));
        Assert.Equal(appearance, parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("System")]
    [InlineData("Light")]
    [InlineData("Dark")]
    [InlineData("MatchWindows")]
    [InlineData("auto")]
    [InlineData("high-contrast")]
    public void ThemeRule_TryParseWireTheme_rejects_invalid(string? wire)
    {
        Assert.False(ThemeRule.TryParseWireTheme(wire, out _));
    }

    // ---- TaskProtocol set-theme ----

    [Theory]
    [InlineData("system", Appearance.MatchWindows)]
    [InlineData("light", Appearance.Light)]
    [InlineData("dark", Appearance.Dark)]
    public void TaskProtocol_reads_valid_set_theme(string wire, Appearance expected)
    {
        var (req, err) = TaskProtocol.ReadIncoming(Utf8($"{{\"v\":1,\"op\":\"set-theme\",\"theme\":\"{wire}\"}}"));
        Assert.Equal(TaskError.None, err);
        var setTheme = Assert.IsType<SetThemeRequest>(req);
        Assert.Equal(expected, setTheme.Appearance);
    }

    [Theory]
    [InlineData("""{"v":1,"op":"set-theme"}""")]
    [InlineData("""{"v":1,"op":"set-theme","theme":"auto"}""")]
    [InlineData("""{"v":1,"op":"set-theme","theme":"Dark"}""")]
    [InlineData("""{"v":1,"op":"set-theme","theme":1}""")]
    [InlineData("""{"v":1,"op":"set-theme","theme":null}""")]
    [InlineData("""{"v":1,"op":"set-theme","theme":"dark","extra":true}""")]
    [InlineData("""{"v":1,"op":"set-theme","theme":"dark","theme":"light"}""")]
    public void TaskProtocol_rejects_malformed_set_theme(string json)
    {
        var (req, err) = TaskProtocol.ReadIncoming(Utf8(json));
        Assert.Null(req);
        Assert.Equal(TaskError.None, err);
    }

    [Theory]
    [InlineData(Appearance.MatchWindows, "{\"v\":1,\"op\":\"set-theme\",\"theme\":\"system\"}\n")]
    [InlineData(Appearance.Light, "{\"v\":1,\"op\":\"set-theme\",\"theme\":\"light\"}\n")]
    [InlineData(Appearance.Dark, "{\"v\":1,\"op\":\"set-theme\",\"theme\":\"dark\"}\n")]
    public void TaskProtocol_serializes_outbound_set_theme(Appearance appearance, string expected)
    {
        var bytes = TaskProtocol.SetTheme(appearance);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.Equal(expected, Encoding.UTF8.GetString(bytes));
        // Round-trip without trailing newline.
        var (req, err) = TaskProtocol.ReadIncoming(bytes.AsSpan(0, bytes.Length - 1));
        Assert.Equal(TaskError.None, err);
        Assert.Equal(new SetThemeRequest(appearance), req);
    }

    // ---- Source / wiring checks ----

    [Fact]
    public void SettingsWindow_Look_Checked_notifies_theme_changed_and_HandleSetTheme_does_not_echo()
    {
        var settingsCode = SourceText.Read("SettingsWindow.xaml.cs");
        var lookChecked = SourceText.Body(settingsCode, "void Look_Checked(");
        Assert.Contains("Theme.Apply();", lookChecked);
        Assert.Contains("Persist();", lookChecked);
        Assert.Contains("_views.NotifyThemeChanged(look);", lookChecked);

        var tasksCode = SourceText.Read("ViewManager.Tasks.cs");
        var handleSetTheme = SourceText.Body(tasksCode, "byte[]? HandleSetTheme(");
        Assert.Contains("TaskPipeServer.IsLate(arrivedAt, now)", handleSetTheme);
        Assert.Contains("if (Quitting) return TaskProtocol.Failed(TaskError.Quitting);", handleSetTheme);
        Assert.Contains("if (!Settings.Current.AllowTaskOpenViews) return null;", handleSetTheme);
        Assert.Contains("Settings.Current.Appearance = req.Appearance;", handleSetTheme);
        Assert.Contains("Theme.Apply();", handleSetTheme);
        Assert.Contains("Settings.Current.Save();", handleSetTheme);
        Assert.Contains("return TaskProtocol.Ok();", handleSetTheme);
        Assert.DoesNotContain("NotifyThemeChanged", handleSetTheme);
        Assert.DoesNotContain("_taskClient", handleSetTheme);
    }

    [Fact]
    public void NotifyThemeChanged_is_only_called_from_Look_Checked()
    {
        var themeCode = SourceText.Read("Theme/Theme.cs");
        Assert.DoesNotContain("NotifyThemeChanged", themeCode);
        var settingsCode = SourceText.Read("SettingsWindow.xaml.cs");
        var matches = System.Text.RegularExpressions.Regex.Matches(settingsCode, @"\bNotifyThemeChanged\b");
        Assert.Single(matches);
    }

    [Fact]
    public void Hotkeys_SetSwitcherShortcut_clears_missing_and_quieted()
    {
        var hotkeysCode = SourceText.Read("Hotkeys.cs");
        var body = SourceText.Body(hotkeysCode, "public void SetSwitcherShortcut(");
        Assert.Contains("_registered.Remove(HotkeyIds.Switcher)", body);
        Assert.Contains("_missing.RemoveAll(m => m.Id == HotkeyIds.Switcher);", body);
        Assert.Contains("_quieted.RemoveAll(q => q.Id == HotkeyIds.Switcher);", body);
        Assert.Contains("public bool SwitcherConflict => _switcherShortcut != SwitcherShortcut.Off && _missing.Any(m => m.Id == HotkeyIds.Switcher);", hotkeysCode);
    }
}
