using System.Threading;
using System.Windows;

namespace FocusApp;

public partial class App : Application
{
    // Held for the life of the process. A second Focus would treat the first one's windows as
    // crash orphans and un-own them, so only one may run per user session.
    static Mutex? _single;
    // A second launch sets this, and the running Focus raises its last-used view window.
    static EventWaitHandle? _showEvent;
    static RegisteredWaitHandle? _showWait;
    const string ShowEventName = @"Local\FocusApp.Show";
    const int QuitWaitMs = 3000;
    // App-level state: the views, attached windows, hooks, drop strip and logoff handling.
    ViewManager? _views;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Manual Outlook check: no window, no single-instance lock, exits by itself after 60 s.
        if (e.Args.Contains("--outlook-selftest")) { Outlook.OutlookSelftest.Run(this); return; }

        // Opened before the mutex and held for life, so a second launch never signals an event that
        // the first one hasn't made yet (the signal would vanish with the second process).
        try { _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName); }
        catch (UnauthorizedAccessException) { } // made by an elevated Focus
        catch (WaitHandleCannotBeOpenedException) { }

        // Start with Windows: start hidden in the tray. If Focus already runs, leave it as it is.
        var startup = e.Args.Contains(StartWithWindows.StartupArg);

        bool first;
        try { _single = new Mutex(true, @"Local\FocusApp.SingleInstance", out first); }
        catch (UnauthorizedAccessException) { first = false; } // created by an elevated Focus
        // The running copy ignores the signal while it quits. Wait a little for it to end, then start
        // as the first copy; a running copy keeps the mutex and this process just ends after the wait.
        if (!first && !startup && _single != null && _showEvent != null)
        {
            Native.AllowSetForegroundWindow(Native.ASFW_ANY); // we were just launched: hand it the foreground
            _showEvent.Set();
            try { first = _single.WaitOne(QuitWaitMs); }
            catch (AbandonedMutexException) { first = true; } // it ended without releasing: ours now
            if (first) _showEvent.Reset(); // nobody took it; don't raise a view we're about to open anyway
        }
        if (!first)
        {
            if (!startup && (_showEvent == null || _single == null)) MessageBox.Show("Focus is already running.", "Focus");
            Shutdown();
            return;
        }

        // If Focus crashes, never leave someone's Excel or Outlook windows hidden. Both handlers use
        // WindowGuard's thread-safe snapshot and only Win32 calls: UnhandledException can fire on any
        // thread, where WPF objects (Application.MainWindow, the tab lists) can't be touched.
        // Processes in efficiency mode are put back the same way (a kill: the next start does it).
        // The UI thread's cause is logged, but only after everything is given back.
        DispatcherUnhandledException += (_, x) =>
        {
            Efficiency.EmergencyRestore();
            WindowGuard.EmergencyReleaseAll();
            Store.Log($"crash: {x.Exception}");
        };
        AppDomain.CurrentDomain.UnhandledException += (_, _) => { Efficiency.EmergencyRestore(); WindowGuard.EmergencyReleaseAll(); };
        base.OnStartup(e);
        Theme.Init(this); // before any window, so each one opens in the current theme

        // One window per view. ShutdownMode is explicit: the process ends in ViewManager.Quit, once every
        // window is given back, not when some window happens to close.
        _views = new ViewManager();
        _views.Start(hidden: startup);

        // Registered after Start: a launch that came in meanwhile left the event set, and it fires now.
        if (_showEvent != null)
        {
            _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent,
                (_, _) => Dispatcher.BeginInvoke(() => _views?.ShowLast()), null, Timeout.Infinite, false);
            Exit += (_, _) => _showWait?.Unregister(null);
        }
    }
}
