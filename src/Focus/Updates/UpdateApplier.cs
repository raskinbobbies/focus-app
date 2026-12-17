using System.Diagnostics;
using System.IO;
using System.Text;

namespace FocusApp.Updates;

/// Applies a staged portable Focus update in place using a parameterized PowerShell script
/// after Focus.exe exits, then relaunches Focus.exe.
public static class UpdateApplier
{
    public const string NotPackagedError = "Automatic updates only work in the packaged Focus.exe build.";
    public const string NotWritableError = "Focus can't write to its install folder. Download the update manually from GitHub.";

    public static bool CanApplyInPlace(string? processPath, out string? installDir, out string? error)
    {
        installDir = null;
        error = null;

        if (string.IsNullOrWhiteSpace(processPath)
            || !string.Equals(Path.GetFileName(processPath), "Focus.exe", StringComparison.OrdinalIgnoreCase))
        {
            error = NotPackagedError;
            return false;
        }

        var dir = Path.GetDirectoryName(processPath);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            error = NotWritableError;
            return false;
        }

        var probe = Path.Combine(dir, $"Focus-update-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                fs.WriteByte(0);
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            try { if (File.Exists(probe)) File.Delete(probe); } catch { }
            error = NotWritableError;
            return false;
        }

        installDir = dir;
        return true;
    }

    /// Returns a parameterized PowerShell script that never interpolates untrusted paths.
    public static string BuildScript() => """
        param(
            [int]$TargetPid,
            [string]$SourceDir,
            [string]$InstallDir,
            [string]$TempRoot
        )
        $ErrorActionPreference = 'Stop'

        $deadline = [DateTime]::UtcNow.AddSeconds(20)
        while ([DateTime]::UtcNow -lt $deadline) {
            if (-not (Get-Process -Id $TargetPid -ErrorAction SilentlyContinue)) { break }
            Start-Sleep -Milliseconds 200
        }
        if (Get-Process -Id $TargetPid -ErrorAction SilentlyContinue) { exit 1 }

        $stagedExe = Join-Path $SourceDir 'Focus.exe'
        $targetExe = Join-Path $InstallDir 'Focus.exe'
        $backupExe = Join-Path $InstallDir 'Focus.exe.bak'

        $backedUp = $false
        if (Test-Path -LiteralPath $targetExe) {
            if (Test-Path -LiteralPath $backupExe) {
                Remove-Item -LiteralPath $backupExe -Force -ErrorAction SilentlyContinue
            }
            for ($i = 0; $i -lt 20; $i++) {
                try {
                    Move-Item -LiteralPath $targetExe -Destination $backupExe -Force
                    $backedUp = $true
                    break
                } catch {
                    Start-Sleep -Milliseconds 250
                }
            }
            if (-not $backedUp) { exit 1 }
        }

        try {
            Copy-Item -LiteralPath $stagedExe -Destination $targetExe -Force
            if ($backedUp -and (Test-Path -LiteralPath $backupExe)) {
                Remove-Item -LiteralPath $backupExe -Force -ErrorAction SilentlyContinue
            }
        } catch {
            if ($backedUp -and (Test-Path -LiteralPath $backupExe)) {
                Move-Item -LiteralPath $backupExe -Destination $targetExe -Force -ErrorAction SilentlyContinue
            }
            exit 1
        }

        $stagedHelper = Join-Path $SourceDir 'FocusHelper.exe'
        if (Test-Path -LiteralPath $stagedHelper) {
            $targetHelper = Join-Path $InstallDir 'FocusHelper.exe'
            for ($i = 0; $i -lt 8; $i++) {
                try {
                    Copy-Item -LiteralPath $stagedHelper -Destination $targetHelper -Force
                    break
                } catch {
                    Start-Sleep -Milliseconds 250
                }
            }
        }

        Start-Process -FilePath $targetExe -WorkingDirectory $InstallDir -WindowStyle Normal

        if ($TempRoot -and (Test-Path -LiteralPath $TempRoot)) {
            Remove-Item -LiteralPath $TempRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
        """;

    public static bool LaunchAndPrepareQuit(
        string stagedDir,
        out string? error,
        string? processPath = null,
        int? processId = null)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(stagedDir) || !File.Exists(Path.Combine(stagedDir, "Focus.exe")))
        {
            error = "Staged update files are missing.";
            return false;
        }

        if (!CanApplyInPlace(processPath ?? Environment.ProcessPath, out var installDir, out error) || installDir == null)
            return false;

        var tempRoot = Path.GetDirectoryName(stagedDir);
        if (string.IsNullOrWhiteSpace(tempRoot) || !Directory.Exists(tempRoot))
        {
            error = "Staged update folder is invalid.";
            return false;
        }

        var scriptPath = Path.Combine(tempRoot, "apply-update.ps1");
        try
        {
            File.WriteAllText(scriptPath, BuildScript(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-WindowStyle");
            psi.ArgumentList.Add("Hidden");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add("-TargetPid");
            psi.ArgumentList.Add((processId ?? Environment.ProcessId).ToString());
            psi.ArgumentList.Add("-SourceDir");
            psi.ArgumentList.Add(stagedDir);
            psi.ArgumentList.Add("-InstallDir");
            psi.ArgumentList.Add(installDir);
            psi.ArgumentList.Add("-TempRoot");
            psi.ArgumentList.Add(tempRoot);

            if (Process.Start(psi) == null)
            {
                error = "Couldn't start the update helper.";
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            error = "Couldn't start the update helper.";
            return false;
        }
    }
}
