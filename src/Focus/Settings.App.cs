namespace FocusApp;

/// The app's side of Settings' hooks: the debug log and the "not saving" message. Not linked into the tests.
public sealed partial class Settings
{
    static partial void Log(string text) => Store.Log(text);
    static partial void TellNotSaving(string text) => Store.TellNotSaving(text);
}
