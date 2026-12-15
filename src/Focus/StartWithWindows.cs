using System.IO;
using System.Security;
using Microsoft.Win32;

namespace FocusApp;

/// Start with Windows (build plan item 3): a per-user Run value, "Focus" = the quoted path of the
/// running exe plus --startup, which starts Focus hidden in the tray. No scheduled task, no admin.
/// Off by default; the tray menu turns it on and off.
public static class StartWithWindows
{
    public const string StartupArg = "--startup";
    const string Name = "Focus";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    // Where Task Manager's Startup apps page records an entry the user turned off there.
    const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    /// What the Run value should hold for this exe. Null unless Focus runs as Focus.exe (not, e.g., through
    /// `dotnet Focus.dll`, whose process path would start dotnet with no app).
    static string? Command => Environment.ProcessPath is { } p
        && string.Equals(Path.GetFileName(p), "Focus.exe", StringComparison.OrdinalIgnoreCase)
        ? $"\"{p}\" {StartupArg}" : null;

    /// On only if the value starts this exe: a value left by a moved or older copy shows off, and turning
    /// it on rewrites it. Off too if Task Manager disabled it, since Windows wouldn't run it then.
    public static bool IsOn(string name = Name)
    {
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            if (run?.GetValue(name) is not string v || Command is not { } c
                || !string.Equals(v.Trim(), c, StringComparison.OrdinalIgnoreCase)) return false;
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
            // First byte odd (03, 01) = disabled there; even (02) or no value = enabled.
            return approved?.GetValue(name) is not byte[] { Length: > 0 } b || (b[0] & 1) == 0;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// Writes or removes the Run value. False (and logged) if the registry refused.
    public static bool Set(bool on, string name = Name)
    {
        try
        {
            if (on && Command is null)
            {
                Store.Log($"start with Windows on refused: not running as Focus.exe ({Environment.ProcessPath})");
                return false;
            }
            using var run = Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) run.SetValue(name, Command!, RegistryValueKind.String);
            else run.DeleteValue(name, throwOnMissingValue: false);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            Store.Log($"start with Windows {(on ? "on" : "off")} failed: {ex.Message}");
            return false;
        }
        // A Task Manager "disabled" mark would keep it from running; the toggle is the user's newer choice.
        // Best effort: the Run value is already right, so a failure here is only logged.
        try
        {
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true);
            approved?.DeleteValue(name, throwOnMissingValue: false);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            Store.Log($"start with Windows: clearing the Task Manager mark failed: {ex.Message}");
        }
        return true;
    }
}
