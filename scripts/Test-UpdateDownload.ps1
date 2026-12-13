# Test-UpdateDownload.ps1 — prove an installed copy's updater finds
# the real newer release, downloads its installer, and verifies the
# hash, on a CI runner — and installs nothing.
#
# The silent update loop proof (Test-UpdateLoop.ps1) covers the back
# half of an update: close, install, launch, with installers built
# locally. The front half stood Unverified: the notice (the check
# finding a real release), the download of the real installer, and
# the SHA-256 verify against the release's SHA256SUMS.txt. The
# window flow cannot serve as the proof: the check fires from the
# main window, and the download there ends at an Install button a
# headless run must never press. So the installed copy runs with
# --update-download-test: one check, one download, one verify — the
# same UpdateService calls the window drives — one run.log line per
# step, then exit before any install. The proof reads the lines and
# the machine state.
#
# The "old" copy is the tree build stamped as v2.6.8 (publish
# -p:Version=2.6.8, Setup built with -Version 2.6.8 — the rollback
# proof's stamp route): the seam under test ships in the tree, so the
# old copy must be built from it, while its version must be the old
# one. The check reads the real repo, whose Latest release is
# v2.6.9, so the copy has a newer release to find. The check and the
# download are unauthenticated, as they are for every user; if
# GitHub rate-limits the runner, the check leg fails and its line
# names the cause — the proof never fakes a pass.
#
# Legs, each judged by machine state:
#   stand    — the v2.6.8 Setup installs silent, and the installed
#              version reads 2.6.8 (Apps & Features and the exe);
#   check    — run.log holds the mode's check line naming v2.6.9;
#   download — MuseDesktop-Setup-v2.6.9-x64.exe stands in the
#              updates folder, with no .partial beside it;
#   verify   — run.log holds the mode's verify line for that file,
#              the sums file the app wrote stands in the updates
#              folder, and the file's own SHA-256 matches the entry
#              that sums file publishes for it (no network read here);
#   hold     — the installed version still reads 2.6.8 after the
#              run, and no MuseDesktop process lives: no install ran.
# One line per leg goes to the console and to the job summary.
#
# Usage: pwsh -File scripts/Test-UpdateDownload.ps1 `
#          -OldSetupPath proof/old-setup.exe
# Exit 0 = all five legs pass. Exit 1 = a leg failed; the lines say which.

param(
    [Parameter(Mandatory = $true)]
    [string] $OldSetupPath,

    [string] $OldVersion = '2.6.8',
    [string] $ExpectedTag = '',
    [string] $ExpectedInstallerName = ''
)

$ErrorActionPreference = 'Stop'

# The check under test offers whatever release is Latest today, so read
# that tag rather than hardcode one that the next release makes stale.
function Get-LatestTag {
    $r = Invoke-WebRequest 'https://github.com/SeanShaffer88/MuseDesktop/releases/latest' -Method Head -TimeoutSec 60
    $tag = $r.BaseResponse.RequestMessage.RequestUri.Segments[-1]
    if ($tag -notmatch '^v\d+\.\d+\.\d+$') { throw "Could not read the latest release tag (got '$tag')." }
    return $tag
}
if (-not $ExpectedTag) { $ExpectedTag = Get-LatestTag }
if (-not $ExpectedInstallerName) { $ExpectedInstallerName = "MuseDesktop-Setup-$ExpectedTag-x64.exe" }

$legs = [ordered]@{
    stand    = @{ Pass = $false; Note = 'not reached' }
    check    = @{ Pass = $false; Note = 'not reached' }
    download = @{ Pass = $false; Note = 'not reached' }
    verify   = @{ Pass = $false; Note = 'not reached' }
    hold     = @{ Pass = $false; Note = 'not reached' }
}

function Find-InstalledExe {
    # The installer registers the app under Apps & Features; its
    # InstallLocation is the robust pointer. Fall back to the two
    # per-user roots the installer can pick. (Same rule as
    # Test-UpdateLoop.ps1.)
    $keys = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*' `
        -ErrorAction SilentlyContinue |
        Where-Object { $_.DisplayName -eq 'MuseDesktop' -and $_.InstallLocation }
    foreach ($key in $keys) {
        $candidate = Join-Path $key.InstallLocation 'MuseDesktop.exe'
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }
    foreach ($candidate in @(
            (Join-Path $env:LOCALAPPDATA 'Programs\MuseDesktop\MuseDesktop.exe'),
            (Join-Path $env:LOCALAPPDATA 'MuseDesktop\MuseDesktop.exe'))) {
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }
    return $null
}

function Wait-ForInstalledExe([int] $TimeoutSeconds) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $exe = Find-InstalledExe
        if ($exe) { return $exe }
        Start-Sleep -Seconds 5
    }
    return $null
}

function Get-InstalledVersion([string] $ExePath) {
    # Two reads of "the installed version": the Apps & Features
    # DisplayVersion, and the exe's own file version cut to 3 parts.
    $display = $null
    $keys = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*' `
        -ErrorAction SilentlyContinue |
        Where-Object { $_.DisplayName -eq 'MuseDesktop' -and $_.InstallLocation }
    foreach ($key in $keys) {
        if ((Join-Path $key.InstallLocation 'MuseDesktop.exe') -eq $ExePath) {
            $display = $key.DisplayVersion
        }
    }
    $file = (Get-Item -LiteralPath $ExePath).VersionInfo.FileVersion
    $file3 = if ($file) { ($file -split '\.')[0..2] -join '.' } else { $null }
    return @{ Display = $display; File = $file3 }
}

function Write-Result {
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add('## Update download and verify proof')
    foreach ($name in $legs.Keys) {
        $state = if ($legs[$name].Pass) { 'PASS' } else { 'FAIL' }
        $lines.Add("- ${name}: $state — $($legs[$name].Note)")
    }
    foreach ($line in $lines) { Write-Host $line }
    if ($env:GITHUB_STEP_SUMMARY) {
        $lines | Add-Content -Path $env:GITHUB_STEP_SUMMARY -Encoding utf8
    }
}

try {
    if (-not (Test-Path -LiteralPath $OldSetupPath)) { throw "Old Setup not found: $OldSetupPath" }

    # 1. Stand: install the old Setup with the installer's own silent form.
    Write-Host "Installing the old Setup: $OldSetupPath"
    $oldInstall = Start-Process -FilePath $OldSetupPath `
        -ArgumentList '--install', '--silent' -PassThru
    $installedExe = Wait-ForInstalledExe 300
    if (-not $installedExe) {
        throw 'The old install did not produce an installed MuseDesktop.exe.'
    }
    if (-not $oldInstall.HasExited) {
        $oldInstall.WaitForExit(120000) | Out-Null
    }
    if ($oldInstall.HasExited -and $oldInstall.ExitCode -ne 0) {
        throw "The old Setup exited with code $($oldInstall.ExitCode)."
    }
    $before = Get-InstalledVersion $installedExe
    if ($before.Display -eq $OldVersion -and $before.File -eq $OldVersion) {
        $legs.stand = @{ Pass = $true; Note = "the $OldVersion Setup installs silent and the installed version reads $OldVersion (Apps & Features and the exe file)" }
    } else {
        throw "The installed version reads Apps & Features '$($before.Display)', exe '$($before.File)' — not $OldVersion."
    }
    Write-Host "Old install stands at: $installedExe"

    # 2. One headless check + download + verify against the real repo.
    $installDir = Split-Path -Parent $installedExe
    $proc = Start-Process -FilePath $installedExe -ArgumentList '--update-download-test' `
        -WorkingDirectory $installDir -PassThru
    if (-not $proc.WaitForExit(900000)) {
        $proc.Kill()
        throw 'The headless update download did not exit within 900 seconds.'
    }
    Write-Host "The headless run exited with code $($proc.ExitCode)."

    $dataRoot = Join-Path $env:APPDATA 'MuseDesktop'
    $logPath = Join-Path $dataRoot 'logs\run.log'
    if (-not (Test-Path -LiteralPath $logPath)) { throw "No run.log stands at $logPath after the run." }
    $logText = Get-Content -LiteralPath $logPath -Raw
    $rateLimited = $logText -match 'HTTP 403'

    # 3. Check: the mode's check line names the real newer release.
    if ($logText.Contains('Update download test: check') -and
        $logText.Contains("$ExpectedTag is available")) {
        $legs.check = @{ Pass = $true; Note = "the installed copy's check finds the real release $ExpectedTag in run.log" }
    } elseif ($rateLimited) {
        $legs.check = @{ Pass = $false; Note = 'GitHub rate-limited the unauthenticated check (HTTP 403 in run.log); no download could start on this run' }
    } else {
        $legs.check = @{ Pass = $false; Note = "run.log holds no check line naming $ExpectedTag — the log names the cause" }
    }

    # 4. Download: the verified installer stands in the updates folder.
    $updatesDir = Join-Path $dataRoot 'updates'
    $downloaded = Join-Path $updatesDir $ExpectedInstallerName
    $partial = "$downloaded.partial"
    if ((Test-Path -LiteralPath $downloaded) -and -not (Test-Path -LiteralPath $partial)) {
        $legs.download = @{ Pass = $true; Note = "$ExpectedInstallerName stands in the updates folder, and no .partial file stands beside it" }
    } elseif ($rateLimited -and -not $legs.check.Pass) {
        $legs.download = @{ Pass = $false; Note = 'no download followed the rate-limited check' }
    } else {
        $legs.download = @{ Pass = $false; Note = "$ExpectedInstallerName does not stand complete in the updates folder after the run" }
    }

    # 5. Verify: the mode's verify line stands, the sums file the app
    # wrote stands in the updates folder, and the file's hash matches
    # the entry that sums file publishes for it. No network read here:
    # the app wrote the sums text it verified against to disk.
    $sumsPath = Join-Path $updatesDir 'SHA256SUMS.txt'
    $sumsText = if (Test-Path -LiteralPath $sumsPath) {
        Get-Content -LiteralPath $sumsPath -Raw
    } else { $null }
    $expectedHash = $null
    if ($sumsText) {
        foreach ($line in ($sumsText -split "`n")) {
            $parts = $line.Trim() -split '\s+'
            if ($parts.Count -ge 2 -and $parts[1].TrimStart('*') -eq $ExpectedInstallerName) {
                $expectedHash = $parts[0].ToLowerInvariant()
            }
        }
    }
    $actualHash = if (Test-Path -LiteralPath $downloaded) {
        (Get-FileHash -LiteralPath $downloaded -Algorithm SHA256).Hash.ToLowerInvariant()
    } else { $null }
    if ($logText.Contains('Update download test: verify') -and
        $logText.Contains('matches the release SHA256SUMS.txt') -and
        $expectedHash -and $actualHash -eq $expectedHash) {
        $legs.verify = @{ Pass = $true; Note = "the app's verify passes in run.log, and the file's SHA-256 matches the entry in the SHA256SUMS.txt the app wrote to the updates folder" }
    } elseif (-not $sumsText) {
        $legs.verify = @{ Pass = $false; Note = 'no SHA256SUMS.txt stands in the updates folder after the run, so the hash stands unchecked here' }
    } elseif (-not $expectedHash) {
        $legs.verify = @{ Pass = $false; Note = "the SHA256SUMS.txt in the updates folder holds no entry for $ExpectedInstallerName, so the hash stands unchecked here" }
    } elseif ($rateLimited -and -not $legs.check.Pass) {
        $legs.verify = @{ Pass = $false; Note = 'no verify followed the rate-limited check' }
    } else {
        $legs.verify = @{ Pass = $false; Note = 'the verify line does not stand in run.log, or the file hash differs from the release sums' }
    }

    # 6. Hold: nothing installed; the version still reads the old one.
    $after = Get-InstalledVersion $installedExe
    $running = @(Get-Process -Name 'MuseDesktop' -ErrorAction SilentlyContinue).Count
    if ($after.Display -eq $OldVersion -and $after.File -eq $OldVersion -and $running -eq 0) {
        $legs.hold = @{ Pass = $true; Note = "the installed version still reads $OldVersion after the run and no MuseDesktop process lives; no install ran" }
    } else {
        $legs.hold = @{ Pass = $false; Note = "the installed version reads Apps & Features '$($after.Display)', exe '$($after.File)', with $running MuseDesktop process(es) alive after the run" }
    }
} catch {
    Write-Host "Proof setup failed: $($_.Exception.Message)"
    foreach ($name in $legs.Keys) {
        if (-not $legs[$name].Pass -and $legs[$name].Note -eq 'not reached') {
            $legs[$name].Note = "not reached — $($_.Exception.Message)"
        }
    }
} finally {
    Write-Result
    Get-Process -Name 'MuseDesktop' -ErrorAction SilentlyContinue |
        Stop-Process -Force -ErrorAction SilentlyContinue
}

if ($legs.stand.Pass -and $legs.check.Pass -and $legs.download.Pass -and
    $legs.verify.Pass -and $legs.hold.Pass) { exit 0 }
exit 1
