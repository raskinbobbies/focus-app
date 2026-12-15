# Checks that the pinned admin helper is what src/FocusHelper builds (docs/ELEVATED_APPS.md, "Install, update and
# uninstall"). Publishes the helper (Release) into a temp folder and compares its SHA-256 with the pinned
# .sha256 file and with the committed exe. Prints PASS or FAIL; exits 1 on any mismatch. Run it in every PR that
# touches src/FocusHelper or tools/helper, and paste the output in the PR body.
#   powershell -ExecutionPolicy Bypass -File tools/helper/verify.ps1
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
[xml]$proj = Get-Content (Join-Path $root 'src\Focus\Focus.csproj')
$version = ($proj.Project.PropertyGroup | ForEach-Object { $_.FocusHelperVersion } | Where-Object { $_ }) | Select-Object -First 1
if (-not $version) { Write-Output 'FAIL: no FocusHelperVersion in src/Focus/Focus.csproj'; exit 1 }
$exe = Join-Path $PSScriptRoot "FocusHelper-$version.exe"
$pinFile = "$exe.sha256"
if (-not (Test-Path $exe) -or -not (Test-Path $pinFile)) { Write-Output "FAIL: tools/helper/FocusHelper-$version.exe or its .sha256 is missing"; exit 1 }
$pin = (Get-Content $pinFile -TotalCount 1).Trim().ToUpperInvariant()

$vsInstaller = 'C:\Program Files (x86)\Microsoft Visual Studio\Installer'
if (($env:PATH -split ';') -notcontains $vsInstaller) { $env:PATH = "$env:PATH;$vsInstaller" } # vswhere, for the AOT link

$out = Join-Path ([IO.Path]::GetTempPath()) ("FocusHelper-verify-" + [Guid]::NewGuid().ToString('N'))
try {
    Push-Location (Join-Path $root 'src\FocusHelper') # its global.json pins the SDK
    try { $log = & dotnet publish -c Release -o $out 2>&1 | Out-String; $code = $LASTEXITCODE } finally { Pop-Location }
    $built = Join-Path $out 'FocusHelper.exe'
    if ($code -ne 0 -or -not (Test-Path $built)) { Write-Output $log; Write-Output "FAIL: dotnet publish exited $code"; exit 1 }
    $warnings = ([regex]::Matches($log, '\bwarning\b')).Count
    $builtHash = (Get-FileHash $built -Algorithm SHA256).Hash
    $committedHash = (Get-FileHash $exe -Algorithm SHA256).Hash
    Write-Output "FocusHelperVersion: $version"
    Write-Output "Built from source:  $builtHash ($((Get-Item $built).Length) bytes, $warnings warnings)"
    Write-Output "Committed exe:      $committedHash"
    Write-Output "Pinned (.sha256):   $pin"
    if ($builtHash -eq $pin -and $committedHash -eq $pin -and $warnings -eq 0) { Write-Output 'PASS'; exit 0 }
    Write-Output 'FAIL: the source, the committed exe and the pin must all agree, with 0 warnings'
    exit 1
}
finally { if (Test-Path $out) { Remove-Item -Recurse -Force $out } }
