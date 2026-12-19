using System.Diagnostics;
using System.IO;
using System.Windows.Threading;

namespace FocusApp;

/// Dedicated pending app launch flow for the Empty-View Launchpad, modelled on ViewManager.BrowserTabs.cs.
/// Does NOT reuse ClaimLaunch: yields in NoteCreated and NoteShownByOther while pending so same-app PickView
/// never steals single-instance windows into another view, bypasses !Settings.Current.NewWindowsJoin for
/// explicit tile clicks, and always respects HandsOffApps, Settings.IsIgnored, and JoinRefusal.
public sealed partial class ViewManager
{
    readonly LaunchpadLaunchRule<Workspace> _launchpad = new();
    DispatcherTimer? _launchpadPoll;

    /// The LaunchpadApp.Id currently in flight, or null when idle.
    internal string? PendingLaunchpadAppId { get; private set; }

    /// The workspace that initiated the currently in-flight Launchpad launch, or null when idle.
    internal Workspace? LaunchpadPendingView => _launchpad.Pending?.View;

    /// Raised on the UI thread when a Launchpad tile starts or finishes launching (passes app Id or null).
    internal event Action<string?>? LaunchpadPendingChanged;

    enum LaunchpadCandidateStatus { Skip, Accept, Refuse }

    /// Stops any active Launchpad polling timer and cancels in-flight launch state (called on Quit).
    void StopLaunchpad()
    {
        _launchpad.Cancel();
        ClearLaunchpadUiState();
    }

    /// Whether NoteCreated / NoteShownByOther should yield to a pending Launchpad launch for this window's process.
    bool LaunchpadLaunchPending(IntPtr hwnd) =>
        _launchpad.Pending != null
        && _launchpad.MatchesProcess(Native.GetProcessName(hwnd), Environment.TickCount64);

    /// Called from EVENT_OBJECT_SHOW when an unattached window appears while a Launchpad launch is in flight.
    void NoteShownForLaunchpad(IntPtr hwnd)
    {
        if (_launchpad.Pending == null || Quitting) return;
        TryClaimLaunchpadWindow(hwnd);
    }

    /// Cancels any pending Launchpad launch targeting ws (e.g. if the view is closed mid-launch).
    void CancelLaunchpadForView(Workspace ws)
    {
        if (_launchpad.CancelForView(ws))
            ClearLaunchpadUiState();
    }

    /// Launches a pinned Launchpad tile into ws.
    internal void LaunchFromLaunchpad(Workspace ws, LaunchpadApp app, Action? builtInWebTab = null)
    {
        if (Quitting || !Views.Contains(ws)) return;

        // Default Browser tile routes through Focus's existing OpenBrowserTab / NewWebTab flow
        // so Chromium opens a real new window (--new-window).
        if (app.Kind == LaunchpadAppKind.DefaultBrowser)
        {
            if (DefaultBrowser.Find() is { } browser)
            {
                OpenBrowserTab(ws, browser, builtInWebTab ?? (() => { }));
            }
            else if (builtInWebTab != null)
            {
                builtInWebTab();
            }
            else
            {
                HostWindowOf(ws)?.ShowToast("No supported default browser found.");
            }
            return;
        }

        if (_tabMoves.Watching)
        {
            HostWindowOf(ws)?.ShowToast(MoveRunning);
            return;
        }

        if (!LaunchpadRules.IsSafeTarget(app.Target, app.Kind))
        {
            HostWindowOf(ws)?.ShowToast($"Couldn't open {app.Name}: invalid target path.");
            return;
        }

        // Resolve the real target path before checking HandsOffApps, IsIgnored, JoinRefusal, or OfficeCrashRule.
        // Defense-in-depth: always inspect and validate .lnk targets at launch time, even if Kind wasn't set to Lnk.
        var isLnk = app.Kind == LaunchpadAppKind.Lnk || app.Target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);
        var resolvedTarget = app.Target;
        string? customWorkDir = null;
        if (isLnk)
        {
            var info = ShellLink.Inspect(app.Target);
            if (!LaunchpadRules.ValidateShellLink(info, rejectArguments: true))
            {
                HostWindowOf(ws)?.ShowToast($"Couldn't open {app.Name}: shortcut target is not supported.");
                return;
            }
            resolvedTarget = info!.TargetPath;
            if (!string.IsNullOrWhiteSpace(info.WorkingDirectory) && Directory.Exists(info.WorkingDirectory))
                customWorkDir = info.WorkingDirectory;
        }

        var isFolder = Directory.Exists(resolvedTarget);
        if (isLnk)
        {
            if (!LaunchpadRules.IsSupportedShellLinkTarget(resolvedTarget, isFolder))
            {
                HostWindowOf(ws)?.ShowToast($"Couldn't open {app.Name}: shortcut target must be a local .exe or folder.");
                return;
            }
        }
        else if (app.Kind == LaunchpadAppKind.Folder)
        {
            if (!isFolder)
            {
                HostWindowOf(ws)?.ShowToast($"Couldn't open {app.Name}: the folder was moved or deleted.");
                return;
            }
        }
        else if (isFolder || !File.Exists(resolvedTarget) || !resolvedTarget.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            HostWindowOf(ws)?.ShowToast(!File.Exists(resolvedTarget) && !isFolder
                ? $"Couldn't open {app.Name}: the app was moved or uninstalled."
                : $"Couldn't open {app.Name}: target must be a local .exe.");
            return;
        }
        if (isLnk && !isFolder && !File.Exists(resolvedTarget))
        {
            HostWindowOf(ws)?.ShowToast($"Couldn't open {app.Name}: the app was moved or uninstalled.");
            return;
        }

        var expected = isLnk
            ? LaunchpadRules.ExpectedProcessesForResolvedTarget(resolvedTarget, isFolder)
            : LaunchpadRules.ExpectedProcessesFor(app, resolvedTarget);
        if (expected.Count == 0)
        {
            HostWindowOf(ws)?.ShowToast($"Couldn't open {app.Name}.");
            return;
        }

        if (_pendingBrowser != null && expected.Any(p => _pendingBrowser.Owns(p) || HiddenBrowserRule.IsBrowserProcess(p)))
        {
            HostWindowOf(ws)?.ShowToast("Still opening browser…");
            return;
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var workDir = customWorkDir ?? LaunchpadRules.ResolveWorkingDirectory(resolvedTarget, userProfile);
        if (resolvedTarget.Contains(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase))
            workDir = userProfile;

        // Always respect HandsOffApps, Settings.IsIgnored, and JoinRefusal (e.g. Classic Outlook):
        // launch externally without arming and inform the user clearly.
        var excluded = expected.Any(p => LaunchpadRules.IsExcludedTarget(p, Settings.Current.HandsOffApps, Settings.Current.IsIgnored))
            || LaunchpadRules.IsExcludedTarget(resolvedTarget, Settings.Current.HandsOffApps, Settings.Current.IsIgnored);
        if (excluded)
        {
            if (StartLaunchpadProcess(resolvedTarget, isFolder, workDir))
                HostWindowOf(ws)?.ShowToast($"{app.Name} is excluded from Focus, so it opens on the desktop.");
            else
                HostWindowOf(ws)?.ShowToast($"Couldn't open {app.Name}.");
            return;
        }

        // One in-flight launch at a time.
        var now = Environment.TickCount64;
        var existingWindows = SnapshotExistingWindows(expected);
        var isRunning = AnyProcessRunning(expected);
        if (!_launchpad.TryStart(ws, app.Name, expected, isRunning, existingWindows, now, out var active))
        {
            HostWindowOf(ws)?.ShowToast($"Still opening {active.Label}…");
            return;
        }

        // Clear Office crash suppression for explicit Office launches.
        if (LaunchpadRules.OfficeProcessFor(expected) is { } officeProc)
            ClearOfficeCrashSuppression(officeProc);

        if (!StartLaunchpadProcess(resolvedTarget, isFolder, workDir))
        {
            _launchpad.Cancel(active.Generation);
            ClearLaunchpadUiState();
            HostWindowOf(ws)?.ShowToast($"Couldn't open {app.Name}.");
            return;
        }

        PendingLaunchpadAppId = app.Id;
        LaunchpadPendingChanged?.Invoke(app.Id);
        EnsureLaunchpadPoll();
        Store.Log($"launchpad: launched \"{app.Name}\" for \"{ws.Name}\" (warm={isRunning}, existing={existingWindows.Count})");
    }

    static bool StartLaunchpadProcess(string resolvedTarget, bool isFolder, string workDir)
    {
        try
        {
            ProcessStartInfo psi;
            if (isFolder)
            {
                psi = new ProcessStartInfo("explorer.exe")
                {
                    UseShellExecute = false,
                    WorkingDirectory = workDir
                };
                psi.ArgumentList.Add(resolvedTarget);
            }
            else if (resolvedTarget.Contains(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase))
            {
                psi = new ProcessStartInfo(resolvedTarget)
                {
                    UseShellExecute = true,
                    WorkingDirectory = workDir
                };
            }
            else
            {
                psi = new ProcessStartInfo(resolvedTarget)
                {
                    UseShellExecute = false,
                    WorkingDirectory = workDir
                };
            }
            using var p = Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            Store.Log($"launchpad: start failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    void EnsureLaunchpadPoll()
    {
        if (_launchpadPoll == null)
        {
            _launchpadPoll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(LaunchpadRules.PollIntervalMs) };
            _launchpadPoll.Tick += (_, _) => PollLaunchpadPending();
        }
        if (!_launchpadPoll.IsEnabled)
            _launchpadPoll.Start();
    }

    void ClearLaunchpadUiState()
    {
        _launchpadPoll?.Stop();
        if (PendingLaunchpadAppId != null)
        {
            PendingLaunchpadAppId = null;
            LaunchpadPendingChanged?.Invoke(null);
        }
    }

    void PollLaunchpadPending()
    {
        if (_launchpad.Pending is not { } pending)
        {
            ClearLaunchpadUiState();
            return;
        }
        if (Quitting || !Views.Contains(pending.View))
        {
            _launchpad.Cancel(pending.Generation);
            ClearLaunchpadUiState();
            return;
        }

        var now = Environment.TickCount64;
        IntPtr found = IntPtr.Zero;
        string? refusalToast = null;
        Native.EnumWindows((h, _) =>
        {
            Native.GetWindowThreadProcessId(h, out var pid);
            if (pid == 0 || HandsOff.PidOrUnknown(pid)) return true;
            if (!Native.IsWindowVisible(h)) return true;
            var proc = Native.GetProcessName(h);
            if (_launchpad.ShouldClaimWindow(h, proc, _attached.Contains(h), now))
            {
                var status = TryValidateLaunchpadCandidate(h, pid, proc, pending, out var toast);
                if (status == LaunchpadCandidateStatus.Accept)
                {
                    found = h;
                    return false;
                }
                if (status == LaunchpadCandidateStatus.Refuse)
                {
                    refusalToast = toast;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);

        if (refusalToast != null)
        {
            _launchpad.Cancel(pending.Generation);
            ClearLaunchpadUiState();
            HostWindowOf(pending.View)?.ShowToast(refusalToast);
            return;
        }

        if (found != IntPtr.Zero)
        {
            AttachLaunchpadWindow(found, pending);
            return;
        }

        if (_launchpad.IsExpired(now))
        {
            _launchpad.Cancel(pending.Generation);
            ClearLaunchpadUiState();
            Store.Log($"launchpad: no new window for \"{pending.Label}\" within deadline (warm={pending.IsWarm})");
            HostWindowOf(pending.View)?.ShowToast(pending.IsWarm
                ? $"No new {pending.Label} window appeared — use 'Add open window' if it opened in an existing window."
                : $"{pending.Label} didn't open a window.");
        }
    }

    void TryClaimLaunchpadWindow(IntPtr hwnd)
    {
        if (_launchpad.Pending is not { } pending) return;
        if (Quitting || !Views.Contains(pending.View))
        {
            _launchpad.Cancel(pending.Generation);
            ClearLaunchpadUiState();
            return;
        }
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || HandsOff.PidOrUnknown(pid)) return;
        if (!Native.IsWindowVisible(hwnd)) return;
        var now = Environment.TickCount64;
        var proc = Native.GetProcessName(hwnd);
        if (!_launchpad.ShouldClaimWindow(hwnd, proc, _attached.Contains(hwnd), now)) return;
        var status = TryValidateLaunchpadCandidate(hwnd, pid, proc, pending, out var refusalToast);
        if (status == LaunchpadCandidateStatus.Refuse)
        {
            _launchpad.Cancel(pending.Generation);
            ClearLaunchpadUiState();
            if (refusalToast != null) HostWindowOf(pending.View)?.ShowToast(refusalToast);
            return;
        }
        if (status == LaunchpadCandidateStatus.Accept)
            AttachLaunchpadWindow(hwnd, pending);
    }

    LaunchpadCandidateStatus TryValidateLaunchpadCandidate(
        IntPtr hwnd, uint pid, string proc, PendingAppLaunch<Workspace> pending, out string? refusalToast)
    {
        refusalToast = null;
        if (pid == 0 || HandsOff.PidOrUnknown(pid)) return LaunchpadCandidateStatus.Skip;
        if (KeptForMove(hwnd)) return LaunchpadCandidateStatus.Skip;
        if (Native.IsCloaked(hwnd) || NewWindowRule.IsOfficeChainWindow(proc, Native.GetClass(hwnd)))
            return LaunchpadCandidateStatus.Skip;
        if (Native.OutranksFocus(pid) == true)
        {
            refusalToast = $"{pending.Label} is running as administrator; drag it onto the strip to add it.";
            return LaunchpadCandidateStatus.Refuse;
        }
        if (Settings.Current.IsIgnored(proc))
        {
            refusalToast = $"{pending.Label} is excluded from Focus, so it opens on the desktop.";
            return LaunchpadCandidateStatus.Refuse;
        }
        return CanJoin(hwnd, pid, proc) ? LaunchpadCandidateStatus.Accept : LaunchpadCandidateStatus.Skip;
    }

    void AttachLaunchpadWindow(IntPtr hwnd, PendingAppLaunch<Workspace> pending)
    {
        var proc = Native.GetProcessName(hwnd);
        Store.Log($"launchpad: attaching 0x{hwnd.ToInt64():X} [{proc}] to \"{pending.View.Name}\"");
        // Quiet join if user switched views mid-launch or host is minimized; bypasses !Settings.Current.NewWindowsJoin.
        var quiet = !(IsShowing(pending.View) && HostWindowOf(pending.View) is IViewHost { IsShown: true });
        AddWindow(hwnd, pending.View, quiet: quiet, cause: "launchpad", opener: null);
        // Consume pending state only after AddWindow actually attached the window;
        // if refused/not attached, remember hwnd so subsequent poll ticks don't retry it repeatedly.
        if (_attached.Contains(hwnd))
        {
            _launchpad.Cancel(pending.Generation);
            ClearLaunchpadUiState();
        }
        else
        {
            pending.ExistingWindows.Add(hwnd);
        }
    }

    static HashSet<IntPtr> SnapshotExistingWindows(IReadOnlySet<string> expectedProcesses)
    {
        var set = new HashSet<IntPtr>();
        Native.EnumWindows((h, _) =>
        {
            Native.GetWindowThreadProcessId(h, out var pid);
            if (pid == 0 || HandsOff.PidOrUnknown(pid)) return true;
            var proc = LaunchpadRules.NormalizeProcessName(Native.GetProcessName(h));
            if (proc != null && expectedProcesses.Contains(proc))
                set.Add(h);
            return true;
        }, IntPtr.Zero);
        return set;
    }

    static bool AnyProcessRunning(IReadOnlySet<string> expectedProcesses)
    {
        var any = false;
        foreach (var name in expectedProcesses)
            foreach (var p in Process.GetProcessesByName(name))
                using (p) any = true;
        return any;
    }
}
