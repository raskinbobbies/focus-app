using System.IO;

namespace FocusApp.Updates;

/// Pure policy for periodic background update checks and per-tag toast deduplication.
public static class UpdateCheckPolicy
{
    public static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(4);

    /// True when a newly discovered release tag has not yet shown a toast in this session.
    public static bool ShouldNotifyToast(string? lastNotifiedTag, string? newTag) =>
        !string.IsNullOrWhiteSpace(newTag)
        && !string.Equals(lastNotifiedTag, newTag, StringComparison.OrdinalIgnoreCase);
}

/// Coordinates update checks and installation between the quiet startup check and Settings UI.
public sealed class UpdateService
{
    readonly IUpdateClient _client;
    readonly ReleaseVersion _currentVersion;
    readonly Func<string, (bool Ok, string? Error)> _applyAndQuit;
    readonly Action<Action> _post;
    int _busy;

    public string CurrentVersionText { get; }
    public bool IsBusy { get; private set; }
    public bool HasUpdate => AvailableRelease != null;
    public ReleaseInfo? AvailableRelease { get; private set; }
    public string StatusText { get; private set; } = "";

    public event Action? Changed;
    public event Action<ReleaseInfo>? UpdateAvailable;

    public UpdateService(
        IUpdateClient client,
        ReleaseVersion currentVersion,
        Func<string, (bool Ok, string? Error)> applyAndQuit,
        Action<Action>? post = null)
    {
        _client = client;
        _currentVersion = currentVersion;
        CurrentVersionText = currentVersion.ToString();
        _applyAndQuit = applyAndQuit;
        _post = post ?? (a => a());
    }

    public async Task<UpdateCheckResult?> CheckAsync(bool quiet = false, CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return null;

        Post(() =>
        {
            IsBusy = true;
            if (!quiet) StatusText = "Checking for updates...";
            Changed?.Invoke();
        });

        try
        {
            var result = await _client.CheckLatestAsync(_currentVersion, ct).ConfigureAwait(false);
            Post(() =>
            {
                IsBusy = false;
                switch (result.Status)
                {
                    case UpdateCheckStatus.UpdateAvailable when result.Release != null:
                        AvailableRelease = result.Release;
                        StatusText = $"Focus {result.Release.Tag} is available.";
                        Changed?.Invoke();
                        UpdateAvailable?.Invoke(result.Release);
                        break;
                    case UpdateCheckStatus.UpToDate:
                        AvailableRelease = null;
                        if (!quiet) StatusText = "Focus is up to date.";
                        Changed?.Invoke();
                        break;
                    default:
                        if (!quiet) StatusText = result.Error ?? "Couldn't check for updates.";
                        Changed?.Invoke();
                        break;
                }
            });
            return result;
        }
        catch (OperationCanceledException)
        {
            Post(() =>
            {
                IsBusy = false;
                if (!quiet) StatusText = "";
                Changed?.Invoke();
            });
            return null;
        }
        catch
        {
            Post(() =>
            {
                IsBusy = false;
                if (!quiet) StatusText = "Couldn't check for updates.";
                Changed?.Invoke();
            });
            return new UpdateCheckResult(UpdateCheckStatus.Failed, Error: "Couldn't check for updates.");
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    public async Task<bool> InstallAsync(CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            return false;
        var release = AvailableRelease;
        if (release == null)
        {
            Interlocked.Exchange(ref _busy, 0);
            return false;
        }

        Post(() =>
        {
            IsBusy = true;
            StatusText = $"Downloading {release.Tag}...";
            Changed?.Invoke();
        });

        var lastPercent = -1;
        var progress = new InlineProgress(p =>
        {
            var pct = (int)Math.Clamp(Math.Round(p * 100), 0, 100);
            if (pct == lastPercent) return;
            lastPercent = pct;
            Post(() =>
            {
                StatusText = $"Downloading {release.Tag}... {pct}%";
                Changed?.Invoke();
            });
        });

        var quitting = false;
        try
        {
            var dl = await _client.DownloadAndVerifyAsync(release, progress, ct).ConfigureAwait(false);
            if (!dl.Success || string.IsNullOrEmpty(dl.StagedDir))
            {
                Post(() =>
                {
                    IsBusy = false;
                    StatusText = dl.Error ?? "Couldn't download update.";
                    Changed?.Invoke();
                });
                return false;
            }

            Post(() =>
            {
                StatusText = "Installing update and restarting...";
                Changed?.Invoke();
            });

            var (ok, err) = _applyAndQuit(dl.StagedDir);
            if (!ok)
            {
                var tempRoot = Path.GetDirectoryName(dl.StagedDir);
                if (!string.IsNullOrEmpty(tempRoot)) GitHubReleaseUpdater.TryDeleteDir(tempRoot);
                Post(() =>
                {
                    IsBusy = false;
                    StatusText = err ?? "Couldn't install update.";
                    Changed?.Invoke();
                });
                return false;
            }

            quitting = true;
            return true;
        }
        catch (OperationCanceledException)
        {
            Post(() =>
            {
                IsBusy = false;
                StatusText = "";
                Changed?.Invoke();
            });
            return false;
        }
        catch
        {
            Post(() =>
            {
                IsBusy = false;
                StatusText = "Couldn't install update.";
                Changed?.Invoke();
            });
            return false;
        }
        finally
        {
            if (!quitting) Interlocked.Exchange(ref _busy, 0);
        }
    }

    void Post(Action action) => _post(action);

    sealed class InlineProgress(Action<double> onReport) : IProgress<double>
    {
        public void Report(double value) => onReport(value);
    }
}
